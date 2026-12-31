using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// Browses the saves in <c>user://saves/</c> and starts one.
///
/// Shaped like <see cref="SteamFriendLobbiesScreen"/>, which is the existing screen with the same job:
/// a scrollable list of code-built rows each carrying its own action button, a status line, and a back
/// button.
///
/// What loading does depends on the save's <see cref="SaveGame.GameType"/>. A skirmish goes straight
/// back into the game: it is offline, one human against bots, so there is nobody to wait for and no
/// seat to re-claim (<see cref="StartSkirmish"/>). An online or ranked game does NOT go straight to the
/// game. It hands the save to <see cref="MultiplayerLobby"/> the same way hosting does, because player-to-faction ownership is runtime-only and deliberately not
/// authoritative in a save: people re-claim factions in the lobby before the board is restored, and
/// they may pick differently from last time. Nothing about the replay depends on who ends up where —
/// the host replays alone.
/// </summary>
public partial class LoadGameScreen : Control
{
    private const string LobbyScenePath = "res://scenes/menu/MultiplayerLobby.tscn";

    /// <summary>
    /// Menu.tscn, not MainMenu.tscn: the latter is the bare Control without the Camera2D and
    /// CanvasLayer wrapper, so it comes up unrendered. Same note GameMenuModal carries.
    /// </summary>
    private const string MenuScenePath = "res://scenes/menu/Menu.tscn";

    private const string ColorInfo  = "#b0a894";
    private const string ColorError = "#d98a8a";

    private VBoxContainer   _saveList;
    private RichTextLabel   _statusLabel;
    private MenuPanelButton _backButton;

    /// <summary>
    /// True while a load is in flight. Needed independently of <c>Disabled</c> because the row buttons
    /// are plain Buttons and the flow spans several awaits, during which nothing else disables them.
    /// </summary>
    private bool _busy;

    // Scene wiring: a GetNode failure here means a broken .tscn, which is a real bug worth surfacing
    // rather than a silent console line.
    public override void _Ready() => Guard.Try(ReadyInternal, "LoadGameScreen._Ready");

    private void ReadyInternal()
    {
        _saveList    = GetNode<VBoxContainer>("%SaveList");
        _statusLabel = GetNode<RichTextLabel>("%StatusLabel");
        _backButton  = GetNode<MenuPanelButton>("%BackButton");

        _backButton.ButtonText = "LOAD_BTN_BACK";
        _backButton.Pressed   += OnBackPressed;

        Refresh();
    }

    private void Refresh()
    {
        List<SaveGameMeta> saves = SaveGameService.ListSaves();
        RebuildRows(saves);

        SetStatus(saves.Count == 0
            ? Tr("LOAD_STATUS_EMPTY")
            : string.Format(Tr(saves.Count == 1 ? "LOAD_STATUS_COUNT_ONE" : "LOAD_STATUS_COUNT_OTHER"), saves.Count), ColorInfo);
    }

    private void RebuildRows(List<SaveGameMeta> saves)
    {
        foreach (Node child in _saveList.GetChildren())
            child.QueueFree();

        foreach (SaveGameMeta save in saves)
            _saveList.AddChild(BuildRow(save));
    }

    /// <summary>One save row, styled like the friend-lobby rows.</summary>
    private PanelContainer BuildRow(SaveGameMeta save)
    {
        PanelContainer panel = new();
        panel.AddThemeStyleboxOverride("panel", FactionMenuVisuals.MenuRowStyle());

        HBoxContainer row = new();
        row.AddThemeConstantOverride("separation", 10);
        panel.AddChild(row);

        Label nameLabel = MakeLabel(save.DisplayName ?? Tr("LOAD_UNNAMED"), 22, Vector2.Zero);
        nameLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        nameLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        row.AddChild(nameLabel);

        row.AddChild(MakeLabel(GameTypeKey(save.GameType), 20, new Vector2(110, 0)));
        row.AddChild(MakeLabel(FormatSavedAt(save.SavedAtIso), 20, new Vector2(200, 0)));

        // Plain Buttons, not MenuPanelButton: a row action wants a compact size, and these two need a
        // Disabled that genuinely blocks while another load is in flight.
        Button loadButton = new() { Text = "LOAD_BTN_LOAD", CustomMinimumSize = new Vector2(120, 44) };
        loadButton.Pressed += () => OnLoadPressed(save);
        row.AddChild(loadButton);

        Button deleteButton = new() { Text = "LOAD_BTN_DELETE", CustomMinimumSize = new Vector2(120, 44) };
        deleteButton.Pressed += () => OnDeletePressed(save);
        row.AddChild(deleteButton);

        return panel;
    }

    private static string GameTypeKey(SaveGameType type) => type switch
    {
        SaveGameType.Skirmish => "LOAD_TYPE_SKIRMISH",
        SaveGameType.Online   => "LOAD_TYPE_ONLINE",
        SaveGameType.Ranked   => "LOAD_TYPE_RANKED",
        _                     => type.ToString(),
    };

    private static Label MakeLabel(string text, int fontSize, Vector2 minSize)
    {
        Label label = new() { Text = text, CustomMinimumSize = minSize, VerticalAlignment = VerticalAlignment.Center };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        return label;
    }

    /// <summary>The stored timestamp is UTC ISO-8601; show it in the player's own time.</summary>
    private static string FormatSavedAt(string savedAtIso)
    {
        if (string.IsNullOrEmpty(savedAtIso)) return "—";

        return DateTimeOffset.TryParse(savedAtIso, CultureInfo.InvariantCulture,
                                       DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                       out DateTimeOffset parsed)
            ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            : savedAtIso;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // Load
    // ══════════════════════════════════════════════════════════════════════════

    private void OnLoadPressed(SaveGameMeta meta)
    {
        if (_busy) return;
        Guard.FireAndForget(() => LoadFlowAsync(meta), "LoadGameScreen.Load");
    }

    private async Task LoadFlowAsync(SaveGameMeta meta)
    {
        SetBusy(true);
        try
        {
            SaveGame save = SaveGameService.Load(meta.FilePath);
            if (save == null)
            {
                SetStatus(Tr("LOAD_ERROR_UNREADABLE"), ColorError);
                return;
            }

            if (save.Version != SaveGame.CurrentVersion)
            {
                SetStatus(string.Format(Tr("LOAD_ERROR_VERSION"), save.Version), ColorError);
                return;
            }

            if (string.IsNullOrEmpty(save.ScenarioJsonBase64))
            {
                SetStatus(Tr("LOAD_ERROR_NO_SCENARIO"), ColorError);
                return;
            }

            // The scenario travels inside the save, so the whole class of "the scenario this save
            // needs is missing" failure does not exist. Its expansions do not: they are code and content
            // this install has or lacks, and the replay only works with exactly the ones it was played with.
            List<string> missing = ExpansionRegistry.Unavailable(save.Expansions);
            if (missing.Count > 0)
            {
                SetStatus(string.Format(Tr("LOAD_ERROR_EXPANSIONS"), ExpansionIds.Describe(save.Expansions), string.Join("; ", missing)), ColorError);
                return;
            }

            if (save.ResolvedGameType == SaveGameType.Skirmish)
            {
                StartSkirmish(save);
                return;
            }

            HostOptionsDialog.Result choice = await HostOptionsDialog.PromptAsync(this, save.Expansions);
            if (!IsInstanceValid(this)) return;

            switch (choice.Mode)
            {
                case HostOptionsDialog.HostMode.Godot:
                    MainMenu.SetHostGodot(choice.Expansions);
                    HandOff(save);
                    break;

                case HostOptionsDialog.HostMode.Steam:
                    long lobbyId = await HostLaunch.CreateSteamLobbyAsync(this, choice, save.ScenarioTitle);
                    if (!IsInstanceValid(this) || lobbyId == 0) return; // the helper already explained
                    MainMenu.SetHostSteam(lobbyId, choice.MaxPlayers, choice.Expansions);
                    HandOff(save);
                    break;
            }
        }
        finally
        {
            if (IsInstanceValid(this)) SetBusy(false);
        }
    }

    /// <summary>
    /// Hand the save to the lobby.
    ///
    /// Order matters: <c>PendingSave</c> is set AFTER SetHostGodot/SetHostSteam. MultiplayerLobby's
    /// Ready calls MainMenu.ClearLobbyIntent on itself before it hosts, so anything cleared there would
    /// be destroyed on arrival — which is exactly why the save does not ride on the lobby intent.
    /// </summary>
    private void HandOff(SaveGame save)
    {
        GameManager.ArmRestore(save);

        DebugUtilities.PrintPeer($"LoadGameScreen: restoring '{save.DisplayName}' ({save.Events.Count} event(s))");
        SceneFlow.ChangeScene(this, LobbyScenePath);
    }

    /// <summary>
    /// Restore a skirmish without the lobby: the same offline setup <see cref="SkirmishScreen"/> starts
    /// a fresh one with, seated from the save. The human (peer 1) takes every seat a person held, and
    /// each bot seat gets its own AI seat again. Each bot's difficulty is the save's, Hard if it has none.
    /// </summary>
    private void StartSkirmish(SaveGame save)
    {
        GameManager.ArmRestore(save);
        GameManager.PendingFactionIntro = false;
        GameManager.PendingNormalAiFactions = save.ResolvedNormalAiFactions;
        GameManager.PendingHotSeat = save.HotSeat;

        GetNode<GameManager>("/root/GameManager").SetPendingPlayerFactionAssignments(BuildSkirmishAssignments(save));

        // As SkirmishScreen.StartGame: without a peer the readiness barrier hangs; OfflineMultiplayerPeer
        // is unique id 1 with no peers, so it fires at once. Must precede the scene change.
        Multiplayer.MultiplayerPeer ??= new OfflineMultiplayerPeer();

        DebugUtilities.PrintPeer($"LoadGameScreen: restoring skirmish '{save.DisplayName}' ({save.Events.Count} event(s))");
        SceneFlow.ChangeScene(this, SceneFlow.GameScenePath);
    }

    /// <summary>
    /// Same shape as SkirmishScreen.BuildAssignments: peer 1 kept even with no factions, one AI seat per
    /// bot faction, in turn order. A faction no seat names (a save from before seats recorded bots
    /// cannot be a skirmish, but be safe) goes to the human so all of them stay covered.
    /// </summary>
    private static List<PlayerFactionAssignment> BuildSkirmishAssignments(SaveGame save)
    {
        HashSet<Faction> aiFactions = save.Seats.Where(seat => seat.IsAi)
                                                .SelectMany(seat => seat.Factions)
                                                .ToHashSet();

        List<Faction> human = StaticGameData.PlayableFactions.Where(f => !aiFactions.Contains(f)).ToList();
        List<Faction> ai    = StaticGameData.PlayableFactions.Where(aiFactions.Contains).ToList();

        List<PlayerFactionAssignment> assignments = new()
        {
            new PlayerFactionAssignment(1, human,
                SteamworksApi.IsAvailable ? SteamworksApi.Instance.LocalPersonaName : "You"),
        };

        for (int i = 0; i < ai.Count; i++)
            assignments.Add(new PlayerFactionAssignment(
                PlayerFactionRegistry.AiSeatIdBase + i, new List<Faction> { ai[i] }, IsAi: true));

        return assignments;
    }

    // ══════════════════════════════════════════════════════════════════════════
    // Delete / leave
    // ══════════════════════════════════════════════════════════════════════════

    private void OnDeletePressed(SaveGameMeta meta)
    {
        if (_busy) return;
        Guard.FireAndForget(() => DeleteFlowAsync(meta), "LoadGameScreen.Delete");
    }

    private async Task DeleteFlowAsync(SaveGameMeta meta)
    {
        SetBusy(true);
        try
        {
            bool confirmed = await MenuNotice.ShowConfirmAsync(this, Tr("LOAD_CONFIRM_DELETE_TITLE"),
                meta.DisplayName ?? Tr("LOAD_UNNAMED"), Tr("LOAD_BTN_DELETE"));

            if (!IsInstanceValid(this) || !confirmed) return;

            if (SaveGameService.Delete(meta.FilePath))
                Refresh();
            else
                SetStatus(Tr("LOAD_ERROR_DELETE"), ColorError);
        }
        finally
        {
            if (IsInstanceValid(this)) SetBusy(false);
        }
    }

    /// <summary>
    /// No <c>leaveSession</c>: this screen never created a peer, so there is no session to leave — and
    /// asking for one would needlessly tear down state the menu still wants.
    /// </summary>
    private void OnBackPressed() => SceneFlow.ChangeScene(this, MenuScenePath);

    // ══════════════════════════════════════════════════════════════════════════
    // Status
    // ══════════════════════════════════════════════════════════════════════════

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _backButton.Disabled = busy;

        foreach (Node rowNode in _saveList.GetChildren())
            foreach (Node child in rowNode.GetChild(0).GetChildren())
                if (child is Button button) button.Disabled = busy;
    }

    private void SetStatus(string message, string colorHex)
        => _statusLabel.Text = $"[color={colorHex}]{message}[/color]";
}
