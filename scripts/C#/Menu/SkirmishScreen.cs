using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using static FactionMenuVisuals;

/// <summary>
/// Skirmish setup: pick a scenario, a seed, and which factions YOU play. Every faction left unpicked
/// is played by a bot.
///
/// Offline by construction — one peer holding the human's factions plus one AI seat per bot faction,
/// no lobby, no socket. That is why this is not the multiplayer lobby with its networking turned off:
/// that screen keys its rows by peer id, creates them only from connection events, and gates its Start
/// button on a flag set inside CreateServer. Here there is exactly one human, so there is nothing to
/// synchronise and no coverage to validate — an unpicked faction is a bot rather than a hole.
///
/// The seats are the whole feature; see <see cref="BuildAssignments"/> for how they reach the game, and
/// PlayerFactionRegistry.AiSeatIdBase for why a bot seat is invisible to this player's HUD.
/// </summary>
public partial class SkirmishScreen : Control
{
	/// <summary>
	/// Menu.tscn, not MainMenu.tscn: the latter is the bare Control without the Camera2D and
	/// CanvasLayer wrapper, so it comes up unrendered.
	/// </summary>
	private const string MenuScenePath = "res://scenes/menu/Menu.tscn";

	/// <summary>
	/// Height of a seat's flag. Smaller than the lobby's FlagHeight because a seat here is a whole ROW
	/// rather than one of six flags within one, so six of them have to fit down this screen.
	/// </summary>
	private const int SeatFlagHeight = 54;

	/// <summary>The same on every seat, so they line up and the columns keep their place when a dropdown appears.</summary>
	private const int NameWidth = 160, PersonaPickerWidth = 236, ToggleSideWidth = 84;

	private OptionButton _scenarioPicker;
	private RichTextLabel _descriptionLabel;
	private MenuPanelButton _startGameButton;
	private MenuPanelButton _backButton;
	private LineEdit _seedInput;
	private Button _randomizeSeedButton;
	private GridContainer _seatGrid;
	private Label _seatsLabel;
	private Label _seatsHint;
	private Label _seatsSummary;
	private CheckBox _openingDiscardCheckBox;
	private CheckBox _factionIntroCheckBox;
	private ExpansionToggles _expansionToggles;
	private OptionButton _aiDifficultyPicker;
	private RulesetPicker _rulesetPicker;

	/// <summary>
	/// The factions the human will play. Everything not in here is a bot, so this one set is the whole
	/// model — no dictionaries keyed by peer, because there is only ever one human on this screen.
	///
	/// Starts holding the Allies only, so the Axis are bots by default.
	/// </summary>
	private readonly HashSet<Faction> _humanFactions =
		new(StaticGameData.PlayableFactions.Where(faction => !AxisSet.Contains(faction)));

	/// <summary>Which of its personas (<see cref="BotPersonas.PersonasOf"/>) each AI faction plays; <see cref="RandomPersona"/> leaves it to the game seed.</summary>
	private readonly Dictionary<Faction, int> _persona = StaticGameData.PlayableFactions.ToDictionary(faction => faction, _ => RandomPersona);

	private const int RandomPersona = -1;

	private readonly Dictionary<Faction, Seat> _seats = new();

	/// <summary>
	/// Set once a scene change is on its way, and never cleared — this node is leaving.
	///
	/// Needed because MenuPanelButton emits Pressed even while Disabled (its _GuiInput blocks the mouse
	/// but keyboard activation still fires) and SceneFlow.ChangeScene is DEFERRED, so two fast Enter
	/// presses would commit the seed twice, rewrite the pending assignments and queue two scene
	/// changes. Shared with Back so Start-then-Back cannot queue two in opposite directions.
	/// </summary>
	private bool _starting;

	/// <summary>The widgets of one seat row, so <see cref="RenderSeat"/> can restyle it in place.</summary>
	private sealed class Seat
	{
		public TextureRect Flag;
		public Label Name;
		public OptionButton Persona;
		public StyleBoxFlat Style;
	}

	// Scene wiring: a GetNode failure here means a broken .tscn, which is a real bug worth
	// surfacing rather than a silent console line.
	public override void _Ready() => Guard.Try(ReadyInternal, "SkirmishScreen._Ready");

	private void ReadyInternal()
	{
		_scenarioPicker   = GetNode<OptionButton>("%ScenarioOptionButton");
		_descriptionLabel = GetNodeOrNull<RichTextLabel>("%ScenarioDescriptionLabel");
		if (_descriptionLabel == null)
		{
			GD.PrintErr("SkirmishScreen: scenario description label node not found.");
		}

		_startGameButton  = GetNode<MenuPanelButton>("%StartGameButton");
		_backButton       = GetNode<MenuPanelButton>("%BackButton");
		_seatGrid         = GetNode<GridContainer>("%SeatGrid");
		_seatsLabel       = GetNode<Label>("%SeatsLabel");
		_seatsHint        = GetNode<Label>("%SeatsHint");
		_seatsSummary     = GetNode<Label>("%SeatsSummary");
		_openingDiscardCheckBox = GetNode<CheckBox>("%OpeningDiscardCheckBox");
		_factionIntroCheckBox   = GetNode<CheckBox>("%FactionIntroCheckBox");
		_factionIntroCheckBox.Visible = GameContext.IsDebugMode; // a release build always plays it, unless in debug mode
		_expansionToggles = new ExpansionToggles(_openingDiscardCheckBox);

		// Item ids are the enum values, so the pick reads straight back as an AiDifficulty.
		_aiDifficultyPicker = GetNode<OptionButton>("%AiDifficultyOptionButton");
		_aiDifficultyPicker.AddItem("SKIRMISH_AI_NORMAL", (int)AiDifficulty.Normal);
		_aiDifficultyPicker.AddItem("SKIRMISH_AI_HARD", (int)AiDifficulty.Hard);
		_aiDifficultyPicker.Select(_aiDifficultyPicker.GetItemIndex((int)GameManager.PendingAiDifficulty));

		_seedInput           = GetNode<LineEdit>("%SeedInput");
		_randomizeSeedButton = GetNode<Button>("%RandomizeSeedButton");
		MenuSeedField.Bind(_seedInput, _randomizeSeedButton);

		// Independent of the scenario, and starts on the last game's choice.
		_rulesetPicker = new RulesetPicker(_seedInput.GetParent<Control>());
		_rulesetPicker.Select(GameManager.PendingRuleset);

		_startGameButton.ButtonText = "SKIRMISH_BTN_START";
		_backButton.ButtonText = "SKIRMISH_BTN_BACK";

		var gameManager = GetNode<GameManager>("/root/GameManager");

		// Tutorials are left out: they have their own menu, which needs no setup screen.
		MenuScenarioPicker.Populate(_scenarioPicker, gameManager.AvailableScenarios);

		if (gameManager.SelectedScenario != null)
		{
			// A selection this picker cannot show is a real case now that it filters debug scenarios in
			// a release build: the lobby can leave the static on one named by a scenario= launch argument.
			// Falling back in the WIDGET alone would leave the two disagreeing and Start would play the
			// scenario nobody was shown, so the static is moved too.
			bool shown = MenuScenarioPicker.SelectByPath(
				_scenarioPicker, gameManager.AvailableScenarios, gameManager.SelectedScenario.Path);

			if (!shown && _scenarioPicker.ItemCount > 0)
			{
				_scenarioPicker.Selected = 0;
				gameManager.SetSelectedScenarioByIndex(MenuScenarioPicker.ScenarioIndexAt(_scenarioPicker, 0));
			}

			UpdateDescription(gameManager.SelectedScenario.DisplayDescription);
			_openingDiscardCheckBox.ButtonPressed = gameManager.SelectedScenario.OpeningDiscard;
			_expansionToggles.Set(gameManager.SelectedScenario.Expansions);
		}
		else
		{
			UpdateDescription(MenuScenarioPicker.NoScenariosMessage);
		}

		BuildSeats();

		_scenarioPicker.ItemSelected += OnScenarioSelected;
		_startGameButton.Pressed += OnStartGamePressed;
		_backButton.Pressed += OnBackPressed;
	}

	// ── The seat grid ─────────────────────────────────────────────────────────

	/// <summary>
	/// Build the six seat rows, in code for the same reason MultiplayerLobby.AddPlayerRow builds its
	/// own: a repeated faction row is data, and hand-authoring two dozen nodes into a .tscn means
	/// inventing two dozen non-colliding unique_ids by hand.
	///
	/// One column, the Axis then the Allies each under its header, so every seat is the same width
	/// however long an AI seat's persona name is.
	/// </summary>
	private void BuildSeats()
	{
		_seatGrid.Columns = 1;
		_seatGrid.AddChild(new Label { Text = "SKIRMISH_COL_AXIS", ThemeTypeVariation = "MenuSection" });
		foreach (Faction faction in AllPlayableFactions.Where(AxisSet.Contains)) AddSeat(faction);
		_seatGrid.AddChild(new Label { Text = "SKIRMISH_COL_ALLIES", ThemeTypeVariation = "MenuSection" });
		foreach (Faction faction in AllPlayableFactions.Where(faction => !AxisSet.Contains(faction))) AddSeat(faction);

		RenderAllSeats();
	}

	/// <inheritdoc cref="BuildSeats"/>
	private void AddSeat(Faction faction)
	{
		PanelContainer panel = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		StyleBoxFlat style = new()
		{
			BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
			CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3,
			CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
			ContentMarginLeft = 10, ContentMarginRight = 16,
			ContentMarginTop = 12, ContentMarginBottom = 12,
		};
		panel.AddThemeStyleboxOverride("panel", style);

		HBoxContainer row = new();
		row.AddThemeConstantOverride("separation", 14);

		// A fixed width: with IgnoreSize and no width the flag collapsed to nothing.
		TextureRect flag = new()
		{
			Texture = GD.Load<Texture2D>(FlagPaths[faction]),
			CustomMinimumSize = new Vector2(SeatFlagHeight * 1.5f, SeatFlagHeight),
			StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
		};

		Label name = new()
		{
			Text = FactionNames[faction],
			CustomMinimumSize = new Vector2(NameWidth, 0),
			SizeFlagsHorizontal = SizeFlags.ExpandFill,
			VerticalAlignment = VerticalAlignment.Center,
		};

		OptionButton persona = PersonaPicker(faction);

		row.AddChild(flag);
		row.AddChild(name);
		row.AddChild(ControllerToggle(faction));

		// The slot keeps its width while the dropdown is hidden, so the switch does not move.
		MarginContainer personaSlot = new() { CustomMinimumSize = new Vector2(PersonaPickerWidth, 0) };
		personaSlot.AddChild(persona);
		row.AddChild(personaSlot);
		panel.AddChild(row);

		_seatGrid.AddChild(panel);
		_seats[faction] = new Seat { Flag = flag, Name = name, Persona = persona, Style = style };
	}

	/// <summary>The Player | AI switch of a seat: two joined buttons, exactly one of them pressed.</summary>
	private HBoxContainer ControllerToggle(Faction faction)
	{
		HBoxContainer toggle = new() { SizeFlagsVertical = SizeFlags.ShrinkCenter };
		toggle.AddThemeConstantOverride("separation", 0);
		ButtonGroup group = new();

		foreach (bool human in new[] { true, false })
		{
			Button side = new()
			{
				Text = human ? "SKIRMISH_SEAT_PLAYER" : FactionDisplay.AiName,
				TooltipText = string.Format(Tr(human ? "SKIRMISH_SEAT_TOOLTIP" : "SKIRMISH_SEAT_AI_TOOLTIP"), FactionNames[faction]),
				ToggleMode = true,
				ButtonGroup = group,
				ButtonPressed = human == EffectiveHuman(faction),
				CustomMinimumSize = new Vector2(ToggleSideWidth, 0),
			};
			side.Pressed += () => SetHuman(faction, human);
			toggle.AddChild(side);
		}
		return toggle;
	}

	/// <summary>The persona dropdown of an AI seat. Item ids are 0 for random, else the persona's index + 1 (an id of -1 means "auto").</summary>
	private OptionButton PersonaPicker(Faction faction)
	{
		OptionButton picker = new()
		{
			SizeFlagsVertical = SizeFlags.ShrinkCenter,
			// A long custom name is trimmed instead of widening its own row's dropdown.
			FitToLongestItem = false,
			ClipText = true,
			TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
		};

		picker.AddItem("SKIRMISH_PERSONA_RANDOM", 0);
		picker.SetItemTooltip(0, string.Format(Tr("SKIRMISH_PERSONA_RANDOM_TOOLTIP"), FactionNames[faction]));
		foreach (PersonaData persona in BotPersonas.PersonasOf(faction))
		{
			picker.AddItem(string.IsNullOrWhiteSpace(persona.Name) ? persona.Id : persona.Name, picker.ItemCount);
			picker.SetItemTooltip(picker.ItemCount - 1, persona.Description ?? "");
		}
		picker.Select(picker.GetItemIndex(_persona[faction] + 1));

		picker.ItemSelected += index =>
		{
			_persona[faction] = picker.GetItemId((int)index) - 1;
			RenderSeat(faction);
		};
		return picker;
	}

	/// <summary>Whether the player, rather than the AI, plays this faction.</summary>
	private bool EffectiveHuman(Faction faction) => _humanFactions.Contains(faction);

	/// <summary>Hand a faction to the player or to the AI. Its persona pick is kept, so switching back and forth loses nothing.</summary>
	private void SetHuman(Faction faction, bool human)
	{
		if (human) _humanFactions.Add(faction);
		else _humanFactions.Remove(faction);
		RenderSeat(faction);
		RenderSummary();
	}

	/// <summary>The persona picked for <paramref name="faction"/>'s AI, or null when it is left random or the faction has none.</summary>
	private PersonaData PersonaFor(Faction faction) =>
		BotPersonas.PersonasOf(faction) is { Count: > 0 } personas && _persona[faction] >= 0
			? personas[Math.Min(_persona[faction], personas.Count - 1)] : null;

	private void RenderAllSeats()
	{
		foreach (Faction faction in _seats.Keys) RenderSeat(faction);

		if (_seatsLabel != null)
			_seatsLabel.Text = "SKIRMISH_HDR_YOUR_FACTIONS";
		if (_seatsHint != null)
			_seatsHint.Text = "SKIRMISH_SEATS_HINT";
		RenderSummary();
	}

	private void RenderSummary()
	{
		int human = _seats.Keys.Count(EffectiveHuman);
		int ai = _seats.Count - human;
		_seatsSummary.Text = human == 0
			? Tr("SKIRMISH_SUMMARY_WATCHING")
			: string.Format(Tr(human == 1 ? "SKIRMISH_SUMMARY_ONE" : "SKIRMISH_SUMMARY_OTHER"),
				human, ai == 0 ? Tr("SKIRMISH_SUMMARY_AI_NONE") : ai.ToString());
	}

	/// <summary>
	/// Restyle one seat from the model. Whole-seat rather than incremental: there are six of them and a
	/// click changes one, so there is nothing to gain from being clever and a state that can drift from
	/// the model to lose.
	///
	/// Yours is a brass-framed row in full colour; a bot's is dimmed and shows its persona dropdown.
	///
	/// "AI" matches FactionDisplay.AiName, what the game calls a bot faction everywhere. This
	/// screen matching it is deliberate; it must not say "Bot" or "Computer".
	/// </summary>
	private void RenderSeat(Faction faction)
	{
		if (!_seats.TryGetValue(faction, out Seat seat)) return;

		bool mine = EffectiveHuman(faction);

		// The closed dropdown's tooltip says what the picked persona does.
		seat.Persona.Visible = !mine && BotPersonas.PersonasOf(faction).Count > 0;
		seat.Persona.TooltipText = seat.Persona.GetItemTooltip(seat.Persona.Selected);
		seat.Name.AddThemeColorOverride("font_color", mine ? MenuText : MenuMuted);
		seat.Flag.Modulate = mine ? Colors.White : new Color(0.7f, 0.7f, 0.7f, 0.85f);
		seat.Style.BgColor = mine ? new Color(MenuBrass, 0.13f) : new Color(1, 1, 1, 0.025f);
		seat.Style.BorderColor = mine ? new Color(MenuBrass, 0.75f) : new Color(1, 1, 1, 0.08f);
	}

	// ── Scenario, seed, start ─────────────────────────────────────────────────

	private void OnScenarioSelected(long selectedIndex)
	{
		var gameManager = GetNode<GameManager>("/root/GameManager");
		// The item's id, not its position — see MenuScenarioPicker. This picker drops tutorials, and
		// debug scenarios in a release build, so the two genuinely differ.
		int index = MenuScenarioPicker.ScenarioIndexAt(_scenarioPicker, (int)selectedIndex);
		if (index < 0 || index >= gameManager.AvailableScenarios.Count)
			return;

		gameManager.SetSelectedScenarioByIndex(index);
		UpdateDescription(gameManager.AvailableScenarios[index].DisplayDescription);

		// A plain assignment, deliberately NOT the lobby's SetOpeningDiscard unsubscribe/resubscribe
		// dance: that exists because the lobby's box has a Toggled handler that RPCs to clients, so
		// seeding it must not read as a host toggling it. Nothing is subscribed here — no clients, no
		// RPC — so there is nothing to suppress.
		_openingDiscardCheckBox.ButtonPressed = gameManager.AvailableScenarios[index].OpeningDiscard;
		_expansionToggles.Set(gameManager.AvailableScenarios[index].Expansions);

		RenderAllSeats();
	}

	private void OnStartGamePressed()
	{
		if (_starting) return;

		var gameManager = GetNode<GameManager>("/root/GameManager");
		if (gameManager.SelectedScenario == null)
		{
			UpdateDescription(Tr("SKIRMISH_NO_SCENARIO"));
			return;
		}

		_starting = true;
		StartGame(gameManager.SelectedScenario.Path);
	}

	private void OnBackPressed()
	{
		if (_starting) return;
		_starting = true;
		SceneFlow.ChangeScene(this, MenuScenePath);
	}

	private void UpdateDescription(string description)
	{
		MenuScenarioPicker.ShowDescription(_descriptionLabel, description);
	}

	private void StartGame(string scenarioPath)
	{
		GameManager.PendingScenarioPath = scenarioPath;
		MenuSeedField.Commit(_seedInput);
		// Always a definite bool, never null. SetSelectedScenarioByIndex clears this static on every
		// picker change, but it only runs when the player actually CHANGES the picker — so writing the
		// box's value unconditionally is also what stops an override left over from a lobby session
		// earlier in the same process from leaking into this game.
		GameManager.PendingOpeningDiscard = _openingDiscardCheckBox.ButtonPressed;
		GameManager.PendingFactionIntro = !GameContext.IsDebugMode || _factionIntroCheckBox.ButtonPressed;
		// A definite list for the same reason: never let a lobby's choice leak into a skirmish.
		GameManager.PendingExpansions = _expansionToggles.Checked;
		// A tutorial's script is written against the standard rules, so it never runs under another.
		GameManager.PendingRuleset = GetNode<GameManager>("/root/GameManager").SelectedScenario?.IsTutorial == true
			? null
			: _rulesetPicker.SelectedId;
		GameManager.PendingAiDifficulty = (AiDifficulty)_aiDifficultyPicker.GetSelectedId();
		BotPersonas.Chosen = _seats.Keys.Where(faction => !EffectiveHuman(faction) && PersonaFor(faction) != null)
			.ToDictionary(faction => faction, faction => PersonaFor(faction).Id);

		GetNode<GameManager>("/root/GameManager").SetPendingPlayerFactionAssignments(BuildAssignments());

		// Without a peer, get_unique_id() is 0 → IsServer() is false → PeerReadinessComponent takes its
		// client branch and the report dies on Godot's "no multiplayer peer is active" guard, hanging
		// this path at the barrier forever. OfflineMultiplayerPeer gives unique id 1 and no peers, so
		// the barrier expects exactly one and fires immediately. See CliBootstrap, which does the same.
		// Must precede the scene change: the barrier goes up as soon as Game.tscn loads.
		Multiplayer.MultiplayerPeer ??= new OfflineMultiplayerPeer();

		SceneFlow.ChangeScene(this, SceneFlow.GameScenePath);
	}

	/// <summary>
	/// The seating: the human on peer 1, and one AI seat per faction they did not pick.
	///
	/// One assignment per bot rather than one shared one, deliberately — each becomes its own
	/// PlayerScene with its own decision stream, so two bots are two players rather than one object
	/// answering twice. Those synthetic peer ids are also what keep a bot's hand off this player's
	/// screen; see PlayerFactionRegistry.AiSeatIdBase.
	///
	/// Both lists filter StaticGameData.PlayableFactions — TURN order — and not the grid's team-grouped
	/// display order. Two reasons: picking every faction then produces the identical list the old
	/// single-player path produced, and an AI seat's id is decided by turn order rather than by the
	/// order the player happened to click.
	///
	/// Peer 1's assignment is kept even when it holds NO factions. Omitting it would leave
	/// PlayerScene.Current null, which is survivable headless but means no HUD and no camera — and
	/// watching six bots play is a case worth being able to reach.
	///
	/// DisplayName stays null on every seat. With at least one bot the game is no longer "single
	/// player", so a human faction falls through FactionDisplay.PlayerNameFor to a null display name and
	/// renders as bare "Germany", while a bot renders "Germany (AI)". That asymmetry is exactly right,
	/// and it is free only as long as nothing here invents a name.
	/// </summary>
	private List<PlayerFactionAssignment> BuildAssignments()
	{
		List<Faction> humanFactions = StaticGameData.PlayableFactions
			.Where(EffectiveHuman)
			.ToList();
		List<Faction> aiFactions = StaticGameData.PlayableFactions
			.Where(faction => !EffectiveHuman(faction))
			.ToList();

		List<PlayerFactionAssignment> assignments = new()
		{
			// Named, so the human's factions read as theirs beside the bots' "AI" (pennant plates, history).
			new PlayerFactionAssignment(1, humanFactions,
				SteamworksApi.IsAvailable ? SteamworksApi.Instance.LocalPersonaName : "You"),
		};

		for (int i = 0; i < aiFactions.Count; i++)
		{
			assignments.Add(new PlayerFactionAssignment(
				PlayerFactionRegistry.AiSeatIdBase + i,
				new List<Faction> { aiFactions[i] },
				IsAi: true));
		}

		return assignments;
	}
}
