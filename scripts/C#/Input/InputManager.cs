using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

public partial class InputManager : Node2D
{
	/// <summary>
	/// The local player's InputManager, or null when there is none: a dedicated server, or the window
	/// between one game's Player being freed and the next one entering the tree. Guarded rather than
	/// handed out raw because a static handle to a freed Godot object throws ObjectDisposedException on
	/// the next member access, not on the null check the caller wrote - see <see cref="PlayerScene.Current"/>,
	/// which holds its static the same way and for the same reason.
	/// </summary>
	public static InputManager Current
	{
		get => IsInstanceValid(_current) ? _current : null;
		private set => _current = value;
	}
	private static InputManager _current;
	private static Godot.Vector2 DEFAULT_POSITION = new Godot.Vector2(6321,1584);
	private static Godot.Vector2 DEFAULT_ZOOM = new Godot.Vector2(0.15f,0.15f);
	private const float ZOOM_STEP = 0.05f;
	private const float CAMERA_SPEED = 10f;
	private const float MIN_ZOOM_LEVEL = 0.1f;
	private const float MAX_ZOOM_LEVEL = 2;    
	private float zoom = 0.2f;
	/// <summary>
	/// GetNodeOrNull, not GetNode: every caller here already treats a missing camera as "nothing to do",
	/// and during teardown the unique name stops resolving before the manager itself goes away.
	/// </summary>
	public Camera2D Camera => GetNodeOrNull<Camera2D>("%MainGameCamera");

	public Vector2 MousePosition => GetViewport().GetMousePosition();

	private RayTraceCaster _rayTraceCaster;

	private List<InputEventMouseButton> _currentlyPressedMouseButtons = new();
	private List<InputEventMouseButton> _previouslyPressedMouseButtons = new();

	private List<InputEventKey> _currentlyPressedKeyboardButtons = new();
	private List<InputEventKey> _previouslyPressedKeyboardButtons = new();

	private InputHandlerPlayCard inputHandler;

	/// <summary>Scope chosen on the open reaction prompt, consumed by <see cref="TakeReactionSkipScope"/>.</summary>
	private ReactionSkipScope _pendingReactionSkipScope = ReactionSkipScope.NONE;

	/// <summary>
	/// What the open card prompt is offering, or null when no prompt is open on this peer. The
	/// request object itself never reaches the client — <see cref="InputRequest.Execute"/> pushes
	/// into the UI singletons and is gone — so this is the only place the prompt survives after
	/// <see cref="FactionHandDisplay"/> has been drawn over by something else.
	/// </summary>
	public static ActiveCardPrompt CurrentCardPrompt { get; private set; }

	[Signal] public delegate void KeyClickedEventHandler(InputEventKey keyEvent);

	/// <summary>
	/// Activates card selection over an explicit set of card ids. Every card prompt goes through here
	/// with the list the host computed and put on the wire as InputRequest.TargetCardIds — a client
	/// runs no GameStateCalculator and holds no CardPlayRound, so it cannot re-derive an option set
	/// that depends on either (reaction depth being the one that bit: re-deriving inside a reaction
	/// window offered the faction's whole hand).
	/// </summary>
	/// <param name="isReactionWindow">
	/// True for an after-reaction or block prompt, which additionally offers the scoped skip buttons.
	/// Such a prompt may legitimately carry an empty <paramref name="cardIds"/>: a faction with a
	/// face-down Response card is asked in every window whether or not it can actually react, so
	/// that the prompt itself stops giving the hidden card away.
	/// </param>
	/// <param name="displayCardIds">
	/// What to draw, when that is wider than what may be chosen — a reaction window shows the
	/// faction's whole event-triggered table and greys out everything not in
	/// <paramref name="cardIds"/>. Null means "draw exactly the selectable set".
	/// </param>
	/// <param name="separateNonHandCards">
	/// True for the hand-play prompt, the one prompt whose offer spans two zones: the cards that are
	/// not in hand get their own smaller fan beside the hand instead of being interleaved with it by
	/// card id. See <see cref="FactionHandDisplay.Show(List{int}, Faction, List{int}, bool)"/> — it
	/// must stay false for the table-cards-only prompts, which would end up with an empty hand.
	/// </param>
	/// <param name="cardTargetPreviews">
	/// The host's per-card target preview, straight off <see cref="InputRequest.CardTargetPreviews"/>.
	/// Lights the targeted countries and units when the player hovers a card — see
	/// <see cref="CardTargetPreviewDisplay"/>.
	/// Null is fine and means no card previews anything.
	/// </param>
	/// <param name="triggerKind">
	/// Which window this prompt is, straight off <see cref="InputRequest.TriggerReactionKind"/> — it
	/// only decides the banner wording. Kept separate from <paramref name="isReactionWindow"/>, which
	/// decides whether the scoped skip buttons appear: a block and an after window agree on that and
	/// differ here.
	/// </param>
	/// <param name="isHandPlayPrompt">
	/// True only for <see cref="InputRequest.HandCardPlayRequestHandler"/>'s prompt — the faction's own
	/// play at reaction depth 0. Recorded on <see cref="ActiveCardPrompt.IsHandPlay"/>, where
	/// <c>MiniMenu</c> reads it; kept separate from <paramref name="separateNonHandCards"/>, which
	/// happens to be true for the same one prompt today but is a statement about how the fan is drawn.
	/// </param>
	/// <param name="passCostText">
	/// What passing this prompt will cost, straight off <see cref="InputRequest.PassCostText"/> — the Skip
	/// button and the banner both name it. Null means passing is free, which is every prompt but the
	/// faction's own play: there, passing is the third of the three things a Play step may be, and it
	/// costs a discard (or a VP with an empty hand), so the price has to be on the button before it is
	/// pressed rather than in the modal that follows.
	/// </param>
	/// <param name="answeringFactions">
	/// Every faction this one prompt answers for, straight off <see cref="InputRequest.Answering"/>.
	/// More than one when a player holds several factions of the reacting team: their reaction windows
	/// are merged into a single prompt offering everything all of them can play, rather than asking
	/// once per faction. Null means the prompt answers for <paramref name="faction"/> alone, which is
	/// every prompt but a merged reaction window.
	///
	/// <paramref name="faction"/> stays the representative — the tint, the recall and CardPromptOpened
	/// all keep using it — because those are all "which hand is this" questions with one answer.
	/// </param>
	/// <param name="optionCards">Options drawn as cards with no card behind them; a click answers the option's id.</param>
	/// <param name="title">The banner text in place of the card-prompt wording, for a prompt that is not about cards.</param>
	/// <param name="skipText">The Skip button's whole label, when skipping is itself a named choice ("Pass", "Let it stand").</param>
	public InputHandlerPlayCard SetCardSelectionActive(
		Faction faction, List<int> cardIds, bool isReactionWindow = false, List<int> displayCardIds = null,
		bool separateNonHandCards = false, List<InputRequest.CardTargetPreview> cardTargetPreviews = null,
		TriggerKind triggerKind = TriggerKind.NONE, bool isHandPlayPrompt = false, string passCostText = null,
		IReadOnlyList<Faction> answeringFactions = null, List<InputRequest.OptionCard> optionCards = null,
		string title = null, string skipText = null)
	{
		_pendingReactionSkipScope = ReactionSkipScope.NONE;

		List<Faction> answering = answeringFactions is { Count: > 0 }
			? answeringFactions.ToList()
			: new List<Faction> { faction };

		// A previous prompt's glow must never survive into this one. SetCardSelectionActive is also
		// reached without HandleItemSelected having run in between (a retried request opens a fresh
		// prompt over the old one), so clearing here rather than only on teardown.
		CardTargetPreviewDisplay.ClearAll();

		CurrentCardPrompt = new ActiveCardPrompt(
			faction, displayCardIds ?? cardIds, cardIds, separateNonHandCards,
			isHandPlayPrompt, isReactionWindow, ToPreviewMap(cardTargetPreviews), answering, optionCards);

		PlayerActionLabel.ShowText(
			BannerText(triggerKind, cardIds.Count > 0, isHandPlayPrompt, passCostText, answering, title), faction);
		// The faction is passed explicitly: the one-argument Show overload reads it off cardIds[0]
		// and would resolve Faction.NONE for an empty always-ask prompt.
		FactionHandDisplay.Current.Show(
			DrawnCardIds(CurrentCardPrompt), faction, cardIds, separateNonHandCards,
			isReactionWindow, answering, optionCards);
		FactionHandDisplay.Current.CardSelected += HandleItemSelected;
		EventBus.Emit(EventBus.SignalName.CardPromptOpened, (int)faction);
		// A card prompt is recallable for as long as it is open: the player can browse another faction's
		// hand over the top of it, and the recall button draws this one back.
		RecallablePrompts.Set(CardPromptRecall.Instance);
		// The Skip button now doubles as the "pass" affordance for choosing a card to play/activate.
		// On the hand-play prompt passing is not free, so the button carries its price: a player who
		// only finds out about the discard once the modal opens has already spent the choice.
		if (SelectionSkipButton.Current != null)
		{
			SelectionSkipButton.Current.ButtonText = skipText ?? (passCostText == null ? "HUD_BTN_SKIP" : string.Format(Tr("HUD_BTN_SKIP_COST"), passCostText));
			SelectionSkipButton.Current.Show();
		}
		EventBus.Instance.SelectionSkipped += OnPlayCardSkipped;

		if (isReactionWindow)
		{
			ReactionSkipScopeButton.ShowAll();
			EventBus.Instance.ReactionSkipScoped += OnReactionSkipScoped;
		}

		return inputHandler;
	}

	/// <summary>
	/// Opens a multi-card pick (a discard) in the hand fan: clicks toggle cards and the fan's confirm
	/// button answers. Resolves with the picked ids, or empty when the host releases the prompt.
	/// </summary>
	public System.Threading.Tasks.Task<List<int>> SetCardPickActive(Faction faction, List<int> cardIds, CardPick pick, string title)
	{
		CardTargetPreviewDisplay.ClearAll();
		_pickCompletion?.TrySetResult(new List<int>());
		_pickCompletion = new System.Threading.Tasks.TaskCompletionSource<List<int>>();

		CurrentCardPrompt = new ActiveCardPrompt(faction, cardIds, cardIds, Pick: pick);
		PlayerActionLabel.ShowText($"{faction.Label()}: {title}", faction);
		ShowCurrentCardPrompt();
		FactionHandDisplay.Current.PickConfirmed -= OnPickConfirmed;
		FactionHandDisplay.Current.PickConfirmed += OnPickConfirmed;
		if (pick.AlternativeText != null && SelectionSkipButton.Current != null)
		{
			SelectionSkipButton.Current.ButtonText = pick.AlternativeText;
			SelectionSkipButton.Current.Show();
			EventBus.Instance.SelectionSkipped -= OnPickAlternative;
			EventBus.Instance.SelectionSkipped += OnPickAlternative;
		}
		EventBus.Emit(EventBus.SignalName.CardPromptOpened, (int)faction);
		RecallablePrompts.Set(CardPromptRecall.Instance);
		return _pickCompletion.Task;
	}

	private System.Threading.Tasks.TaskCompletionSource<List<int>> _pickCompletion;

	private void OnPickConfirmed() => FinishPick(CurrentCardPrompt?.Pick?.Selected.ToList() ?? new List<int>());

	private void OnPickAlternative()
	{
		if (CurrentCardPrompt?.Pick is { } pick) pick.ChoseAlternative = true;
		FinishPick(new List<int>());
	}

	private void FinishPick(List<int> picked)
	{
		var completion = _pickCompletion;
		_pickCompletion = null;
		ClosePrompt();
		completion?.TrySetResult(picked);
	}

	/// <summary>
	/// What the banner over the hand says. Names the window the player is in, because "Choose a card"
	/// and "No reaction available" read the same whether the prompt is the one chance to stop an event
	/// or the chance to answer one that already happened — and an empty always-ask window is exactly
	/// where a player most needs to know which.
	///
	/// The trigger context panel says the same thing at more length; this is the line at the hand,
	/// where the player is already looking to pick a card.
	/// </summary>
	/// <param name="isHandPlay">
	/// The faction's own play prompt, which is the one prompt that opens with nothing on offer for a
	/// reason other than reaction cover: a faction must always play a card, take an instead-of-play
	/// action, or discard, so a dead hand still has to be shown and passed. "No reaction available"
	/// describes a window this prompt is not, so it gets its own wording, naming the price from
	/// <paramref name="passCostText"/> — the same one the Skip button carries.
	/// </param>
	/// <param name="answering">
	/// The factions the prompt answers for, always named: a merged window puts several factions' cards in
	/// one fan, and every banner line also lands in chat, where an unnamed prompt says nothing.
	/// </param>
	private static string BannerText(TriggerKind kind, bool hasOptions, bool isHandPlay = false,
		string passCostText = null, List<Faction> answering = null, string title = null)
	{
		string text = title ?? kind switch
		{
			TriggerKind.BLOCK => T(hasOptions ? "HUD_INPUT_CHOOSE_BLOCK" : "HUD_INPUT_NO_BLOCK"),
			TriggerKind.AFTER => T(hasOptions ? "HUD_INPUT_CHOOSE_AFTER" : "HUD_INPUT_NO_REACTION"),
			_ when isHandPlay => (hasOptions, passCostText) switch
			{
				(true,  null) => T("HUD_INPUT_CHOOSE_CARD"),
				(true,  _)    => string.Format(T("HUD_INPUT_CHOOSE_CARD_OR_PASS"), passCostText),
				(false, null) => T("HUD_INPUT_NOTHING_TO_PLAY"),
				(false, _)    => string.Format(T("HUD_INPUT_NOTHING_TO_PLAY_MUST_PASS"), passCostText),
			},
			_                 => T(hasOptions ? "HUD_INPUT_CHOOSE_CARD" : "HUD_INPUT_NO_REACTION"),
		};

		if (answering is not { Count: > 0 }) return text;
		return $"{string.Join(", ", answering.Select(FactionLabel))}: {text}";
	}

	private static string T(string key) => TranslationServer.Translate(key);

	private static string FactionLabel(Faction faction) =>
		FactionState.ForEnum(faction)?.FactionLabel ?? faction.ToString();

	/// <summary>
	/// Flattens the wire list into the by-card-id lookup the hover path wants. Defensive against
	/// duplicate card ids: the host builds the list with Distinct(), but ToDictionary would throw on
	/// the prompt rather than merely mis-drawing a preview if that ever changed.
	/// </summary>
	private static Dictionary<int, InputRequest.CardTargetPreview> ToPreviewMap(List<InputRequest.CardTargetPreview> previews)
	{
		if (previews == null) return null;

		Dictionary<int, InputRequest.CardTargetPreview> map = new();
		foreach (InputRequest.CardTargetPreview preview in previews)
			map[preview.CardId] = preview;
		return map;
	}

	private void OnPlayCardSkipped()
	{
		// Skipping the card-play prompt is a pass (card id -1).
		HandleItemSelected(-1);
	}

	/// <summary>
	/// A scoped skip is still a pass on this window; the scope is what the host reads afterwards to
	/// decide how long to leave this faction alone.
	/// </summary>
	private void OnReactionSkipScoped(int scope)
	{
		_pendingReactionSkipScope = (ReactionSkipScope)scope;
		// Mirrored into the standing preference so the choice keeps applying to the windows that
		// follow. Read the factions BEFORE HandleItemSelected, which nulls CurrentCardPrompt.
		//
		// Every faction the prompt answers for, not just its representative: on a merged window the
		// player pressed one button about one prompt, and arming only one of their factions would keep
		// the merged prompts coming and make the button look broken.
		if (CurrentCardPrompt != null)
			foreach (Faction faction in CurrentCardPrompt.Answering)
				ReactionSkipPreference.Set(faction, (ReactionSkipScope)scope);
		HandleItemSelected(-1);
	}

	/// <summary>
	/// Read and clear the scope chosen for the prompt that just closed. Read once, by the request's
	/// Handle() right after the card selection resolves, so a stale scope cannot leak into the next
	/// prompt (SetCardSelectionActive resets it on entry as a second guard).
	/// </summary>
	public ReactionSkipScope TakeReactionSkipScope()
	{
		ReactionSkipScope scope = _pendingReactionSkipScope;
		_pendingReactionSkipScope = ReactionSkipScope.NONE;
		return scope;
	}

	/// <summary>
	/// Release an active card-selection prompt as a pass without the player clicking anything. Registered
	/// with <see cref="PendingLocalInput"/> by the requests that await the CardSelected signal, so the
	/// host abandoning a request (input timeout, error recovery) tears the prompt down through exactly
	/// the same path as the Skip button — including emitting CardSelected, which is what releases the
	/// awaiting handler. Without it those three prompts stayed live and clickable on a dead request.
	/// </summary>
	public void CancelCardSelection()
	{
		if (_pickCompletion != null) FinishPick(new List<int>());
		else HandleItemSelected(-1);
	}

	/// <summary>
	/// Re-draw the open card prompt over whatever is on the hand display now — the way back from
	/// browsing another faction's hand. A no-op returning false when no prompt is open. The
	/// CardSelected subscription lives on the display node rather than on the card nodes, so
	/// re-showing does not disturb the handler that is awaiting the answer.
	/// </summary>
	public static bool ShowCurrentCardPrompt()
	{
		if (CurrentCardPrompt == null || FactionHandDisplay.Current == null)
		{
			return false;
		}

		FactionHandDisplay.Current.Show(
			DrawnCardIds(CurrentCardPrompt), CurrentCardPrompt.Faction, CurrentCardPrompt.SelectableCardIds,
			CurrentCardPrompt.SeparateNonHandCards, CurrentCardPrompt.IsReactionWindow,
			CurrentCardPrompt.Answering, CurrentCardPrompt.OptionCards, CurrentCardPrompt.Pick);
		return true;
	}

	/// <summary>
	/// What the hand display actually draws for <paramref name="prompt"/>: the host's offer, plus the
	/// faction's active table cards when the player has asked for those
	/// (<see cref="GameSettings.ShowActiveCardsInFan"/>) and this is the hand-play prompt — they land
	/// in the side fan beside the cards that activate instead of a play, greyed out because the host
	/// never offered them.
	///
	/// Resolved here on every draw rather than folded into <see cref="ActiveCardPrompt.DisplayCardIds"/>
	/// once: the record stays a faithful copy of what the host sent, and toggling the setting mid-prompt
	/// takes effect on the next draw instead of being frozen at the moment the prompt opened. The extra
	/// ids are this peer's own faction's piles, already replicated — nothing new goes on the wire, and
	/// the faction row's Active Cards button is untouched.
	/// </summary>
	private static List<int> DrawnCardIds(ActiveCardPrompt prompt)
	{
		if (!prompt.IsHandPlay || !GameSettings.IsShowActiveCardsInFan)
			return prompt.DisplayCardIds;

		// Null before the game state exists, and on a faction with no deck — same guard, and same
		// fallback, as FactionHandDisplay's own split of the hand from the side fan.
		DeckState deck = FactionState.ForEnum(prompt.Faction)?.DeckState;
		if (deck == null) return prompt.DisplayCardIds;

		return prompt.DisplayCardIds
			.Concat(deck.StatusCardIds)
			.Concat(deck.ResponseCardIds)
			.Distinct()
			.ToList();
	}

	private void HandleItemSelected(int cardId)
	{
		ClosePrompt();
		EventBus.Emit("CardSelected", cardId);
	}

	/// <summary>Tears down whichever card prompt is open, one-click or pick, without answering it.</summary>
	private void ClosePrompt()
	{
		// The prompt is answered, so its hover glow must go: nothing else clears it on this path, and a
		// country left lit would stay lit through the country-selection prompt that follows and beyond.
		CardTargetPreviewDisplay.ClearAll();
		CurrentCardPrompt = null;
		FactionHandDisplay.Current.CardSelected -= HandleItemSelected;
		FactionHandDisplay.Current.PickConfirmed -= OnPickConfirmed;
		EventBus.Instance.SelectionSkipped -= OnPlayCardSkipped;
		EventBus.Instance.SelectionSkipped -= OnPickAlternative;
		// Unconditional: the host's abort path (CancelCardSelection on timeout or error recovery)
		// comes through here too, and an unsubscribe/hide that never ran would leave the scoped
		// buttons live over the next prompt. Both are no-ops when they were never set up.
		EventBus.Instance.ReactionSkipScoped -= OnReactionSkipScoped;
		ReactionSkipScopeButton.HideAll();
		// Back to the plain label. One shared button serves the country, unit and battle-target
		// selections too, and none of those set their own text — a cost left on it would follow the
		// hand-play prompt onto the very next board selection.
		if (SelectionSkipButton.Current != null)
			SelectionSkipButton.Current.ButtonText = "HUD_BTN_SKIP";
		SelectionSkipButton.Current?.Hide();
		FactionHandDisplay.Current.Hide();
		// The trigger context is its own node now, so hiding the hand no longer takes it down with it.
		TriggerContextDisplay.Current?.Hide();
		EventBus.Emit(EventBus.SignalName.CardPromptClosed);
		RecallablePrompts.Clear(CardPromptRecall.Instance);
	}

	public override void _Ready()
	{
		if(SessionIdentity.IsLocalAuthority(this))
		{
			Current = this;
			Camera.Enabled = true;
			AddChild(new BoardTouch { Name = "BoardTouch" });
			// Deferred: the board sits under containers whose layout pass has not necessarily run by
			// the time the Player scene is ready, and framing it means measuring its rect.
			Callable.From(FrameBoard).CallDeferred();
		}
		else
		{
			// Remote player's camera must be disabled so only the local
			// player's camera renders the viewport.
			Camera.Enabled = false;
		}
	}

	/// <summary>
	/// Drops the static the moment this node is deleted, so the next game (or the tail of this one)
	/// never reaches through a freed handle. Predelete rather than _ExitTree: leaving the tree is not
	/// the end of the node, and a reparent must not blank a live Current.
	/// </summary>
	public override void _Notification(int what)
	{
		if (what == NotificationPredelete && Current == this)
			Current = null;
	}

	public override void _EnterTree()
	{
		if (Camera == null) return;

		Camera.Position = DEFAULT_POSITION;
		Camera.Zoom = DEFAULT_ZOOM;
		zoom = DEFAULT_ZOOM.X;
	}

	/// <summary>True while something else drives the camera (the faction intro): no pan or zoom input.</summary>
	public bool CameraLocked { get; set; }

	public override void _Process(double delta)
	{
		if (!CameraLocked) KeyboardMovement();
		ApplyCameraBounds();
	}

	/// <summary>
	/// Clamps the camera's limits, zoom range and position to the board backdrop
	/// (<see cref="NodeUtilities.BoardBounds"/>), so the viewport can never show anything outside the
	/// BackgroundPanel. Re-derived every frame rather than cached once: it costs one transform multiply,
	/// and it means moving or resizing the BackgroundPanel — in the editor or at runtime — retunes the
	/// camera with no further wiring. A no-op while the board is not in the tree (menu, lobby,
	/// headless), which is why the opening <see cref="FrameBoard"/> is not enough on its own.
	///
	/// Position is clamped here rather than left to Camera2D's own limits: those clamp the rendered
	/// transform but leave the camera's own position wherever it was written, so panning or a
	/// <see cref="ZoomToCountryAnimation"/> tween aimed off-board would park the node out there and
	/// the next keypress would appear to do nothing.
	///
	/// Everything here is global space, and <c>Camera.Position</c> is not: the camera hangs off the
	/// Player scene, which is added under Game/Players — a Node2D at a non-zero offset. Clamping the
	/// local Position against the global board rect therefore parks the camera off the board by exactly
	/// that offset, and the (correctly global) Limit* then freeze the rendered view against a board
	/// edge, which looks like a camera that cannot move at all. Hence GlobalPosition.
	/// </summary>
	private void ApplyCameraBounds()
	{
		if (Camera == null) return;

		Rect2? bounds = NodeUtilities.Instance?.BoardBounds;
		if (bounds == null) return;

		Rect2 board = bounds.Value;
		Vector2 extra = ExtraReach(board);
		Camera.LimitLeft = Mathf.RoundToInt(board.Position.X - extra.X);
		Camera.LimitTop = Mathf.RoundToInt(board.Position.Y - extra.Y);
		Camera.LimitRight = Mathf.RoundToInt(board.End.X + extra.X);
		Camera.LimitBottom = Mathf.RoundToInt(board.End.Y + extra.Y);

		Camera.GlobalPosition = ClampToBoard(Camera.GlobalPosition, board);
	}

	/// <summary>Where the camera ends up when put at <paramref name="at"/>, which a running tween may take past the board.</summary>
	public Vector2 ClampToBoard(Vector2 at) => NodeUtilities.Instance?.BoardBounds is Rect2 board ? ClampToBoard(at, board) : at;

	/// <summary>How far, in board units, the phone can always pan from the middle of the board, sideways and up or down.</summary>
	private static readonly Vector2 PHONE_ROOM = new(500f, 750f);

	/// <summary>
	/// What the phone may show past each edge of the backdrop: just enough to leave
	/// <see cref="PHONE_ROOM"/> when zoomed out, where the backdrop is hardly larger than the screen.
	/// Game.tscn paints the backdrop past its own edges for this. Zero on the desktop.
	/// </summary>
	private Vector2 ExtraReach(Rect2 board)
	{
		if (!PhoneLayout.IsActive) return Vector2.Zero;
		Vector2 halfView = GetViewport().GetVisibleRect().Size / (2f * Camera.Zoom);
		return (PHONE_ROOM + halfView - board.Size / 2f).Max(Vector2.Zero);
	}

	private Vector2 ClampToBoard(Vector2 at, Rect2 board)
	{
		// AnchorMode is the default DragCenter, so the camera position is the centre of the view and the
		// legal centres are the board inset by half a viewport. MinZoomLevel already keeps that
		// half-extent under half the board, but Max guards the degenerate case anyway — an inverted
		// range would otherwise snap the camera to the far edge.
		Vector2 halfExtent = GetViewport().GetVisibleRect().Size / (2f * Camera.Zoom);
		Vector2 extra = ExtraReach(board);
		Vector2 min = board.Position + halfExtent - extra;
		Vector2 max = board.End - halfExtent + extra;
		// The tilted 3D view reaches further north than the flat one, so it has to stop sooner,
		// except to show a country: that one belongs in the middle, as in 2D.
		if (Board3D.Active is { IsVisiting: false } tilted) min.Y = Mathf.Max(min.Y, tilted.NorthLimit(Camera.Zoom.Y, CameraLocked) - (CameraLocked ? 0 : extra.Y));
		return new Vector2(
			Mathf.Clamp(at.X, min.X, Mathf.Max(min.X, max.X)),
			Mathf.Clamp(at.Y, min.Y, Mathf.Max(min.Y, max.Y)));
	}

	/// <summary>
	/// The opening framing: the whole board — the framed map, not the backdrop it sits on — fitted into
	/// the viewport and centred. This is also what pulls the blind DEFAULT_POSITION/DEFAULT_ZOOM written
	/// in <see cref="_EnterTree"/> onto something meaningful. Falls back to the backdrop, and is a no-op
	/// with neither to measure (menu, headless).
	/// </summary>
	private void FrameBoard()
	{
		Rect2? bounds = NodeUtilities.Instance?.BoardFrameBounds ?? NodeUtilities.Instance?.BoardBounds;
		if (Camera == null || bounds == null) return;

		zoom = FitZoom(bounds.Value);
		// Zoom before position: ApplyCameraBounds derives the legal centres from the current zoom, so
		// clamping at the old one would park the camera somewhere this zoom never asked for.
		ApplyZoom();
		Camera.GlobalPosition = bounds.Value.GetCenter();
		ApplyCameraBounds();
	}

	/// <summary>
	/// The zoom at which <paramref name="rect"/> fits entirely inside the viewport — Min, so the axis
	/// that does not match the viewport aspect gets slack rather than being cropped. Contrast
	/// <see cref="MinZoomLevel"/>, which takes the Max because it is asking the opposite question: how
	/// far out the backdrop can still cover the viewport.
	/// </summary>
	private float FitZoom(Rect2 rect)
	{
		if (rect.Size.X <= 0 || rect.Size.Y <= 0) return zoom;

		Vector2 viewport = GetViewport().GetVisibleRect().Size;
		return Mathf.Min(viewport.X / rect.Size.X, viewport.Y / rect.Size.Y);
	}

	/// <summary>
	/// The furthest out the player may zoom: whatever still keeps the whole viewport inside the board,
	/// falling back to <see cref="MIN_ZOOM_LEVEL"/> when there is no board to measure against. On the
	/// phone it is the opening view: the whole map, which any further out would only make smaller.
	/// </summary>
	private float MinZoomLevel
	{
		get
		{
			Rect2? bounds = NodeUtilities.Instance?.BoardBounds;
			if (bounds == null || bounds.Value.Size.X <= 0 || bounds.Value.Size.Y <= 0)
				return MIN_ZOOM_LEVEL;
			if (PhoneLayout.IsActive && NodeUtilities.Instance.BoardFrameBounds is Rect2 frame)
				return Mathf.Max(MIN_ZOOM_LEVEL, FitZoom(frame));

			Vector2 viewport = GetViewport().GetVisibleRect().Size;
			float fitZoom = Mathf.Max(viewport.X / bounds.Value.Size.X, viewport.Y / bounds.Value.Size.Y);
			return Mathf.Max(MIN_ZOOM_LEVEL, fitZoom);
		}
	}

	private void KeyboardMovement()
	{
		if (Camera == null) return;

		// Polled, so a focused text field (chat) does not swallow it: typing WASD would pan the board.
		if (GetViewport().GuiGetFocusOwner() is LineEdit or TextEdit) return;

		int inputUp = Input.IsActionPressed("ui_up") ? 1 : 0;
		int inputDown = Input.IsActionPressed("ui_down") ? 1 : 0;
		int inputLeft = Input.IsActionPressed("ui_left") ? 1 : 0;
		int inputRight = Input.IsActionPressed("ui_right") ? 1 : 0;

		float zoomMultiplier = Mathf.Clamp(10 - zoom, 1, 10);
		float xDelta = (-inputLeft + inputRight) * CAMERA_SPEED;
		float yDelta = (-inputUp + inputDown) * CAMERA_SPEED;
		Vector2 delta = new Vector2(xDelta, yDelta) * zoomMultiplier;
		// Global, to agree with ApplyCameraBounds — see the note there on the Player's parent offset.
		Camera.GlobalPosition += delta;
	}

	/// <summary>Moves the camera so the board point at <paramref name="from"/> on the screen comes to <paramref name="to"/>.</summary>
	public void PanBoard(Vector2 from, Vector2 to)
	{
		if (Camera == null) return;
		Camera.GlobalPosition += BoardPointAt(from) - BoardPointAt(to);
		ApplyCameraBounds();
	}

	/// <summary>Zooms by <paramref name="factor"/>, keeping the board point at <paramref name="around"/> on the screen in place.</summary>
	public void ZoomBoard(float factor, Vector2 around)
	{
		if (Camera == null) return;
		Vector2 reach = BoardPointAt(around) - BoardPointAt(GetViewport().GetVisibleRect().Size / 2f);
		// The camera's own zoom, not the field: an animation moves the one without the other.
		float before = Camera.Zoom.X;
		zoom = before * factor;
		ApplyZoom();
		Camera.GlobalPosition += reach * (1f - before / Camera.Zoom.X);
		ApplyCameraBounds();
	}

	private Vector2 BoardPointAt(Vector2 screen) => Board3D.Active?.BoardPointAt(screen)
		?? Camera.GlobalPosition + (screen - GetViewport().GetVisibleRect().Size / 2f) / Camera.Zoom;

	public override void _UnhandledInput(InputEvent e)
	{
		HandleInput(e);
	}

	private void HandleInput(InputEvent e)
	{
		if (e is InputEventMouse mouseEvent)
		{
			HandleMouseInput(mouseEvent);
		}
		else if (e is InputEventKey keyEvent)
		{
			HandleKeyboardInput(keyEvent);
		}
	}

	private void HandleMouseInput(InputEventMouse e)
	{
		if (e is InputEventMouseButton && !CameraLocked)
		{
			if (Input.IsActionPressed("game_zoom_in"))
				ZoomIn();
			if (Input.IsActionPressed("game_zoom_out"))
				ZoomOut();
		}
	}

	private void HandleKeyboardInput(InputEventKey keyEvent)
	{
		_previouslyPressedKeyboardButtons = new(_currentlyPressedKeyboardButtons);
		_currentlyPressedKeyboardButtons.Clear();        

		if (keyEvent.IsPressed())
		{
			_currentlyPressedKeyboardButtons.Add(keyEvent);
		}

		foreach (var prev in _previouslyPressedKeyboardButtons)
		{
			bool stillPressed = _currentlyPressedKeyboardButtons.Any(curr => curr.Keycode == prev.Keycode);
			if (!stillPressed)
			{
				EmitSignal(SignalName.KeyClicked, keyEvent);
			}
		}
	}

	public void EnableRayTraceCasting()
	{
		_rayTraceCaster ??= new RayTraceCaster(this);
	}

	public void DisableRayTraceCasting()
	{
		_rayTraceCaster = null;
	}

	private void ZoomIn()
	{
		if (zoom < MAX_ZOOM_LEVEL)
		{
			zoom += ZOOM_STEP;
			ApplyZoom();
		}
		
	}

	private void ZoomOut()
	{
		if (zoom > MinZoomLevel)
		{
			zoom -= ZOOM_STEP;
			ApplyZoom();
		}
	}

	private void ApplyZoom()
	{
		if (Camera == null) return;
		// The floor is the board-fit zoom, not MIN_ZOOM_LEVEL: DEFAULT_ZOOM is set blind in
		// _EnterTree and a small board would make it show past the edges.
		zoom = Mathf.Clamp(zoom, MinZoomLevel, MAX_ZOOM_LEVEL);
		Camera.Zoom = new Vector2(zoom, zoom);
		ApplyCameraBounds();
	}
}
