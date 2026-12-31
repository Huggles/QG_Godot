using Godot;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// One faction in the flagpole column on the left: a pennant with the flag at the hoist, carrying the
/// draw-deck count and fans of the status and response cards in play, and a tail in the faction's colour tucked behind the flag.
/// Clicking the pennant slides the tail out to show the hand, the score and pieces in reserve, and the
/// next click tucks it away. The faction whose turn it is flies hardest.
/// </summary>
public partial class FactionInfoRow : Control
{
	public Faction Faction;
	private FactionState FactionState => FactionState.ForEnum(Faction);

	private static readonly Shader ClothShader = GD.Load<Shader>("res://scenes/userinterface/FactionInfo/PennantCloth.gdshader");

	private ColorRect Cloth => GetNode<ColorRect>("%Cloth");
	private Label ScoreLabel => GetNode<Label>("%ScoreLabel");
	private Button FactionInfoButton => GetNode<Button>("%FactionInfoButton");
	private CenterContainer HeadArea => GetNode<CenterContainer>("%HeadArea");
	private Control TailClip => GetNode<Control>("%TailClip");
	private VBoxContainer Stats => GetNode<VBoxContainer>("%Stats");
	private HBoxContainer Pieces => GetNode<HBoxContainer>("%Pieces");
	private Button HandButton => GetNode<Button>("%HandButton");
	private Button DeckButton => GetNode<Button>("%DeckButton");
	private HBoxContainer ArmyCell => GetNode<HBoxContainer>("%ArmyCell");
	private TextureRect ArmyIcon => GetNode<TextureRect>("%ArmyIcon");
	private TextureRect NavyIcon => GetNode<TextureRect>("%NavyIcon");
	private Label ArmyCountLabel => GetNode<Label>("%ArmyCountLabel");
	private Label NavyCountLabel => GetNode<Label>("%NavyCountLabel");
	private CardsAnimationControl CardsAnimationControl => GetNode<CardsAnimationControl>("CardsAnimationControl");

	// ── Pennant geometry ─────────────────────────────────────────────────────

	/// <summary>Width of the flag at the hoist: the pennant's height at the flag's own aspect, so the whole flag shows.</summary>
	private float Head = 104f;
	/// <summary>The tail slid out; it is never shorter than the counts printed on it need.</summary>
	private const float MinTail = 130f;
	/// <summary>How much tail shows past the flag while it is tucked away.</summary>
	private const float Stub = 20f;
	/// <summary>How quickly the tail slides toward its target; higher is snappier.</summary>
	private const float SlideRate = 14f;
	private const float Notch = 18f;
	/// <summary>The pennant's height at rest, and the headroom its cloth gets for the ripple.</summary>
	public const float Height = 52f;
	private const float RippleMargin = 8f;

	private ShaderMaterial _cloth;
	private float _fullTail = MinTail;
	private float _tail = Stub;
	/// <summary>Clicked open: the tail stays out until the next click on it.</summary>
	private bool _pinned;
	private bool _hovered;
	private int _shownScore = int.MinValue;
	private static readonly Color Ink = Colors.White;

	/// <summary>
	/// How much of the tail shows past the flag. The rest is slid behind the flag: the counts move with
	/// the cloth and are clipped at the seam, and the swallowtail stays at the visible end.
	/// </summary>
	public float Tail
	{
		get => _tail;
		set
		{
			_tail = value;
			Vector2 size = new(Head + _tail, Height);
			// Drawn into a rect with headroom on the free sides, so the ripple is never clipped.
			Cloth.Position = new Vector2(0, -RippleMargin);
			Cloth.Size = size + new Vector2(RippleMargin, 2 * RippleMargin);
			_cloth.SetShaderParameter("size", size);
			// A stub shorter than the swallowtail would cut into the flag.
			_cloth.SetShaderParameter("notch", Mathf.Min(Notch, _tail));
			FactionInfoButton.Size = size;
			TailClip.Size = new Vector2(_tail, Height);
			Stats.Position = Stats.Position with { X = StatsInset - (_fullTail - _tail) };
			SetStatsInteractive(_tail >= _fullTail - 1f);
			ShowPersona((_tail - Stub) / Mathf.Max(_fullTail - Stub, 1f));
		}
	}

	// ── AI persona ───────────────────────────────────────────────────────────

	/// <summary>The persona of the AI playing this faction, under the pennant; null for a human's faction or a production build.</summary>
	private BotPersonaView _personaView;
	private const float PersonaGap = 6f;

	/// <summary>Raised when the row's height changes as its persona view fades in or out, so the pole can follow.</summary>
	public event System.Action HeightChanged;

	/// <summary>
	/// Fades the persona view in with the tail (<paramref name="open"/>, 0 tucked to 1 out) and grows the row to hold it, so the
	/// pennants below move down rather than being covered. Only a fully shown view takes the mouse.
	/// </summary>
	private void ShowPersona(float open)
	{
		if (_personaView == null) return;
		open = Mathf.Clamp(open, 0f, 1f);
		_personaView.Visible = open > 0.01f;
		_personaView.Modulate = _personaView.Modulate with { A = open };
		_personaView.MouseFilter = open > 0.99f ? MouseFilterEnum.Pass : MouseFilterEnum.Ignore;
		float height = Height + (PersonaGap + _personaView.GetCombinedMinimumSize().Y) * open;
		if (Mathf.IsEqualApprox(height, CustomMinimumSize.Y)) return;
		CustomMinimumSize = CustomMinimumSize with { Y = height };
		HeightChanged?.Invoke();
	}

	/// <summary>Hangs the persona view under the pennant when an AI plays this faction, in debug mode.</summary>
	private void AddPersonaView()
	{
		if (!GameContext.IsDebugMode || !PlayerFactionRegistry.IsFactionAi(Faction)) return;
		_personaView = new BotPersonaView { Faction = Faction, Position = new Vector2(0, Height + PersonaGap) };
		AddChild(_personaView);
	}

	private bool _statsInteractive = true;

	/// <summary>
	/// The counts take the mouse only once the tail is fully out. Half slid, they sit under the stub
	/// and the flag's edge, and would swallow a click meant to pin the tail.
	/// </summary>
	private void SetStatsInteractive(bool interactive)
	{
		if (interactive == _statsInteractive) return;
		_statsInteractive = interactive;
		foreach (Control count in Stats.GetChildren().OfType<Container>().SelectMany(line => line.GetChildren().OfType<Control>()))
			count.MouseFilter = !interactive ? MouseFilterEnum.Ignore : count is Button ? MouseFilterEnum.Stop : MouseFilterEnum.Pass;
	}

	/// <summary>Where the counts sit on the tail when it is fully out.</summary>
	private const float StatsInset = 10f;

	/// <summary>
	/// Slides the tail out while pinned open, tucked otherwise; hover only brightens the cloth to show it
	/// is clickable. Hover is tested against the pennant's own rect, not the button's enter/exit: the
	/// counts are buttons on top of it and would read as leaving.
	/// </summary>
	public override void _Process(double delta)
	{
		Vector2 mouse = GetLocalMousePosition();
		bool hovered = new Rect2(0, 0, Head + _tail, Height).HasPoint(mouse);
		if (hovered != _hovered)
		{
			_hovered = hovered;
			_cloth.SetShaderParameter("hover", hovered ? 1f : 0f);
		}

		float target = _pinned ? _fullTail : Stub;
		if (Mathf.IsEqualApprox(_tail, target)) return;
		float next = Mathf.Lerp(_tail, target, 1f - Mathf.Exp(-SlideRate * (float)delta));
		Tail = Mathf.Abs(next - target) < 0.5f ? target : next;
	}

	public override void _Ready()
	{
		LoadUI();
	}

	public override void _ExitTree()
	{
		// The row is rebuilt when players join or leave: drop the popup if one of these pills owns it.
		if (HasPilePopup) foreach (Control pile in Piles.Append(FactionInfoButton)) PileDetailPopup.Current.HideFor(pile);
		PhoneLayout.Changed -= RefreshFans;
		if (EventBus.Instance != null)
		{
			EventBus.Instance.FactionScoredPoints -= OnFactionScoredPoints;
			EventBus.Instance.UnitDeployed -= OnUnitDeployed;
			EventBus.Instance.UnitRemoved -= OnUnitRemoved;
			EventBus.Instance.GameStateRecalculated -= SetUnitCounts;
			EventBus.Instance.GameStateRecalculated -= SetCardCounts;
			EventBus.Instance.GameStateRecalculated -= RefreshScore;
			EventBus.Instance.CardsDrawn -= OnCardsChanged;
			EventBus.Instance.CardsDiscarded -= OnCardsChanged;
			EventBus.Instance.NextStepStarted -= OnNextStepStarted;
			EventBus.Instance.GameChangeEventAfter -= OnGameChangeEventAfter;
		}
	}

	/// <summary>
	/// The dim state is derived from GameFlow.CurrentFaction, so it has to repaint wherever the turn can
	/// move — and NOT on NewTurnStarted, which only the host emits. Same pair as RoundTrack and TurnFactionTint.
	/// </summary>
	private void OnGameChangeEventAfter(string changeEventName)
	{
		SetModulation();
		// Also the catch-all for the card counters: a change event that declares RecalcScope.None
		// never reaches GameStateRecalculated, and three label writes are cheap enough to do unconditionally.
		SetCardCounts();
	}

	public void LoadUI()
	{
		FactionData data = FactionState.FactionData;
		Color factionColor = data.FactionColor;

		// One material per row: every pennant has its own flag, length and sway.
		Texture2D flag = data.FlagTexture;
		float aspect = (float)flag.GetWidth() / flag.GetHeight();
		Head = Mathf.Round(Height * aspect);
		HeadArea.Size = new Vector2(Head, Height);
		TailClip.Position = new Vector2(Head, 0);
		_cloth = new ShaderMaterial { Shader = ClothShader };
		_cloth.SetShaderParameter("flag", flag);
		_cloth.SetShaderParameter("tail_color", factionColor);
		_cloth.SetShaderParameter("head", Head);
		_cloth.SetShaderParameter("notch", Notch);
		_cloth.SetShaderParameter("margin", RippleMargin);
		_cloth.SetShaderParameter("phase", GD.Randf() * 10f);
		Cloth.Material = _cloth;

		FactionInfoButton.TooltipText = $"{GameTerms.FactionName(data.Faction)}\n{Tr(ToggleHint)}";
		HandButton.TooltipText = "HUD_FACTION_TOOLTIP_HAND";
		GetNode<Control>("%ScoreCell").TooltipText = "HUD_FACTION_TOOLTIP_VP";
		ArmyCell.TooltipText = "HUD_FACTION_TOOLTIP_ARMIES";
		GetNode<Control>("%NavyCell").TooltipText = "HUD_FACTION_TOOLTIP_NAVIES";

		// Each count label recolours independently, so neither may share a LabelSettings instance.
		ArmyCountLabel.LabelSettings = (LabelSettings)ArmyCountLabel.LabelSettings.Duplicate();
		NavyCountLabel.LabelSettings = (LabelSettings)NavyCountLabel.LabelSettings.Duplicate();

		// The minor factions this faction acts for share its pennant: their points fold into its score
		// and their pieces in reserve are printed after its own, in their own colour.
		_minors = StaticGameData.MinorsOf(Faction);
		if (HasAirForces(Faction)) AddCounter(Faction, UnitType.AIR_FORCE, null);
		foreach (Faction minor in _minors)
		{
			FactionData minorData = StaticGameData.FactionDataMap[minor];
			AddCounter(minor, UnitType.ARMY, minorData.FactionColor);
			if (minorData.NumberOfNavyUnits > 0) AddCounter(minor, UnitType.NAVY, minorData.FactionColor);
			if (minorData.NumberOfAirUnits > 0) AddCounter(minor, UnitType.AIR_FORCE, minorData.FactionColor);
		}

		AddPlayerName(FactionDisplay.PlayerNameFor(Faction));
		AddPersonaView();
		ApplyInk();
		// A row whose minor factions print more than the base tail holds slides out further.
		_fullTail = Mathf.Max(MinTail, StatsInset + Stats.GetCombinedMinimumSize().X + Notch + 10f);
		// Starts where the Open Faction Banners setting says, without sliding there on load.
		_pinned = GameSettings.Instance.FactionPennantsOpen;
		Tail = _pinned ? _fullTail : Stub;

		RefreshScore();
		SetUnitCounts();
		SetCardCounts();

		PhoneLayout.Changed += RefreshFans;
		EventBus.Instance.FactionScoredPoints += OnFactionScoredPoints;
		EventBus.Instance.UnitDeployed += OnUnitDeployed;
		EventBus.Instance.UnitRemoved += OnUnitRemoved;
		EventBus.Instance.GameStateRecalculated += SetUnitCounts;
		EventBus.Instance.GameStateRecalculated += SetCardCounts;
		// A snapshot or save restore sets FactionState.Score without a FactionScoredPoints.
		EventBus.Instance.GameStateRecalculated += RefreshScore;
		EventBus.Instance.CardsDrawn += OnCardsChanged;
		EventBus.Instance.CardsDiscarded += OnCardsChanged;
		// NextStepStarted, not NewTurnStarted: TurnStepCounter is a replicated property whose setter
		// emits this on every peer, so it is the one turn-boundary signal a client can rely on.
		EventBus.Instance.NextStepStarted += OnNextStepStarted;
		EventBus.Instance.GameChangeEventAfter += OnGameChangeEventAfter;
		// Hover only, like the history badges: the popup never takes the mouse, so enter and exit drive it.
		WirePileHover(DeckButton);
		FactionInfoButton.Pressed += OnFactionInfoButtonPressed;
		WirePhonePress(FactionInfoButton);
		WirePhonePress(DeckButton);
		SetModulation();
	}

	/// <summary>
	/// Counts are printed straight onto the tail in white with a black edge, on every faction's colour
	/// alike, so they read without a plate behind them. Clickable counts turn brass under the mouse.
	/// </summary>
	private void ApplyInk()
	{
		Color hover = new(0.961f, 0.851f, 0.541f);
		foreach (Button button in new[] { HandButton, DeckButton })
		{
			button.AddThemeColorOverride("font_color", Ink);
			button.AddThemeColorOverride("font_pressed_color", Ink);
			button.AddThemeColorOverride("font_hover_color", button == HandButton ? Ink : hover);
			button.AddThemeColorOverride("icon_normal_color", Ink);
			button.AddThemeColorOverride("icon_hover_color", button == HandButton ? Ink : hover);
			button.AddThemeColorOverride("icon_pressed_color", hover);
		}
		ArmyIcon.SelfModulate = Ink;
		NavyIcon.SelfModulate = Ink;
		foreach (TextureRect icon in _untinted) icon.SelfModulate = Ink;
	}

	// ── Player name ──────────────────────────────────────────────────────────

	private static readonly FontVariation NameFont = GD.Load<FontVariation>("res://scenes/menu/theme/MenuFontBodyBold.tres");
	/// <summary>The strip along the flag's top the name takes; the counts drop below it.</summary>
	private const float NameBand = 17f;
	private const int NameFontSize = 12;
	private const string ToggleHint = "HUD_FACTION_TOOLTIP_TOGGLE";

	/// <summary>
	/// Prints who plays this faction along the top of the flag, in the same white-on-black ink as the
	/// counts, which move down to make room. Nothing in solo play. A name wider than the flag is cut with
	/// an ellipsis; the tooltip has it whole.
	/// </summary>
	private void AddPlayerName(string name)
	{
		if (string.IsNullOrEmpty(name)) return;

		HeadArea.Position = new Vector2(0, NameBand - 2f);
		HeadArea.Size = new Vector2(Head, Height - NameBand + 2f);
		const float padX = 4f;
		AddChild(new Label
		{
			Name = "PlayerName",
			Text = name,
			Position = new Vector2(padX, 1f),
			Size = new Vector2(Head - 2 * padX, NameBand),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
			ClipText = true,
			MouseFilter = MouseFilterEnum.Ignore,
			LabelSettings = new LabelSettings { Font = NameFont, FontSize = NameFontSize, FontColor = Ink, OutlineSize = 4, OutlineColor = Colors.Black },
		});
		FactionInfoButton.TooltipText = $"{GameTerms.FactionName(FactionState.FactionData.Faction)} — {name}\n{Tr(ToggleHint)}";
	}

	// ── Event handlers ───────────────────────────────────────────────────────

	private void OnFactionScoredPoints(Faction faction, int newScore)
	{
		if (IsShownHere(faction)) RefreshScore();
	}

	private void OnUnitDeployed(int unitId, int countryId)
	{
		if (IsShownHere(UnitState.ForId(unitId).Faction)) SetUnitCounts();
	}

	private void OnUnitRemoved(int unitId, int countryId)
	{
		if (IsShownHere(UnitState.ForId(unitId).Faction)) SetUnitCounts();
	}

	/// <summary>CardsDrawn and CardsDiscarded share the (faction, numberOfCards) shape; GameStateRecalculated is the catch-all.</summary>
	private void OnCardsChanged(int faction, int numberOfCards)
	{
		if ((Faction)faction == Faction) SetCardCounts();
	}

	/// <summary>The one turn-boundary signal that reaches a client after a save restore.</summary>
	private void OnNextStepStarted(int turnStep) => SetModulation();

	/// <summary>A click anywhere on the pennant toggles whether its tail stays slid out.</summary>
	private void OnFactionInfoButtonPressed()
	{
		if (!_flagOnly) _pinned = !_pinned;
	}

	/// <summary>Slides the tail open or closed, as the Open Faction Banners setting does to every pennant.</summary>
	public void SetOpen(bool open) => _pinned = open && !_flagOnly;

	private bool _flagOnly;

	/// <summary>The victory screen's map view: just the flag and its card fans, the tail tucked for good and the deck count gone.</summary>
	public void ShowFlagOnly()
	{
		_flagOnly = true;
		_pinned = false;
		HeadArea.Visible = false;
		FactionInfoButton.TooltipText = GameTerms.FactionName(Faction);
	}

	// ── Pile popups ──────────────────────────────────────────────────────────

	/// <summary>Everything that opens a pile popup on hover: the deck pill and the two card fans.</summary>
	private IEnumerable<Control> Piles => new Control[] { DeckButton, _statusFan?.Zone, _responseFan?.Zone }.Where(pile => pile != null);

	private void WirePileHover(Control pile)
	{
		pile.MouseEntered += () => { if (!PhoneLayout.IsActive) ShowPile(pile); };
		pile.MouseExited += () => { if (!PhoneLayout.IsActive && HasPilePopup) PileDetailPopup.Current.HideFor(pile); };
	}

	// ── Phone: hold the flag ─────────────────────────────────────────────────

	/// <summary>On the phone a press on any part of the flag, its fans included, goes to <see cref="FactionsContainer"/>, which tells a tap from a hold.</summary>
	private void WirePhonePress(Control part)
	{
		part.GuiInput += e =>
		{
			if (!PhoneLayout.IsActive) return;
			// A touch also arrives as a mouse button. Both are kept from the button; one of them counts.
			if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } press)
				FactionsContainer.Current?.PressFlag(this, part == DeckButton, part.GetGlobalTransform() * press.Position);
			else if (e is not InputEventScreenTouch { Pressed: true }) return;
			part.AcceptEvent();
		};
	}

	/// <summary>How far beside the pennant a sliding finger still reads it.</summary>
	private const float SlideReach = 28f;

	/// <summary>Whether a finger here is on this flag: the pennant and the gap above it, which its fans stand in.</summary>
	public bool IsUnderFinger(Vector2 at)
	{
		const float above = FactionsContainer.PhoneRowGap;
		return new Rect2(-SlideReach, -above, Head + _tail + 2 * SlideReach, Height + above).HasPoint(GetGlobalTransform().AffineInverse() * at);
	}

	/// <summary>A tap does what a click does: the deck count shows the discard pile, the rest of the pennant slides the tail.</summary>
	public void Tap(bool onDeckCount)
	{
		if (onDeckCount) ShowPile(DeckButton);
		else OnFactionInfoButtonPressed();
	}

	/// <summary>Shows the status and response cards in play together, for as long as the flag is held.</summary>
	public void ShowCardsInPlay()
	{
		if (!HasPilePopup || FactionState?.DeckState is not { } deckState) return;
		Faction faction = FactionState.FactionData.Faction;
		PileDetailPopup.Current.ShowFor(FactionInfoButton, HeadArea, GameTerms.FactionResponseCardsLabel(faction), deckState.ResponseCardIds,
			IgnoredFooter(deckState.StatusCardIds), upperTitleText: GameTerms.FactionStatusCardsLabel(faction), upper: deckState.StatusCardIds);
	}

	public void HideCardsInPlay()
	{
		if (HasPilePopup) PileDetailPopup.Current.HideFor(FactionInfoButton);
	}

	private static bool HasPilePopup => IsInstanceValid(PileDetailPopup.Current);

	/// <summary>Hovering the deck pill or a fan shows its pile in <see cref="PileDetailPopup"/>: the discard pile for the deck pill.</summary>
	private void ShowPile(Control pile)
	{
		if (!HasPilePopup || FactionState?.DeckState is not { } deckState) return;
		Faction faction = FactionState.FactionData.Faction;
		if (pile == DeckButton && GameContext.IsDebugMode)
			// In debug mode the deck pill also shows the hand, face up in its own section: what an AI holds.
			PileDetailPopup.Current.ShowFor(pile, HeadArea, GameTerms.FactionDiscardPileLabel(faction), deckState.DiscardedCardIds,
				upperTitleText: $"{FactionState.FactionData.FactionAdjactiveLabel} Hand (debug)", upper: deckState.HandCardIds.ToList(), upperRevealed: true);
		else if (pile == DeckButton)
			PileDetailPopup.Current.ShowFor(pile, HeadArea, GameTerms.FactionDiscardPileLabel(faction), deckState.DiscardedCardIds);
		else if (pile == _statusFan?.Zone)
			PileDetailPopup.Current.ShowFor(pile, HeadArea, GameTerms.FactionStatusCardsLabel(faction), deckState.StatusCardIds, IgnoredFooter(deckState.StatusCardIds));
		else
			PileDetailPopup.Current.ShowFor(pile, HeadArea, GameTerms.FactionResponseCardsLabel(faction), deckState.ResponseCardIds);
	}

	/// <summary>One line per status card that a card in play ignores, e.g. "Blitzkrieg: ignored by Hobart's Funnies".</summary>
	private static string IgnoredFooter(IEnumerable<int> cardIds)
	{
		IEnumerable<string> lines = cardIds
			.Select(CardState.ForId)
			.Where(card => card != null && BoardState.Live.IgnoredBy(card.CardLogic) != null)
			.Select(card => $"[color=#aaaaaa]{card.CardLogic.CardData.Label}: ignored by {BoardState.Live.IgnoredBy(card.CardLogic).CardData.Label}[/color]");
		return string.Join("\n", lines);
	}

	// ── Painting ─────────────────────────────────────────────────────────────

	private bool IsActive => GameFlow.Instance != null && GameFlow.Instance.IsStarted && GameFlow.Instance.CurrentFaction == Faction;

	/// <summary>
	/// Local factions at full strength, others a little dimmed, more so off their turn. The active
	/// faction's pennant flies hard; the rest barely stir.
	/// </summary>
	private void SetModulation()
	{
		// Gentle: the active pennant already stands out by flying, and dimming cloth much further
		// turns the whole column to mud.
		bool isLocal = PlayerFactionRegistry.GetLocalPlayerFactions().Contains(Faction);
		float level = isLocal ? 1f : 0.8f;
		// Guarded because GameChangeEventAfter can reach this before GameFlow exists on a peer.
		if (GameFlow.Instance != null && GameFlow.Instance.CurrentFaction != Faction) level -= 0.15f;
		Modulate = new Color(level, level, level, 1f);

		bool active = IsActive;
		_cloth.SetShaderParameter("sway", active ? 4f : 1.2f);
		_cloth.SetShaderParameter("speed", active ? 2.6f : 1.2f);
	}

	/// <summary>
	/// The score on the tail. A change punches the number and floats the gain off the pennant's end,
	/// so a gain still shows while the tail is tucked away.
	/// </summary>
	private void RefreshScore()
	{
		int score = CombinedScore;
		if (score == _shownScore) return;
		int gained = _shownScore == int.MinValue ? 0 : score - _shownScore;
		_shownScore = score;
		ScoreLabel.Text = score.ToString();
		if (gained == 0 || !IsInsideTree()) return;

		// Scale, not font size: the label sits in a row, and growing its font would shove the hand count.
		ScoreLabel.PivotOffset = ScoreLabel.Size / 2;
		Tween punch = CreateTween();
		punch.TweenProperty(ScoreLabel, "scale", new Vector2(1.5f, 1.5f), GameSettings.DurationShortSeconds);
		punch.TweenProperty(ScoreLabel, "scale", Vector2.One, GameSettings.DurationShortSeconds);

		FloatGain(gained, Head + _tail);
	}

	/// <summary>A gold "+N" that drifts off the fly end and fades.</summary>
	private void FloatGain(int gained, float flyX)
	{
		Label floater = new()
		{
			Text = gained > 0 ? $"+{gained}" : gained.ToString(),
			LabelSettings = new LabelSettings { FontSize = 24, FontColor = new Color(0.961f, 0.851f, 0.541f), OutlineSize = 6, OutlineColor = Colors.Black },
			VerticalAlignment = VerticalAlignment.Center,
			Size = new Vector2(60, Height),
			Position = new Vector2(flyX + 4, 0),
			MouseFilter = MouseFilterEnum.Ignore,
		};
		AddChild(floater);
		Tween t = floater.CreateTween().SetParallel();
		t.TweenProperty(floater, "position:x", flyX + 44, 1.6f).SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Cubic);
		t.TweenProperty(floater, "modulate:a", 0f, 1.6f).SetEase(Tween.EaseType.In);
		t.Chain().TweenCallback(Callable.From(floater.QueueFree));
	}

	/// <summary>Repaints the pool counters: how many pieces of each type the faction has left to play.</summary>
	private void SetUnitCounts()
	{
		SetUnitCount(ArmyCountLabel, UnitPool.AvailableUnitCount(Faction, UnitType.ARMY), Ink);
		SetUnitCount(NavyCountLabel, UnitPool.AvailableUnitCount(Faction, UnitType.NAVY), Ink);
		foreach (((Faction faction, UnitType type), (Label label, Color ink)) in _builtCountLabels)
			SetUnitCount(label, UnitPool.AvailableUnitCount(faction, type), ink);
	}

	/// <summary>
	/// Repaints the hand, draw-deck, status and response counters. Reads state directly rather than
	/// tracking deltas: several paths change the piles without emitting CardsDrawn/CardsDiscarded.
	/// </summary>
	private void SetCardCounts()
	{
		// FactionState.ForEnum returns null before the game state exists — same guard as UnitPool.AvailableUnitCount.
		DeckState deckState = FactionState?.DeckState;
		HandButton.Text = (deckState?.HandCardIds.Count ?? 0).ToString();
		DeckButton.Text = (deckState?.DeckCardIds.Count ?? 0).ToString();
		_statusFan ??= NewFan("StatusFan", MiniCardTextures.Status, Head / 4);
		_responseFan ??= NewFan("ResponseFan", MiniCardTextures.Back(Faction), Head * 3 / 4);
		SetFan(_statusFan, deckState?.StatusCardIds.Count ?? 0);
		SetFan(_responseFan, deckState?.ResponseCardIds.Count ?? 0);
	}

	// ── Mini fans of cards in play ───────────────────────────────────────────

	/// <summary>Larger on the phone, where the flags are read from further off.</summary>
	private static Vector2 FanCardSize => PhoneLayout.IsActive ? new(23f, 32f) : new(15f, 21f);
	/// <summary>How far each card's bottom edge sits below the flag's top edge, tucked behind the cloth.</summary>
	private const float FanTuck = 6f;
	/// <summary>How far below a card's bottom edge the cards turn around, which spreads them like a hand.</summary>
	private const float FanPivotDrop = 10f;
	/// <summary>The roomy spacing for a small hand; a big one squeezes tighter so the fan never outgrows its half of the flag.</summary>
	private const float FanStep = 12f;
	private const float FanTiltStep = 6f;
	/// <summary>The outermost card never tilts further than this, however many cards are in the fan.</summary>
	private const float FanMaxTilt = 15f;
	/// <summary>Clearance kept between a fan and the edges of its half of the flag.</summary>
	private const float FanEdgeMargin = 2f;

	/// <summary>
	/// One fan of played cards sticking out of the top of the flag (see <see cref="MiniCardTextures"/>):
	/// status cards face up over the left half, response cards face down (their card back) over the
	/// right. <see cref="Zone"/> is the hover target, an unrotated box around the part of the fan that
	/// shows above the flag. On the phone it is part of the flag to hold.
	/// </summary>
	private sealed class CardFan
	{
		public Control Zone;
		/// <summary>Holds the drawn cards, behind the flag; the zone itself is in front of it.</summary>
		public Control Holder;
		public Texture2D Texture;
		/// <summary>The middle of this fan's half of the flag.</summary>
		public float CenterX;
		public readonly List<TextureRect> Cards = new();
		public int Shown = -1;
	}

	private CardFan _statusFan;
	private CardFan _responseFan;

	private CardFan NewFan(string name, Texture2D texture, float centerX)
	{
		CardFan fan = new()
		{
			Zone = new Control { Name = name, MouseFilter = MouseFilterEnum.Stop, Visible = false },
			Holder = new Control { Name = name + "Cards", MouseFilter = MouseFilterEnum.Ignore, Visible = false },
			Texture = texture,
			CenterX = centerX,
		};
		AddChild(fan.Zone);
		AddChild(fan.Holder);
		// Behind the cloth, so the flag covers the cards' bottom edge and the player name stays clear.
		MoveChild(fan.Holder, 0);
		WirePileHover(fan.Zone);
		WirePhonePress(fan.Zone);
		return fan;
	}

	/// <summary>Lays both fans out again for the size this layout draws them at.</summary>
	private void RefreshFans()
	{
		foreach (CardFan fan in new[] { _statusFan, _responseFan })
		{
			if (fan == null) continue;
			int count = fan.Shown;
			fan.Shown = -1;
			SetFan(fan, count);
		}
	}

	/// <summary>
	/// Fans <paramref name="count"/> cards out of the top of the flag. No cards, no fan. A fan spreads up
	/// to half the flag's width; past that, more cards just overlap more.
	/// </summary>
	private void SetFan(CardFan fan, int count)
	{
		if (fan.Shown == count) return;
		fan.Shown = count;

		while (fan.Cards.Count < count)
		{
			TextureRect card = new()
			{
				Texture = fan.Texture,
				ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
				StretchMode = TextureRect.StretchModeEnum.Scale,
				MouseFilter = MouseFilterEnum.Ignore,
			};
			fan.Holder.AddChild(card);
			fan.Cards.Add(card);
		}
		for (int i = 0; i < fan.Cards.Count; i++) fan.Cards[i].Visible = i < count;
		fan.Zone.Visible = fan.Holder.Visible = count > 0;
		if (count == 0)
		{
			if (HasPilePopup) PileDetailPopup.Current.HideFor(fan.Zone);
			return;
		}

		// Spacing from the middle card out: half a fan to either side.
		float half = (count - 1) / 2f;
		float tilt = half > 0 ? Mathf.Min(FanTiltStep, FanMaxTilt / half) : 0f;
		float outerTilt = Mathf.DegToRad(tilt * half);
		// How far the outer card's top corner swings past its own centre once tilted.
		float swing = (FanCardSize.Y + FanPivotDrop) * Mathf.Sin(outerTilt) + FanCardSize.X / 2 * Mathf.Cos(outerTilt);
		float room = Head / 4 - FanEdgeMargin - swing;
		float step = half > 0 ? Mathf.Clamp(room / half, 0f, FanStep) : 0f;

		// The hover box: the fan's width, from the top of the cards down to the flag's top edge. Below
		// that the pennant's own button takes the mouse.
		float extent = half * step + swing;
		float top = FanTuck - FanCardSize.Y - 1f;
		fan.Zone.Position = new Vector2(fan.CenterX - extent, top);
		fan.Zone.Size = new Vector2(2 * extent, -top);

		Vector2 pivot = new Vector2(fan.CenterX, FanTuck + FanPivotDrop);
		for (int i = 0; i < count; i++)
		{
			TextureRect card = fan.Cards[i];
			float offset = i - half;
			card.Size = FanCardSize;
			card.PivotOffset = new Vector2(FanCardSize.X / 2, FanCardSize.Y + FanPivotDrop);
			card.Position = pivot + new Vector2(offset * step, 0) - card.PivotOffset;
			card.RotationDegrees = offset * tilt;
		}
	}

	/// <summary>Red when the pool is empty, amber at one, else the counter's own ink.</summary>
	private static void SetUnitCount(Label label, int count, Color ink)
	{
		label.Text = count.ToString();
		// FontColor on the LabelSettings: a Label with label_settings ignores theme colour overrides.
		label.LabelSettings.FontColor = count switch
		{
			0 => new Color(1f, 0.3f, 0.25f),
			1 => new Color(1f, 0.65f, 0.15f),
			_ => ink,
		};
	}

	// ── Extra counters: Air Forces and minor factions ────────────────────────

	/// <summary>Counters built in code rather than in the scene, with the ink each one rests at.</summary>
	private readonly Dictionary<(Faction, UnitType), (Label, Color)> _builtCountLabels = new();

	private static bool HasAirForces(Faction faction) => StaticGameData.FactionDataMap[faction].NumberOfAirUnits > 0;

	private List<Faction> _minors = new();

	/// <summary>This row's faction, or a minor faction it acts for.</summary>
	private bool IsShownHere(Faction faction) => faction == Faction || _minors.Contains(faction);

	/// <summary>The row's headline score: this faction's points plus those of the minor factions it acts for.</summary>
	private int CombinedScore => VPHistory.CombinedScore(Faction);

	/// <summary>
	/// A counter for <paramref name="faction"/>'s pool of <paramref name="type"/>, copied from the army one
	/// and printed after it. <paramref name="tint"/> colours a minor faction's icon and number so it reads
	/// as theirs; null takes the pennant's own ink.
	/// </summary>
	private void AddCounter(Faction faction, UnitType type, Color? tint)
	{
		HBoxContainer cell = (HBoxContainer)ArmyCell.Duplicate();
		cell.UniqueNameInOwner = false;
		FactionData data = StaticGameData.FactionDataMap[faction];
		// One key per unit type, so the noun's form and the word order stay the translator's call.
		string key = type switch { UnitType.NAVY => "HUD_RESERVE_NAVIES", UnitType.AIR_FORCE => "HUD_RESERVE_AIR_FORCES", _ => "HUD_RESERVE_ARMIES" };
		cell.TooltipText = string.Format(Tr(key), GameTerms.FactionName(faction));
		Pieces.AddChild(cell);

		TextureRect icon = cell.GetNode<TextureRect>("ArmyIcon");
		icon.UniqueNameInOwner = false;
		icon.Texture = type switch
		{
			UnitType.NAVY => NavyIcon.Texture,
			UnitType.AIR_FORCE => AssetRepository.AirForceSprite,
			_ => ArmyIcon.Texture,
		};

		Label label = cell.GetNode<Label>("ArmyCountLabel");
		label.UniqueNameInOwner = false;
		label.LabelSettings = (LabelSettings)ArmyCountLabel.LabelSettings.Duplicate();
		_builtCountLabels[(faction, type)] = (label, tint ?? Ink);
		if (tint.HasValue) icon.SelfModulate = tint.Value;
		else _untinted.Add(icon);
	}

	/// <summary>Built counter icons that take the pennant's ink rather than a minor faction's tint.</summary>
	private readonly List<TextureRect> _untinted = new();

	public void ShowCardDelta(int delta)
	{
		CardsAnimationControl.ShowCardsAnimation(delta);
	}
}
