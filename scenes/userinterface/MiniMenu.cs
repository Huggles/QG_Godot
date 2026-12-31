using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

public partial class MiniMenu : Control
{


	public Control MiniMenuContainer => GetNode<Control>("%MiniMenuHBox");
	public MarginTextureButton GameMenuButton => GetNode<MarginTextureButton>("%GameMenuButton");
	public MarginTextureButton VisibilityButton =>GetNode<MarginTextureButton>("%VisibilityButton");
	public ShowActionButton ShowActionButton => GetNode<ShowActionButton>("%ShowActionButton");
	public MarginTextureButton DeckCompositionButton => GetNode<MarginTextureButton>("%DeckCompositionButton");
	public MarginTextureButton ScoreHistoryButton => GetNode<MarginTextureButton>("%ScoreHistoryButton");
	public MarginTextureButton ChatButton => GetNode<MarginTextureButton>("%ChatButton");
	public DeckCompositionPanel DeckCompositionPanel => GetNode<DeckCompositionPanel>("%DeckCompositionPanel");
	public PanelContainer MiniMenuModal => GetNode<PanelContainer>("%MiniMenuModal");

	public Button ToggleCountryLabelsButton => GetNode<Button>("%CountryLabelsButton");
	public Button WorldPresentationButton => GetNode<Button>("%WorldPresentationButton");
	public Button PlayersButton => GetNode<Button>("%PlayersButton");
	public Button Board3DButton => GetNode<Button>("%Board3DButton");
	public Button OccupiedColorsButton => GetNode<Button>("%OccupiedColorsButton");

	public bool VisibilityModalOpen = false;

	/// <summary>
	/// The faction whose hand this menu put on the display, or NONE when it did not.
	///
	/// A property rather than a field so every one of the four places that ends browsing keeps
	/// <see cref="HandBrowsing"/> in step — browsing is claimed over a live input request rather than
	/// instead of one, so dropping it is what hands the display back to the prompt underneath.
	/// </summary>
	private Faction BrowsingFaction
	{
		get => _browsingFaction;
		set
		{
			_browsingFaction = value;
			HandBrowsing.Current = value;
			RefreshShowActionButton();
		}
	}
	private Faction _browsingFaction = Faction.NONE;

	// Called when the node enters the scene tree for the first time.
	public override void _Ready()
	{
		MiniMenuModal.Visible = false;
		GameMenuButton.TextureButton.TooltipText = "HUD_MINIMENU_TOOLTIP_MENU";
		// Unlike Escape, a click opens the menu even over a prompt: it is an explicit ask, and Resume hands the prompt back.
		GameMenuButton.TextureButton.Pressed += () => GameMenuModal.Open(GetTree().CurrentScene);
		VisibilityButton.TextureButton.Pressed += OnVisibilityButtonPressed;
		ShowActionButton.Pressed += OnShowActionButtonPressed;

		// On the inner button: it stops the mouse, so a tooltip on the margin around it would never show.
		DeckCompositionButton.TextureButton.TooltipText = "HUD_MINIMENU_TOOLTIP_DECKS";
		DeckCompositionButton.TextureButton.Pressed += DeckCompositionPanel.Toggle;
		ScoreHistoryButton.TextureButton.TooltipText = "HUD_MINIMENU_TOOLTIP_SCORE";
		ScoreHistoryButton.TextureButton.Pressed += OnScoreHistoryButtonPressed;

		ChatButton.TextureButton.TooltipText = "HUD_MINIMENU_TOOLTIP_CHAT";
		ChatButton.TextureButton.Pressed += () => ChatBox.Current?.Toggle();
		PhoneLayout.Changed += RefreshChatButton;
		ChatBox.UnreadChanged += RefreshChatButton;
		RefreshChatButton();

		ToggleCountryLabelsButton.ButtonPressed = GameSettings.ShowCountryLabels;
		ToggleCountryLabelsButton.Pressed += () => {
			EventBus.Instance.EmitSignal(EventBus.SignalName.CountryNamesToggled, ToggleCountryLabelsButton.ButtonPressed);
			GameSettings.Instance.SetShowCountryLabels(ToggleCountryLabelsButton.ButtonPressed);
		};

		PlayersButton.ButtonPressed = GameSettings.ShowPlayersPanel;
		PlayersButton.Pressed += () => {
			GameSettings.Instance.SetShowPlayersPanel(PlayersButton.ButtonPressed);
			PlayersPanel.Current?.Refresh();
		};

		Board3DButton.Pressed += ToggleBoard3D;
		RefreshBoard3DButton();

		OccupiedColorsButton.ButtonPressed = GameSettings.ShowOccupiedColors;
		OccupiedColorsButton.Pressed += () => GameSettings.Instance.SetShowOccupiedColors(OccupiedColorsButton.ButtonPressed);

		WorldPresentationButton.Pressed += CycleWorldPresentationMode;
		RefreshWorldPresentationButton();

		// The local player's factions are not known yet when this menu enters the tree, so
		// rebuild the card backs whenever the assignment can have changed.
		EventBus.Instance.FactionsAssigned += AddFactionButtons;
		EventBus.Instance.GameSessionStarted += AddFactionButtons;
		EventBus.Instance.UserInterfaceReady += AddFactionButtons;

		HotSeat.HolderChanged += OnHotSeatHolderChanged;
		EventBus.Instance.CardPromptOpened += OnCardPromptOpened;
		EventBus.Instance.RecallablePromptChanged += RefreshShowActionButton;

		AddFactionButtons();
		RefreshShowActionButton();
		AddChild(new ToolbarHider(GetNode<Control>("%MiniMenuContainer"), IsInUse));
	}

	/// <summary>Whether something opened from here is still up, or the chat button has an unread message to show.</summary>
	private bool IsInUse() => VisibilityModalOpen || BrowsingFaction != Faction.NONE || DeckCompositionPanel.Visible
		|| ChatBox.Current is { } chat && (chat.Visible || chat.HasUnread);

	public override void _ExitTree()
	{
		// HandBrowsing is a process-wide static, so a session torn down mid-browse would leave the
		// next game's FactionHandDisplay refusing to follow the turn.
		HandBrowsing.Reset();
		PhoneLayout.Changed -= RefreshChatButton;
		HotSeat.HolderChanged -= OnHotSeatHolderChanged;
		ChatBox.UnreadChanged -= RefreshChatButton;

		if (EventBus.Instance != null)
		{
			EventBus.Instance.FactionsAssigned -= AddFactionButtons;
			EventBus.Instance.GameSessionStarted -= AddFactionButtons;
			EventBus.Instance.UserInterfaceReady -= AddFactionButtons;
			EventBus.Instance.CardPromptOpened -= OnCardPromptOpened;
			EventBus.Instance.RecallablePromptChanged -= RefreshShowActionButton;
		}
	}

	private readonly Dictionary<Faction, MarginTextureButton> _factionButtons = new Dictionary<Faction, MarginTextureButton>();
	private List<Faction> _displayedFactions = new List<Faction>();

	/// <summary>Only the player holding the device gets a button, for their own hand.</summary>
	private void OnHotSeatHolderChanged()
	{
		BrowsingFaction = Faction.NONE;
		AddFactionButtons();
	}

	private void AddFactionButtons()
	{
		List<Faction> localPlayerFactions = PlayerFactionRegistry.GetLocalPlayerFactions().Where(HotSeat.MaySee).ToList();
		if (_displayedFactions.SequenceEqual(localPlayerFactions))
		{
			return;
		}

		// Faction assignment can land before the game state does. Leave the buttons for a later
		// event rather than building them off a half-populated state.
		if (localPlayerFactions.Any(faction => FactionState.ForEnum(faction) == null))
		{
			return;
		}

		foreach (MarginTextureButton factionButton in _factionButtons.Values)
		{
			MiniMenuContainer.RemoveChild(factionButton);
			factionButton.QueueFree();
		}
		_factionButtons.Clear();

		foreach (Faction faction in localPlayerFactions)
		{
			FactionState factionState = FactionState.ForEnum(faction);
			Texture2D cardTexture = factionState.FactionData.CardBackTexture;

			MarginTextureButton marginTextureButton = AssetRepository.MarginTextureButtonScenePacked.Instantiate<MarginTextureButton>();
			marginTextureButton.Name = $"{faction}CardBackButton";
			marginTextureButton.TextureNormal = cardTexture;
			marginTextureButton.TexturePressed = cardTexture;
			marginTextureButton.TooltipText = string.Format(Tr("HUD_MINIMENU_SHOW_HAND"), GameTerms.FactionName(faction));

			MiniMenuContainer.AddChild(marginTextureButton);
			// Captured rather than read back off the sender: the button carries no faction of its own.
			marginTextureButton.TextureButton.Pressed += () => OnFactionButtonPressed(faction);
			_factionButtons[faction] = marginTextureButton;
		}

		_displayedFactions = localPlayerFactions;
	}

	/// <summary>
	/// Puts the faction's hand on the shared <see cref="FactionHandDisplay"/>, or takes it back off
	/// when that faction is already the one being browsed.
	///
	/// Nothing browsed this way is selectable — an empty selectable set is passed explicitly. The
	/// display is the same node an open card prompt draws into and it keeps the prompt's CardSelected
	/// subscription alive while browsing, so a clickable card here would answer that prompt with a
	/// card the host never offered.
	/// </summary>
	private void OnFactionButtonPressed(Faction faction)
	{
		if (FactionHandDisplay.Current == null)
		{
			return;
		}

		// Guarded on FactionState rather than on DeckState: DeckState.ForFaction dereferences the
		// FactionState, which is null until the game state has arrived.
		FactionState factionState = FactionState.ForEnum(faction);
		DeckState deckState = factionState?.DeckState;
		// Hoisted above the toggle branches, which both read the hand: the second one dereferenced
		// factionState directly and would NRE before the game state arrived.
		if (deckState == null)
		{
			return;
		}

		// Pressing the card back of the hand already on the display puts it away again. This used to bail
		// out instead of toggling, which left the button dead on the second press — and toggling off is now
		// how a player gets back a prompt that browsing auto-parked.
		if (BrowsingFaction == faction)
		{
			CloseBrowsing();
			return;
		}

		// The prompt this peer is being asked right now already covers this hand, so browse would only
		// replace live choices with a dead copy of them. Show the prompt instead.
		if (PromptCoversHand(faction, deckState))
		{
			CloseBrowsing();
			return;
		}

		// FactionHandDisplay sits below the modal band, so a hand browsed while a prompt modal is up would
		// be drawn behind it. Put the prompt aside instead — the recall button brings it back, and parking
		// never answers it.
		ModalStack.Current?.ParkTopRequest();

		BrowsingFaction = faction;
		FactionHandDisplay.Current.Show(deckState.HandCardIds, faction, new List<int>());
	}

	/// <summary>
	/// Whether the card prompt open on this peer is already a view of this faction's hand — in which case
	/// pressing the card back must hand that prompt back rather than browse over it, since browsing draws
	/// the same cards with nothing selectable.
	///
	/// <see cref="InputManager.CurrentCardPrompt"/> being non-null is what makes this "the request is for
	/// this instance": the prompt is only ever opened from a request's Handle(), which runs on the target
	/// peer alone, and it is cleared the moment the request is answered.
	/// </summary>
	private static bool PromptCoversHand(Faction faction, DeckState deckState)
	{
		ActiveCardPrompt prompt = InputManager.CurrentCardPrompt;
		if (prompt == null || prompt.Faction != faction)
		{
			return false;
		}

		// The hand-play prompt is the hand, plus the table cards that can be activated instead of playing
		// one — so it covers the hand even though its display set is deliberately wider than it. The
		// card-id comparison below cannot see that, which is why the request says so itself. An option
		// prompt draws no hand cards, so its empty card set must not read as covering the hand.
		return prompt.IsHandPlay
			|| (prompt.OptionCards is not { Count: > 0 } && !prompt.DisplayCardIds.Except(deckState.HandCardIds).Any());
	}

	/// <summary>
	/// Leaves browsing mode: hands the display back to the open card prompt if there is one, so a
	/// player who looked away mid-prompt gets their actual choices back rather than a dead hand.
	/// Failing that, gives back a modal prompt that browsing auto-parked to make room for itself.
	/// </summary>
	private void CloseBrowsing()
	{
		BrowsingFaction = Faction.NONE;
		if (InputManager.ShowCurrentCardPrompt())
		{
			return;
		}

		FactionHandDisplay.Current.Hide();
		ModalStack.Current?.Recall();
	}

	/// <summary>Opens the score history on the local player's first faction, or whoever is on turn.</summary>
	private void OnScoreHistoryButtonPressed()
	{
		Faction faction = PlayerFactionRegistry.GetLocalPlayerFactions().FirstOrDefault(Faction.NONE);
		if (faction == Faction.NONE) faction = GameFlow.Instance?.CurrentFaction ?? StaticGameData.PlayableFactions.FirstOrDefault();
		ScoreHistoryDialog.Open(GetTree().CurrentScene, faction);
	}

	/// <summary>Through CloseBrowsing while browsing, so the browsed hand is taken down rather than left under the prompt.</summary>
	private void OnShowActionButtonPressed()
	{
		if (BrowsingFaction != Faction.NONE) CloseBrowsing();
		else RecallablePrompts.Recall();
	}

	/// <summary>Only on the phone: with a mouse the chat opens by itself. The dot is an unread player message.</summary>
	private void RefreshChatButton()
	{
		ChatButton.Visible = PhoneLayout.IsActive;
		GetNode<Control>("%ChatUnreadDot").Visible = ChatBox.Current?.HasUnread == true;
	}

	private void OnCardPromptOpened(int faction)
	{
		// The prompt drew itself over whatever was being browsed.
		BrowsingFaction = Faction.NONE;
	}

	/// <summary>Shown only while the prompt in <see cref="RecallablePrompts"/> is off screen; its tooltip names what comes back.</summary>
	private void RefreshShowActionButton()
	{
		IRecallablePrompt prompt = RecallablePrompts.Current;
		ShowActionButton.Visible = prompt is { IsOnScreen: false };
		ShowActionButton.TooltipText = prompt?.RecallTooltip ?? "";
	}

	public void OnVisibilityButtonPressed()
	{
		VisibilityModalOpen = !VisibilityModalOpen;
		RefreshBoard3DButton(); // the settings may have changed the look
		MiniMenuModal.Visible = VisibilityModalOpen;
		// The popup opens upward over the chat; clicks follow tree order, so z_index alone is not enough.
		if (VisibilityModalOpen) MoveToFront();
	}

	/// <summary>
	/// The view the map is currently drawing. Held here rather than read back off a CountryScene because
	/// this button is what decides it: every country follows the signal, so the menu is the one place the
	/// current value exists. Session-only — unlike its two neighbours in this modal it is not persisted,
	/// so the map always opens in Normal.
	/// </summary>
	private WorldPresentationMode _worldPresentationMode = WorldPresentationMode.Normal;

	/// <summary>
	/// Steps to the next <see cref="WorldPresentationMode"/> and tells the map. Walks Enum.GetValues and
	/// wraps rather than branching Normal/Tactical, so a third view added to the enum joins the rotation
	/// with no change here — which is also why this is a plain button and not a two-state toggle.
	/// </summary>
	private void CycleWorldPresentationMode()
	{
		WorldPresentationMode[] modes = Enum.GetValues<WorldPresentationMode>();
		int next = (Array.IndexOf(modes, _worldPresentationMode) + 1) % modes.Length;
		_worldPresentationMode = modes[next];

		EventBus.Emit(EventBus.SignalName.WorldPresentationViewChanged, (int)_worldPresentationMode);
		RefreshWorldPresentationButton();
	}

	/// <summary>Board3D reads the setting every frame, so saving it is what switches the board.</summary>
	private void ToggleBoard3D()
	{
		GameSettings.Instance.SetShowBoard3D(!GameSettings.ShowBoard3D);
		RefreshBoard3DButton();
	}

	/// <summary>Also shows the occupied colors row only with the board that has them.</summary>
	private void RefreshBoard3DButton()
	{
		Board3DButton.Text = GameSettings.ShowBoard3D ? "Board: 3D" : "Board: 2D";
		OccupiedColorsButton.Visible = GameSettings.ShowBoard3D && GameSettings.BoardLook == BoardLook.Realistic;
	}

	/// <summary>
	/// Labels the button with the view currently on screen, not the one the next press would bring up:
	/// the other rows in this modal read as state rather than as actions, and a row that named its own
	/// destination would disagree with them.
	/// </summary>
	private void RefreshWorldPresentationButton()
	{
		WorldPresentationButton.Text = $"View: {_worldPresentationMode}";
	}
}
