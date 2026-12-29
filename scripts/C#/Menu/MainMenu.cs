using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

public partial class MainMenu : Control
{
	private const string TutorialScenePath     = "res://scenes/menu/TutorialScreen.tscn";
	private const string SkirmishScenePath     = "res://scenes/menu/SkirmishScreen.tscn";
	private const string LoadGameScenePath = "res://scenes/menu/LoadGameScreen.tscn";
	private const string LobbyScenePath        = "res://scenes/menu/MultiplayerLobby.tscn";
	private const string JoinScenePath         = "res://scenes/menu/JoinGameScreen.tscn";
	private const string SteamLobbiesScenePath = "res://scenes/menu/SteamFriendLobbiesScreen.tscn";
	private const string PersonaEditorScenePath = "res://scenes/menu/PersonaEditorScreen.tscn";

	public enum LobbyIntent { None, HostGodot, HostSteam, JoinSteam }

	/// <summary>Set before navigating to the lobby so it can auto-connect.</summary>
	public static LobbyIntent PendingLobbyIntent { get; private set; } = LobbyIntent.None;

	/// <summary>The Steam lobby the lobby screen should host on, or has already joined. 0 when unused.</summary>
	public static long PendingSteamLobbyId { get; private set; }

	/// <summary>Player cap chosen in the host dialog; only meaningful for a Steam host.</summary>
	public static int PendingMaxPlayers { get; private set; } = 6;

	/// <summary>Expansions chosen in the host dialog, fixed for the lobby's life. Null unless hosting.</summary>
	public static List<string> PendingHostExpansions { get; private set; }

	/// <summary>
	/// Lobby the player was invited to through the Steam overlay, picked up by the friends screen.
	/// 0 when there is no pending invite.
	/// </summary>
	public static long PendingInviteLobbyId { get; private set; }

	/// <summary>Reads and clears the pending invite, so it can only ever be acted on once.</summary>
	public static long ConsumePendingInvite()
	{
		long lobbyId = PendingInviteLobbyId;
		PendingInviteLobbyId = 0;
		return lobbyId;
	}

	public static void SetHostGodot(List<string> expansions)
	{
		PendingLobbyIntent    = LobbyIntent.HostGodot;
		PendingSteamLobbyId   = 0;
		PendingHostExpansions = expansions;
	}

	public static void SetHostSteam(long lobbyId, int maxPlayers, List<string> expansions)
	{
		PendingLobbyIntent    = LobbyIntent.HostSteam;
		PendingSteamLobbyId   = lobbyId;
		PendingMaxPlayers     = maxPlayers;
		PendingHostExpansions = expansions;
	}

	public static void SetJoinSteam(long lobbyId)
	{
		PendingLobbyIntent  = LobbyIntent.JoinSteam;
		PendingSteamLobbyId = lobbyId;
	}

	public static void ClearLobbyIntent()
	{
		PendingLobbyIntent    = LobbyIntent.None;
		PendingSteamLobbyId   = 0;
		PendingHostExpansions = null;
		// An invite nobody consumed is stale the moment another lobby flow starts: leaving it set makes
		// the next visit to the friends screen auto-join a lobby that is probably already gone.
		PendingInviteLobbyId = 0;
	}

	/// <summary>
	/// Guards the async host/join flows. Needed because <see cref="MenuPanelButton"/> emits Pressed
	/// even while Disabled, and because a second click during the await would open a second dialog.
	/// </summary>
	private bool _flowBusy;

	/// <summary>
	/// True while an invite prompt is on screen, so a friend spamming the invite button cannot stack a
	/// pile of dialogs on top of each other.
	/// </summary>
	private bool _invitePromptOpen;

	/// <summary>
	/// Whether Steam has confirmed the ranked ladder exists. The Leaderboard button's Disabled flag is
	/// only the visual half of that gate — <see cref="MenuPanelButton"/> emits Pressed even while
	/// Disabled — so this is what actually stops a greyed-out button opening the window.
	/// </summary>
	private bool _leaderboardAvailable;

	// Scene wiring: a GetNode failure here means a broken .tscn, which is a real bug worth
	// surfacing rather than a silent console line.
	public override void _Ready() => Guard.Try(ReadyInternal, "MainMenu._Ready");

	private void ReadyInternal()
	{
		ErrorInjection.MaybeThrow(ErrorInjection.Site.MenuReady);

		// You are on the main menu, so nothing is pending. Not folded into ClearLobbyIntent, which
		// MultiplayerLobby.ReadyInternal calls on itself before hosting — clearing the save there would
		// destroy the very payload the lobby had just arrived to restore.
		GameManager.PendingSave = null;
		GameManager.PendingScenarioJson = null;

		// Same reasoning, and the backstop for any exit that does not run SceneFlow's leaveSession
		// teardown: standing on the main menu, there is no host to have told us who we are.
		SessionIdentity.Reset();

		Label version = GetNode<Label>("%VersionLabel");
		version.Text = $"v{BuildInfo.Version}";

		var tutorial         = GetNode<MenuPanelButton>("%TutorialButton");
		var skirmish         = GetNode<MenuPanelButton>("%SkirmishButton");
		var loadGame         = GetNode<MenuPanelButton>("%LoadGameButton");
		var multiplayerHost  = GetNode<MenuPanelButton>("%MultiplayerHostButton");
		var multiplayerJoin  = GetNode<MenuPanelButton>("%MultiplayerJoinButton");
		var leaderboard      = GetNode<MenuPanelButton>("%LeaderboardButton");
		var settings         = GetNode<MenuPanelButton>("%SettingsButton");
		var quit             = GetNode<MenuPanelButton>("%QuitButton");

		tutorial.ButtonText        = "MENU_BTN_TUTORIAL";
		skirmish.ButtonText        = "MENU_BTN_SKIRMISH";
		loadGame.ButtonText        = "MENU_BTN_LOAD_GAME";
		multiplayerHost.ButtonText = "MENU_BTN_HOST_GAME";
		multiplayerJoin.ButtonText = "MENU_BTN_JOIN_GAME";
		leaderboard.ButtonText     = "MENU_BTN_LEADERBOARD";
		settings.ButtonText        = "MENU_BTN_SETTINGS";
		quit.ButtonText            = "MENU_BTN_QUIT";

		tutorial.Pressed        += OnTutorialPressed;
		skirmish.Pressed        += OnSkirmishPressed;
		loadGame.Pressed        += OnLoadGamePressed;
		multiplayerHost.Pressed += OnMultiplayerHostPressed;
		multiplayerJoin.Pressed += OnMultiplayerJoinPressed;
		leaderboard.Pressed     += OnLeaderboardPressed;
		settings.Pressed        += OnSettingsPressed;
		quit.Pressed            += OnQuitPressed;

		// Extras are debug tools: a release export hides the whole section unless launched with --debug.
		var personaEditor = GetNode<MenuPanelButton>("%PersonaEditorButton");
		personaEditor.ButtonText = "MENU_BTN_PERSONA_EDITOR";
		personaEditor.Pressed   += OnPersonaEditorPressed;

		_desktopButtonStyle = skirmish.GetThemeStylebox("normal");
		ApplyLayout();
		PhoneLayout.Changed += ApplyLayout;

		// Greyed out until Steam confirms the ladder exists — see EnableLeaderboardIfAvailableAsync.
		// Disabled is only the visual half of that gate: MenuPanelButton fires Pressed even while
		// Disabled, so _leaderboardAvailable is what actually blocks the click.
		leaderboard.Disabled = true;
		Guard.FireAndForget(EnableLeaderboardIfAvailableAsync, "MainMenu.LeaderboardProbe");

		if (SteamworksApi.Instance != null)
		{
			SteamworksApi.Instance.JoinRequested  += OnSteamJoinRequested;
			SteamworksApi.Instance.InviteReceived += OnSteamInviteReceived;

			// Steam launched us from an accepted invite: join it now instead of leaving the player on the menu.
			long launchLobby = SteamworksApi.Instance.TakeLaunchLobby();
			if (launchLobby != 0)
				Callable.From(() => OnSteamJoinRequested(launchLobby)).CallDeferred();
		}

		ShowExpansionBanners();

		if (_pendingNotice is { } notice)
		{
			_pendingNotice = null;
			Callable.From(() => Guard.FireAndForget(() => MenuNotice.ShowMessageAsync(this, notice.Title, notice.Message),
				"MainMenu.PendingNotice")).CallDeferred();
		}
	}

	private StyleBox _desktopButtonStyle;

	private static readonly StyleBoxFlat PhoneButtonStyle = new()
	{
		BgColor         = new Color(0.047f, 0.051f, 0.039f, 0.74f),
		BorderColor     = new Color(0.851f, 0.678f, 0.361f, 0.85f),
		BorderWidthLeft = 8,
	};

	/// <summary>
	/// The phone shows only what is played there: no multiplayer, no extras, and what is left in rows a
	/// thumb can hit, with Settings and Quit sharing one so that it all fits.
	/// </summary>
	private void ApplyLayout()
	{
		bool phone = PhoneLayout.IsActive;

		foreach (string node in new[] { "%PlayHeader", "%MultiplayerHeader", "%MultiplayerHostButton", "%MultiplayerJoinButton", "%LeaderboardButton", "%GapMulti" })
			GetNode<Control>(node).Visible = !phone;
		foreach (string node in new[] { "%ExtrasHeader", "%PersonaEditorButton", "%GapExtras" })
			GetNode<Control>(node).Visible = !phone && GameContext.IsDebugMode;

		var column = GetNode<VBoxContainer>("%Column");
		column.OffsetRight = phone ? -PhoneLayout.SideInset - 60f : -140f;
		column.OffsetLeft  = column.OffsetRight - (phone ? 900f : 550f);
		column.AddThemeConstantOverride("separation", phone ? 14 : 6);

		var systemRow = GetNode<BoxContainer>("%SystemRow");
		systemRow.Vertical = !phone;
		systemRow.AddThemeConstantOverride("separation", phone ? 14 : 6);

		foreach (string node in new[] { "%TutorialButton", "%SkirmishButton", "%LoadGameButton", "%SettingsButton", "%QuitButton" })
		{
			var button = GetNode<MenuPanelButton>(node);
			button.CustomMinimumSize   = new Vector2(0, phone ? 124 : 58);
			button.SizeFlagsHorizontal = SizeFlags.ExpandFill;
			button.AddThemeStyleboxOverride("normal", phone ? PhoneButtonStyle : _desktopButtonStyle);
			button.GetNode<Label>("ContentContainer/Label").AddThemeFontSizeOverride("font_size", phone ? 60 : 32);
		}

		if (phone) GetNode<Label>("%Kicker").AddThemeFontSizeOverride("font_size", 28);
		else GetNode<Label>("%Kicker").RemoveThemeFontSizeOverride("font_size");

		// Out of a phone's rounded corner, along with the expansion banners above it.
		var version = GetNode<Label>("%VersionLabel");
		version.OffsetLeft  = 24f + PhoneLayout.CornerInset;
		version.OffsetRight = version.OffsetLeft + 300f;
	}

	/// <summary>Why the player was just sent here from a game (the host removed them), shown once on arrival.</summary>
	private static (string Title, string Message)? _pendingNotice;

	public static void SetPendingNotice(string title, string message) => _pendingNotice = (title, message);

	private const float BannerWidth  = 420f;
	private const float BannerMargin = 40f;

	/// <summary>
	/// Bottom-left, the banner of every expansion this install can play (its manifest's menuBanner),
	/// stacked upwards, edges faded into the backdrop. Nothing at all without one.
	/// </summary>
	private void ShowExpansionBanners()
	{
		Shader fade = GD.Load<Shader>("res://assets/materials/EdgeFade.gdshader");
		float bottom = -BannerMargin;
		foreach (LoadedExpansion expansion in ExpansionRegistry.All.Where(e => e.IsAvailable && !string.IsNullOrEmpty(e.Manifest.MenuBanner)))
		{
			Texture2D texture = GD.Load<Texture2D>(expansion.ResFolder + expansion.Manifest.MenuBanner);
			if (texture == null) continue;

			float height = BannerWidth * texture.GetHeight() / texture.GetWidth();
			TextureRect banner = new()
			{
				Name        = $"Banner_{expansion.Manifest.Id}",
				Texture     = texture,
				ExpandMode  = TextureRect.ExpandModeEnum.IgnoreSize,
				StretchMode = TextureRect.StretchModeEnum.KeepAspect,
				MouseFilter = MouseFilterEnum.Ignore,
				Material    = new ShaderMaterial { Shader = fade },
			};
			AddChild(banner);
			banner.SetAnchorsPreset(LayoutPreset.BottomLeft);
			banner.OffsetLeft   = BannerMargin + PhoneLayout.CornerInset;
			banner.OffsetRight  = banner.OffsetLeft + BannerWidth;
			banner.OffsetBottom = bottom;
			banner.OffsetTop    = bottom - height;
			bottom -= height + BannerMargin / 2;
		}
	}

	public override void _ExitTree()
	{
		PhoneLayout.Changed -= ApplyLayout;
		if (SteamworksApi.Instance != null)
		{
			SteamworksApi.Instance.JoinRequested  -= OnSteamJoinRequested;
			SteamworksApi.Instance.InviteReceived -= OnSteamInviteReceived;
		}
	}

	/// <summary>
	/// The player accepted an invite or pressed "Join game" in the Steam overlay. The decision is already
	/// made, so this joins straight away, handing the lobby to the friends screen which owns the
	/// join-then-connect sequence.
	/// </summary>
	private void OnSteamJoinRequested(long lobbyId)
	{
		// An invite can arrive at any time, including mid-session. Joining then would tear down a
		// game in progress, so it is ignored unless we are idle on the menu.
		if (InSession())
		{
			DebugUtilities.PrintPeer($"Ignoring Steam invite to {lobbyId}: already in a session");
			return;
		}

		PendingInviteLobbyId = lobbyId;
		ClearLobbyIntent();
		SceneFlow.ChangeScene(this, SteamLobbiesScenePath);
	}

	/// <summary>
	/// An invite arrived while the game is already open. Steam's own notification is a chat toast that is
	/// easy to miss and drags the player through the overlay, so the invite is put up as a prompt here
	/// instead — but only on the menu, and only when there is nothing else in flight to interrupt.
	/// </summary>
	private void OnSteamInviteReceived(ulong inviterSteamId, long lobbyId)
	{
		if (InSession())
		{
			DebugUtilities.PrintPeer($"Ignoring Steam invite to {lobbyId}: already in a session");
			return;
		}

		// Mid host/join flow the player is already several clicks into something. Interrupting that would
		// also risk accepting while a lobby is halfway through being created, which would strand it.
		if (_flowBusy || _invitePromptOpen)
		{
			DebugUtilities.PrintPeer($"Ignoring Steam invite to {lobbyId}: the menu is busy");
			return;
		}

		_invitePromptOpen = true;
		Guard.FireAndForget(() => PromptInviteAsync(inviterSteamId, lobbyId), "MainMenu.SteamInvite");
	}

	/// <summary>
	/// Whether this process is actually in a multiplayer session.
	///
	/// Deliberately not the obvious <c>MultiplayerPeer != null</c>. Godot's MultiplayerAPI starts life
	/// holding an <see cref="OfflineMultiplayerPeer"/>, which is non-null AND reports its connection
	/// status as Connected, so the null check was already true on a freshly launched main menu — every
	/// incoming Steam invite was being dropped as "already in a session". Same shape as the peer-adoption
	/// check in <see cref="MultiplayerLobby"/>.
	///
	/// Null is still a real state on this path: <see cref="SceneFlow.ChangeScene"/> with leaveSession
	/// assigns null outright, and that does stick.
	/// </summary>
	private bool InSession()
	{
		MultiplayerPeer peer = Multiplayer?.MultiplayerPeer;
		if (peer == null || peer is OfflineMultiplayerPeer) return false;
		return peer.GetConnectionStatus() != MultiplayerPeer.ConnectionStatus.Disconnected;
	}

	private async Task PromptInviteAsync(ulong inviterSteamId, long lobbyId)
	{
		try
		{
			string inviter = SteamworksApi.Instance.PersonaNameFor(inviterSteamId);

			// A toast, not a dialog: the invite arrived unannounced, so it must not stop the player
			// doing whatever they were already doing on the menu.
			bool join = await MenuToast.ShowAsync(this,
				string.Format(Tr("MENU_INVITE_PROMPT"), inviter), Tr("MENU_BTN_JOIN_GAME"));

			if (!IsInstanceValid(this) || !join) return;

			// Re-checked after the await: the player had all the time in the world to start something
			// else while the prompt was up.
			OnSteamJoinRequested(lobbyId);
		}
		finally
		{
			if (IsInstanceValid(this)) _invitePromptOpen = false;
		}
	}

	private void OnTutorialPressed()
	{
		SceneFlow.ChangeScene(this, TutorialScenePath);
	}

	private void OnSkirmishPressed()
	{
		SceneFlow.ChangeScene(this, SkirmishScenePath);
	}

	private void OnLoadGamePressed()
	{
		SceneFlow.ChangeScene(this, LoadGameScenePath);
	}

	private void OnPersonaEditorPressed()
	{
		if (_flowBusy || !GameContext.IsDebugMode) return;
		SceneFlow.ChangeScene(this, PersonaEditorScenePath);
	}

	private void OnMultiplayerHostPressed()
	{
		if (_flowBusy) return;
		_flowBusy = true;
		Guard.FireAndForget(HostFlowAsync, "MainMenu.HostFlow");
	}

	private async Task HostFlowAsync()
	{
		try
		{
			HostOptionsDialog.Result choice = await HostOptionsDialog.PromptAsync(this);
			if (!IsInstanceValid(this)) return;

			switch (choice.Mode)
			{
				case HostOptionsDialog.HostMode.Godot:
					SetHostGodot(choice.Expansions);
					SceneFlow.ChangeScene(this, LobbyScenePath);
					break;

				case HostOptionsDialog.HostMode.Steam:
					await StartSteamHostAsync(choice);
					break;
			}
		}
		finally
		{
			if (IsInstanceValid(this)) _flowBusy = false;
		}
	}

	/// <summary>
	/// Creates the Steam lobby before navigating. Doing it here rather than in the lobby screen means
	/// a Steam failure leaves the player on the menu with the Godot option still one click away,
	/// instead of stranding them on a lobby screen that never finished hosting.
	/// </summary>
	private async Task StartSteamHostAsync(HostOptionsDialog.Result choice)
	{
		long lobbyId = await HostLaunch.CreateSteamLobbyAsync(
			this, choice, GameManager.Instance?.MultiplayerScenario()?.Title);

		if (!IsInstanceValid(this) || lobbyId == 0) return;   // the helper has already told the player

		SetHostSteam(lobbyId, choice.MaxPlayers, choice.Expansions);
		SceneFlow.ChangeScene(this, LobbyScenePath);
	}

	private void OnMultiplayerJoinPressed()
	{
		if (_flowBusy) return;
		_flowBusy = true;
		Guard.FireAndForget(JoinFlowAsync, "MainMenu.JoinFlow");
	}

	private async Task JoinFlowAsync()
	{
		try
		{
			JoinOptionsDialog.JoinMode mode = await JoinOptionsDialog.PromptAsync(this);
			if (!IsInstanceValid(this)) return;

			// Both join paths establish the connection on their own screen and hand the live peer to
			// the lobby, which adopts it. No pending intent is needed for the direct-IP path.
			ClearLobbyIntent();

			switch (mode)
			{
				case JoinOptionsDialog.JoinMode.DirectIp:
					SceneFlow.ChangeScene(this, JoinScenePath);
					break;

				case JoinOptionsDialog.JoinMode.SteamFriends:
					SceneFlow.ChangeScene(this, SteamLobbiesScenePath);
					break;
			}
		}
		finally
		{
			if (IsInstanceValid(this)) _flowBusy = false;
		}
	}

	/// <summary>
	/// The same dialog the in-game Escape menu opens — see <see cref="SettingsDialog"/>. Guarded by
	/// <see cref="_flowBusy"/> like the host and join flows: MenuPanelButton fires Pressed even while
	/// Disabled, and a second click during the await would stack a second dialog.
	/// </summary>
	private void OnSettingsPressed()
	{
		if (_flowBusy) return;
		_flowBusy = true;
		Guard.FireAndForget(SettingsFlowAsync, "MainMenu.SettingsFlow");
	}

	private async Task SettingsFlowAsync()
	{
		try
		{
			await SettingsDialog.ShowAsync(this);
		}
		finally
		{
			if (IsInstanceValid(this)) _flowBusy = false;
		}
	}

	/// <summary>
	/// Enables the Leaderboard button once Steam confirms the ladder exists, and makes sure the player is
	/// on it before they can open it.
	///
	/// Without the existence check the button would open a window that can only report failure — no
	/// Steam, or an app whose Steamworks configuration has no <c>Ranked_Base_Game</c> leaderboard on it.
	///
	/// Runs in the background rather than blocking <see cref="ReadyInternal"/>: these are round trips to
	/// Steam, and a slow answer must not hold up the whole menu. Nothing waits on the button, which
	/// starts out disabled either way.
	/// </summary>
	private async Task EnableLeaderboardIfAvailableAsync()
	{
		if (!SteamworksApi.IsAvailable) return;

		bool exists = await SteamworksApi.Instance.HasLeaderboardAsync(LeaderboardDialog.LeaderboardName);
		if (!IsInstanceValid(this) || !exists) return;

		// Seeded before the button goes live rather than alongside it. Steam answers every leaderboard
		// request on one shared signal with nothing to tell two of them apart, so a player quick enough
		// to open the window while the seeding round trip was still out would have seen an empty board.
		//
		// The result is deliberately ignored: a failed write leaves the board readable, and the window
		// falls back to StartingElo for a missing entry anyway.
		await SteamworksApi.Instance.EnsureRankedAsync(
			LeaderboardDialog.LeaderboardName, LeaderboardDialog.StartingElo);

		// The player had the whole probe in which to leave the menu.
		if (!IsInstanceValid(this)) return;

		_leaderboardAvailable = true;
		GetNode<MenuPanelButton>("%LeaderboardButton").Disabled = false;
	}

	/// <summary>
	/// Opens the ranked ladder. Guarded by <see cref="_flowBusy"/> like the other dialog flows, and by
	/// <see cref="_leaderboardAvailable"/>: MenuPanelButton fires Pressed even while Disabled, so the
	/// greyed-out button would otherwise still open the window on a leaderboard that is not there.
	/// </summary>
	private void OnLeaderboardPressed()
	{
		if (_flowBusy || !_leaderboardAvailable) return;
		_flowBusy = true;
		Guard.FireAndForget(LeaderboardFlowAsync, "MainMenu.LeaderboardFlow");
	}

	private async Task LeaderboardFlowAsync()
	{
		try
		{
			await LeaderboardDialog.ShowAsync(this);
		}
		finally
		{
			if (IsInstanceValid(this)) _flowBusy = false;
		}
	}

	private void OnQuitPressed()
	{
		GetTree().Quit();
	}

	private static GameResult CreateFakeGameResult()
	{
		// Made-up per-faction, per-round scores over 20 rounds.
		var fakeScores = new Dictionary<Faction, int[]>
		{
			[Faction.GERMANY]        = new[] { 3, 2, 4, 1, 3, 5, 2, 4, 3, 2, 4, 3, 5, 2, 3, 4, 2, 3, 4, 3 },
			[Faction.JAPAN]          = new[] { 2, 3, 1, 4, 2, 3, 1, 2, 3, 2, 1, 3, 2, 4, 2, 1, 3, 2, 3, 2 },
			[Faction.ITALY]          = new[] { 1, 0, 2, 1, 3, 1, 2, 1, 2, 0, 1, 2, 1, 3, 2, 1, 0, 2, 1, 2 },
			[Faction.UNITED_KINGDOM] = new[] { 2, 3, 2, 4, 1, 3, 2, 3, 2, 4, 3, 2, 1, 3, 2, 4, 3, 2, 3, 2 },
			[Faction.SOVIET]         = new[] { 4, 2, 3, 2, 4, 3, 2, 4, 3, 2, 4, 3, 2, 3, 4, 2, 3, 4, 2, 3 },
			[Faction.UNITED_STATES]  = new[] { 1, 2, 3, 2, 3, 4, 2, 3, 2, 3, 4, 2, 3, 2, 3, 4, 2, 3, 2, 3 },
		};

		// Fallback display data for when no game has been loaded (StaticGameData is empty on this path).
		var fakeLabels = new Dictionary<Faction, string>
		{
			[Faction.GERMANY] = "Germany",       [Faction.JAPAN] = "Japan",           [Faction.ITALY] = "Italy",
			[Faction.UNITED_KINGDOM] = "United Kingdom", [Faction.SOVIET] = "Soviet Union", [Faction.UNITED_STATES] = "United States",
		};
		// Match the real faction colours from QGData_Factions_V2.json.
		var fakeColors = new Dictionary<Faction, string>
		{
			[Faction.GERMANY] = "#5f5f5e",        [Faction.JAPAN] = "#ccddee",         [Faction.ITALY] = "#c20070",
			[Faction.UNITED_KINGDOM] = "#b1b103", [Faction.SOVIET] = "#b60101",        [Faction.UNITED_STATES] = "#006d23",
		};

		var factions = new List<FactionResult>();
		int axisTotal = 0;
		int alliesTotal = 0;

		foreach (Faction faction in StaticGameData.PlayableFactions)
		{
			FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
			int[] roundPoints = fakeScores[faction];

			var perRound = new List<RoundScore>();
			int total = 0;
			for (int i = 0; i < roundPoints.Length; i++)
			{
				perRound.Add(new RoundScore { Round = i + 1, Points = roundPoints[i] });
				total += roundPoints[i];
			}

			if (team == FactionTeam.AXIS) axisTotal += total;
			else if (team == FactionTeam.ALLIES) alliesTotal += total;

			factions.Add(new FactionResult
			{
				Faction = faction,
				Team = team,
				Total = total,
				PerRound = perRound,
				FactionData = StaticGameData.FactionDataMap.GetValueOrDefault(faction)
					?? new FactionData
					{
						Index = (int)faction,
						UniqueName = faction.ToString(),
						Label = fakeLabels[faction],
						ColorString = fakeColors[faction]
					}
			});
		}

		return new GameResult
		{
			WinningTeam = alliesTotal > axisTotal ? FactionTeam.ALLIES : FactionTeam.AXIS,
			IsDraw = false,
			AxisTotal = axisTotal,
			AlliesTotal = alliesTotal,
			FinalRound = 20,
			EndReason = "Test result",
			Factions = factions
		};
	}
}
