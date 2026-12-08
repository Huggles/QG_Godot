using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

/// <summary>
/// Watches every connection in a running game with its own ping, so "unreachable" means the same
/// thing on ENet and Steam and a short blip heals without anyone rejoining.
///
/// The host pings each player once a second; a player silent for <see cref="UnreachableAfter"/>
/// pauses the game (<see cref="GamePause"/>) and, at <see cref="DisconnectAfter"/>, the host decides:
/// wait, save and quit, or let a bot take over. Clients watch the host's pings the same way and are
/// told when it is gone. Transport timeouts are raised above that window so the transport never
/// gives up first.
///
/// An autoload, like NetworkApi, so its RPC path exists on every peer from the first frame. Seats are
/// keyed by their registry id (the player's original peer id), never by connection.
/// </summary>
public partial class ConnectionMonitor : Node
{
    public static ConnectionMonitor Instance { get; private set; }

    private const double PingInterval = 1.0;
    private const double TableInterval = 2.0;
    private const double UnstableAfter = 3.0;
    private const double UnreachableAfter = 5.0;
    public const double DisconnectAfter = 30.0;

    /// <summary>Above our own window, so the transport never drops a connection we are still waiting on.</summary>
    private const int TransportTimeoutMinMs = 35000;
    private const int TransportTimeoutMaxMs = 40000;

    private const int PingChannel = 1;
    private const int TableChannel = 2;

    /// <summary>Raised on every peer when a new player table arrives.</summary>
    public event Action TableChanged;

    /// <summary>The latest player table, one row per person; empty outside a multiplayer game.</summary>
    public IReadOnlyList<PlayerConnectionRow> Rows => _rows;
    private List<PlayerConnectionRow> _rows = new();

    private sealed class Seat
    {
        public int Id;
        public double LastHeard;
        public double RttMs;
        public bool Gone;
        public SeatState State = SeatState.Connected;
        /// <summary>The host chose to wait for this absence; do not ask again until it ends.</summary>
        public bool Decided;
        /// <summary>A bot held the seat when its player came back, so the bot is stood down on completion.</summary>
        public bool WasBot;
    }

    private readonly Dictionary<int, Seat> _seats = new();
    private bool _armed;

    public bool IsArmed => _armed;

    /// <summary>Host: whether a returning player may take this seat back — it is lost or bot-held.</summary>
    public bool CanRejoin(int seatId)
        => _seats.TryGetValue(seatId, out Seat seat) && seat.State is SeatState.Absent or SeatState.Bot or SeatState.Unstable;

    /// <summary>Host: the seat's player is back and being caught up. Paused until they are.</summary>
    public void BeginRejoin(int seatId)
    {
        if (!_seats.TryGetValue(seatId, out Seat seat)) return;
        seat.WasBot = seat.State == SeatState.Bot;
        seat.State = SeatState.Rejoining;
        seat.Gone = false;
        HostTick();
    }

    /// <summary>Host: caught up. A bot that held the seat is stood down on every peer.</summary>
    public void CompleteRejoin(int seatId)
    {
        if (!_seats.TryGetValue(seatId, out Seat seat)) return;
        if (seat.WasBot)
        {
            Rpc(MethodName.SetSeatAi, seatId, false);
            AiSeatRuntime.ReleaseSeat(PlayerFactionRegistry.GetPlayerSceneForSeat(seatId));
        }
        seat.WasBot = false;
        seat.Gone = false;
        seat.Decided = false;
        seat.LastHeard = Now;
        seat.RttMs = 0;
        seat.State = SeatState.Connected;
        HostTick();
    }

    /// <summary>Host: the returning connection dropped before it was caught up. Back to where the seat was.</summary>
    public void AbortRejoin(int seatId)
    {
        if (!_seats.TryGetValue(seatId, out Seat seat)) return;
        seat.State = seat.WasBot ? SeatState.Bot : SeatState.Absent;
        seat.Gone = true;
        HostTick();
    }
    private double _tickTimer;
    private double _tableTimer;
    private double _lastHeardHost;
    private bool _hostLost;
    private ConnectionLostDialog _dialog;
    private ConnectionBanner _banner;

    private static double Now => Time.GetTicksMsec() / 1000.0;

    private bool IsHost => Multiplayer?.MultiplayerPeer != null && Multiplayer.IsServer();

    public override void _Ready()
    {
        Instance = this;
        Multiplayer.PeerConnected += OnPeerConnected;
        Multiplayer.PeerDisconnected += OnPeerDisconnected;
        Multiplayer.ServerDisconnected += OnServerDisconnected;
    }

    public override void _ExitTree()
    {
        if (Instance == this) Instance = null;
        if (Multiplayer == null) return;
        Multiplayer.PeerConnected -= OnPeerConnected;
        Multiplayer.PeerDisconnected -= OnPeerDisconnected;
        Multiplayer.ServerDisconnected -= OnServerDisconnected;
    }

    // ── Lifecycle ────────────────────────────────────────────────────────────

    /// <summary>
    /// Start watching. Called on every peer once its loading cover lifts. Seats come from the players
    /// dealt factions, so one already gone at this point counts as absent from the start.
    /// </summary>
    public void Arm()
    {
        if (Multiplayer?.MultiplayerPeer is null or OfflineMultiplayerPeer) return;
        // Headless and CLI runs have nobody to answer the host's decision, and a slow peer there is not a lost one.
        if (GameContext.IsHeadless) return;

        _armed = true;
        _hostLost = false;
        _lastHeardHost = Now;
        _seats.Clear();
        if (!IsHost) return;

        int[] connected = Multiplayer.GetPeers();
        foreach (int id in PlayerFactionRegistry.GetHumanSeatIds().Where(id => id != PlayerFactionRegistry.HostPeerId))
            _seats[id] = new Seat { Id = id, LastHeard = Now, Gone = !connected.Contains(id) };

        HostTick();
    }

    /// <summary>Session teardown (SceneFlow): stop watching and let go of everything shown.</summary>
    public void Reset()
    {
        _armed = false;
        WithdrawUnanswered();
        _seats.Clear();
        _rows = new List<PlayerConnectionRow>();
        GamePause.Reset();
        _dialog?.Dismiss();
        _dialog = null;
        if (IsInstanceValid(_banner)) _banner.QueueFree();
        _banner = null;
        TableChanged?.Invoke();
    }

    /// <summary>
    /// Whether the game is held for a lost connection, as this peer sees it: the host by its own gate, a
    /// client by the host's table or by the host having gone quiet. Drives the HUD's click blocker.
    /// </summary>
    public bool IsGamePaused =>
        _armed && (IsHost
            ? GamePause.IsPaused
            : _hostLost || Now - _lastHeardHost > UnreachableAfter || _rows.Any(r => Holds(r.State)));

    /// <summary>Whether the host is holding the game for this seat.</summary>
    public bool IsSeatAbsent(int seatId) => _seats.TryGetValue(seatId, out Seat seat) && Holds(seat.State);

    /// <summary>The states the game waits for: a player who is gone, or one being caught up.</summary>
    private static bool Holds(SeatState state) => state is SeatState.Absent or SeatState.Rejoining;

    public override void _Process(double delta)
    {
        if (!_armed) return;
        _tickTimer += delta;
        if (_tickTimer < PingInterval) return;
        _tickTimer = 0;

        if (IsHost) HostTick();
        else ClientTick();
    }

    // ── Ping ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Reliable, on its own channel. Not unreliable: ENet throttles unreliable packets on a busy link, and
    /// the player being sent the most game traffic (whoever is being prompted) lost pings for seconds at a
    /// time and was taken for disconnected. Its own channel keeps it from queueing behind game traffic.
    /// </summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = false,
        TransferMode = MultiplayerPeer.TransferModeEnum.Reliable, TransferChannel = PingChannel)]
    public void Ping(long sentAtMs)
    {
        _lastHeardHost = Now;
        RpcId(1, MethodName.Pong, sentAtMs);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = false,
        TransferMode = MultiplayerPeer.TransferModeEnum.Reliable, TransferChannel = PingChannel)]
    public void Pong(long sentAtMs)
    {
        int seatId = RejoinService.ToSeat(Multiplayer.GetRemoteSenderId());
        if (!IsHost || !_seats.TryGetValue(seatId, out Seat seat) || seat.Gone) return;

        seat.LastHeard = Now;
        double rtt = Math.Max(0, (long)Time.GetTicksMsec() - sentAtMs);
        seat.RttMs = seat.RttMs <= 0 ? rtt : seat.RttMs * 0.7 + rtt * 0.3;
    }

    // ── Host ─────────────────────────────────────────────────────────────────

    private void HostTick()
    {
        int[] connected = Multiplayer.GetPeers();
        long nowMs = (long)Time.GetTicksMsec();
        foreach (Seat seat in _seats.Values)
        {
            if (seat.State is SeatState.Bot or SeatState.Rejoining || seat.Gone) continue;
            int transport = RejoinService.ToTransport(seat.Id);
            if (connected.Contains(transport)) RpcId(transport, MethodName.Ping, nowMs);
        }

        bool changed = UpdateSeatStates();

        _tableTimer += PingInterval;
        bool anyAbsent = _seats.Values.Any(s => Holds(s.State));
        if (changed || anyAbsent || _tableTimer >= TableInterval)
        {
            _tableTimer = 0;
            Rpc(MethodName.ReceiveTable, JsonSerializer.Serialize(BuildTable()));
        }

        if (anyAbsent) GamePause.Pause();
        else GamePause.Resume();

        if (_dialog == null && _seats.Values.Any(NeedsDecision))
            Guard.FireAndForget(AskHostAsync, "ConnectionMonitor.AskHost");
    }

    private bool UpdateSeatStates()
    {
        bool changed = false;
        double now = Now;
        foreach (Seat seat in _seats.Values)
        {
            if (seat.State is SeatState.Bot or SeatState.Rejoining) continue;

            double silence = now - seat.LastHeard;
            SeatState state = seat.Gone || silence > UnreachableAfter ? SeatState.Absent
                : silence > UnstableAfter ? SeatState.Unstable
                : SeatState.Connected;

            if (state == seat.State) continue;
            changed = true;
            seat.State = state;
            if (state != SeatState.Absent) seat.Decided = false;
            DebugUtilities.PrintPeer($"ConnectionMonitor: seat {seat.Id} is now {state}");
        }

        // Everyone the host was asking about came back: the question no longer stands.
        if (_dialog != null && !_seats.Values.Any(s => s.State == SeatState.Absent))
        {
            _dialog.Dismiss();
            _dialog = null;
        }

        // A player who timed out has since dropped: that is the lost-connection question now. Wait
        // re-sends, which parks on the pause until the host decides it there.
        foreach (UnansweredAsk ask in _asks.ToList())
            if (IsInstanceValid(ask.Dialog) && ask.Seats.Any(IsSeatAbsent))
                ask.Dialog.Dismiss();
        return changed;
    }

    private bool NeedsDecision(Seat seat) =>
        seat.State == SeatState.Absent && !seat.Decided && Now - seat.LastHeard >= DisconnectAfter;

    private List<PlayerConnectionRow> BuildTable()
    {
        List<PlayerConnectionRow> rows = new();
        if (PlayerFactionRegistry.GetFactionsForPeerId(PlayerFactionRegistry.HostPeerId).Count > 0)
            rows.Add(new PlayerConnectionRow(PlayerFactionRegistry.HostPeerId,
                PlayerFactionRegistry.GetDisplayNameForPeer(PlayerFactionRegistry.HostPeerId), 0,
                SeatState.Connected, 0, IsHost: true));

        double now = Now;
        foreach (Seat seat in _seats.Values.OrderBy(s => s.Id))
        {
            int left = (int)Math.Ceiling(Math.Max(0, DisconnectAfter - (now - seat.LastHeard)));
            rows.Add(new PlayerConnectionRow(seat.Id, PlayerFactionRegistry.GetDisplayNameForPeer(seat.Id),
                (int)Math.Round(seat.RttMs), seat.State, seat.State == SeatState.Absent ? left : 0, IsHost: false));
        }
        return rows;
    }

    /// <summary>
    /// The host's choice for every player past the window. Re-checked after the dialog closes: a player
    /// who came back while it was open needs nothing done.
    /// </summary>
    private async Task AskHostAsync()
    {
        List<Seat> lost = _seats.Values.Where(NeedsDecision).ToList();
        if (lost.Count == 0) return;

        string names = string.Join(", ", lost.Select(s => PlayerFactionRegistry.GetDisplayNameForPeer(s.Id)));
        bool canSave = GameFlow.Instance?.CanSave == true;

        Task<ConnectionLostDialog.Choice> prompt =
            ConnectionLostDialog.PromptHostAsync(GetTree().CurrentScene, names, canSave, !IsRanked, out _dialog);
        ConnectionLostDialog.Choice choice = await prompt;
        _dialog = null;
        if (!_armed) return;

        lost = lost.Where(s => s.State == SeatState.Absent).ToList();
        switch (choice)
        {
            case ConnectionLostDialog.Choice.SaveAndQuit:
                if (canSave && GameFlow.Instance?.CanSave == true) SaveCapture.Capture(AutoSaveName());
                SceneFlow.ChangeScene(GetTree().CurrentScene, "res://scenes/menu/Menu.tscn", leaveSession: true);
                break;
            case ConnectionLostDialog.Choice.Bot:
                foreach (Seat seat in lost) TakeOverWithBot(seat);
                HostTick();
                break;
            default:
                foreach (Seat seat in lost) seat.Decided = true;
                break;
        }
    }

    /// <summary>Host: reopen the choice for everyone it was put off for (the banner's Options button).</summary>
    public void ReopenDecision()
    {
        if (!IsHost || _dialog != null) return;
        foreach (Seat seat in _seats.Values.Where(s => s.State == SeatState.Absent)) seat.Decided = false;
        Guard.FireAndForget(AskHostAsync, "ConnectionMonitor.ReopenDecision");
    }

    /// <summary>A ranked game's seats are never handed to a bot; save and quit is the way out instead.</summary>
    private static bool IsRanked => GameFlow.Instance?.IsRanked == true;

    private void TakeOverWithBot(Seat seat)
    {
        if (IsRanked) return;
        Rpc(MethodName.SetSeatAi, seat.Id, true);
        AiSeatRuntime.TakeOverSeat(PlayerFactionRegistry.GetPlayerSceneForSeat(seat.Id));
        seat.State = SeatState.Bot;
        NetworkApi.Instance?.RerunInputsForPeer(seat.Id);
    }

    // ── Unanswered input ─────────────────────────────────────────────────────

    /// <summary>One dialog's worth of timed-out prompts: requests that expire together share it.</summary>
    private sealed class UnansweredAsk
    {
        public readonly List<int> Seats = new();
        /// <summary>The factions each seat was asked for, in the order they timed out.</summary>
        public readonly Dictionary<int, List<Faction>> Factions = new();
        public readonly TaskCompletionSource<ConnectionLostDialog.Choice> Done =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConnectionLostDialog Dialog;
    }

    private readonly List<UnansweredAsk> _asks = new();
    private UnansweredAsk _gathering;
    private Task _askChain = Task.CompletedTask;

    /// <summary>
    /// Host: <paramref name="seatId"/> let an input request run out its window, or the host cut it short.
    /// The same Wait / Save &amp; Quit / Bot question as a lost connection, but Bot also sends the player to
    /// the menu. True re-sends the request to whoever answers the seat now; false skips it (withdrawn, or
    /// nobody to ask).
    /// </summary>
    public async Task<bool> AskAboutUnansweredAsync(int seatId, IEnumerable<Faction> factions)
    {
        if (GameContext.IsHeadless || ErrorReporter.IsShuttingDown || !IsInsideTree()) return false;

        if (_gathering == null)
        {
            UnansweredAsk fresh = _gathering = new UnansweredAsk();
            _asks.Add(fresh);
            Task previous = _askChain;
            _askChain = fresh.Done.Task;
            Guard.FireAndForget(() => ShowAskAsync(fresh, previous), "ConnectionMonitor.AskUnanswered");
        }

        UnansweredAsk ask = _gathering;
        if (!ask.Seats.Contains(seatId))
        {
            ask.Seats.Add(seatId);
            ask.Factions[seatId] = new List<Faction>();
        }
        foreach (Faction faction in factions)
            if (!ask.Factions[seatId].Contains(faction)) ask.Factions[seatId].Add(faction);
        return await ask.Done.Task != ConnectionLostDialog.Choice.Withdrawn;
    }

    /// <summary>One frame of gathering first, so the opening discard's prompts expiring together ask once.</summary>
    private async Task ShowAskAsync(UnansweredAsk ask, Task previous)
    {
        await previous;
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (_gathering == ask) _gathering = null;
        if (ask.Done.Task.IsCompleted) return;

        bool canSave = GameFlow.Instance?.CanSave == true;
        bool offerBot = !IsRanked && ask.Seats.Any(IsRemoteHumanSeat);
        List<(string, string)> rows = ask.Seats.Select(seatId =>
        {
            List<Faction> factions = ask.Factions[seatId];
            string name = seatId > 0
                ? PlayerFactionRegistry.GetDisplayNameForPeer(seatId)
                : factions.Select(PlayerFactionRegistry.GetDisplayNameForFaction).FirstOrDefault(n => n != null) ?? "?";
            return (name, string.Join(", ", factions.Select(f => f.Label())));
        }).ToList();
        Task<ConnectionLostDialog.Choice> prompt = ConnectionLostDialog.PromptUnansweredAsync(GetTree().CurrentScene,
            rows, NetworkApi.InputResponseTimeoutMinutes, canSave, offerBot, out ask.Dialog);
        ConnectionLostDialog.Choice choice = await prompt;
        _asks.Remove(ask);

        switch (choice)
        {
            case ConnectionLostDialog.Choice.SaveAndQuit:
                if (canSave && GameFlow.Instance?.CanSave == true) SaveCapture.Capture(AutoSaveName());
                SceneFlow.ChangeScene(GetTree().CurrentScene, "res://scenes/menu/Menu.tscn", leaveSession: true);
                break;
            case ConnectionLostDialog.Choice.Bot:
                foreach (int seatId in ask.Seats.Where(IsRemoteHumanSeat).ToList()) RemoveWithBot(_seats[seatId]);
                HostTick();
                break;
        }
        ask.Done.TrySetResult(choice);
    }

    private bool IsRemoteHumanSeat(int seatId)
        => _armed && _seats.TryGetValue(seatId, out Seat seat) && seat.State != SeatState.Bot;

    /// <summary>Recovery sweep: the steps asking are being torn down, so every open question is dropped.</summary>
    public void WithdrawUnanswered()
    {
        foreach (UnansweredAsk ask in _asks.ToList())
        {
            ask.Done.TrySetResult(ConnectionLostDialog.Choice.Withdrawn);
            if (IsInstanceValid(ask.Dialog)) ask.Dialog.Withdraw();
        }
        _asks.Clear();
        _gathering = null;
        _askChain = Task.CompletedTask;
    }

    /// <summary>
    /// Disconnect a player who is still connected and hand their seat to a bot. They are told to leave
    /// first; a client that never acts on it (frozen, say) is cut off a few seconds later anyway.
    /// </summary>
    private void RemoveWithBot(Seat seat)
    {
        if (IsRanked) return;
        int transport = RejoinService.ToTransport(seat.Id);
        if (Multiplayer.GetPeers().Contains(transport)) RpcId(transport, MethodName.RemovedByHost);
        TakeOverWithBot(seat);
        GetTree().CreateTimer(5.0).Timeout += () =>
        {
            if (_armed && Multiplayer?.MultiplayerPeer != null && Multiplayer.GetPeers().Contains(transport))
                Multiplayer.MultiplayerPeer.DisconnectPeer(transport);
        };
    }

    /// <summary>Client: the host replaced this player with a bot. Back to the main menu, with a notice.</summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = false, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void RemovedByHost()
    {
        _hostLost = true;   // the connection closing next is our own leaving, not the host vanishing
        Banner?.Hide();
        MainMenu.SetPendingNotice(Tr("HUD_CONN_KICKED_TITLE"), Tr("HUD_CONN_KICKED_MESSAGE"));
        // Deferred: closing the peer from inside its own RPC dispatch is not safe.
        Callable.From(() => SceneFlow.ChangeScene(GetTree().CurrentScene, "res://scenes/menu/Menu.tscn", leaveSession: true))
            .CallDeferred();
    }

    /// <summary>Every peer flips the seat in its own registry, so labels and "Waiting on" agree.</summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    public void SetSeatAi(int seatId, bool isAi) => PlayerFactionRegistry.MarkSeatAi(seatId, isAi);

    private static string AutoSaveName()
    {
        string scenario = GameManager.ActiveScenarioTitle ?? "Game";
        return $"{scenario} — Round {GameFlow.Instance?.Round}, {GameFlow.Instance?.CurrentFaction.Label()} (connection lost)";
    }

    // ── Table (every peer) ───────────────────────────────────────────────────

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true,
        TransferMode = MultiplayerPeer.TransferModeEnum.Reliable, TransferChannel = TableChannel)]
    public void ReceiveTable(string json)
    {
        if (!_armed) return;
        _rows = JsonSerializer.Deserialize<List<PlayerConnectionRow>>(json) ?? new List<PlayerConnectionRow>();
        TableChanged?.Invoke();
        RefreshBanner();
    }

    private void RefreshBanner()
    {
        List<PlayerConnectionRow> rejoining = _rows.Where(r => r.State == SeatState.Rejoining).ToList();
        List<PlayerConnectionRow> absent = _rows.Where(r => r.State == SeatState.Absent).ToList();
        if (absent.Count == 0 && rejoining.Count == 0)
        {
            Banner?.Hide();
            return;
        }

        if (absent.Count == 0)
        {
            string returning = string.Join(", ", rejoining.Select(r => r.Name));
            EnsureBanner().Show(string.Format(Tr("HUD_CONN_REJOINING"), returning), Tr("HUD_CONN_CATCHING_UP"), false);
            return;
        }

        string names = string.Join(", ", absent.Select(r => r.Name));
        int left = absent.Max(r => r.SecondsLeft);
        string detail = left > 0 ? string.Format(Tr("HUD_CONN_RECONNECTING"), left) : Tr("HUD_CONN_GAME_PAUSED");

        bool offerOptions = IsHost && _dialog == null && left == 0;
        EnsureBanner().Show(string.Format(Tr("HUD_CONN_WAITING_FOR"), names), detail, offerOptions);
    }

    // ── Client ───────────────────────────────────────────────────────────────

    private void ClientTick()
    {
        if (_hostLost) return;
        double silence = Now - _lastHeardHost;

        if (silence >= DisconnectAfter)
        {
            ShowHostLost();
            return;
        }

        if (silence > UnreachableAfter)
            EnsureBanner().Show(Tr("HUD_CONN_HOST_UNREACHABLE"),
                string.Format(Tr("HUD_CONN_RECONNECTING"), (int)Math.Ceiling(DisconnectAfter - silence)), false);
        else if (!_rows.Any(r => Holds(r.State)))
            Banner?.Hide();
    }

    private void OnServerDisconnected()
    {
        if (_armed) ShowHostLost();
    }

    /// <summary>The host is gone: the only way on is out. Clients never get to save a networked game.</summary>
    private void ShowHostLost()
    {
        if (_hostLost) return;
        _hostLost = true;
        Banner?.Hide();
        Guard.FireAndForget(async () =>
        {
            await ConnectionLostDialog.PromptHostLostAsync(GetTree().CurrentScene);
            SceneFlow.ChangeScene(GetTree().CurrentScene, "res://scenes/menu/Menu.tscn", leaveSession: true);
        }, "ConnectionMonitor.HostLost");
    }

    // ── Transport ────────────────────────────────────────────────────────────

    private void OnPeerConnected(long id)
    {
        // A client only has a direct ENet link to the host; asking for any other peer logs an error.
        if (!IsHost && id != 1) return;
        if (Multiplayer.MultiplayerPeer is ENetMultiplayerPeer enet)
            enet.GetPeer((int)id)?.SetTimeout(32, TransportTimeoutMinMs, TransportTimeoutMaxMs);
    }

    private void OnPeerDisconnected(long id)
    {
        // Through the seat map: a seat's OLD connection closing after its player rejoined maps to no seat.
        if (!_armed || !IsHost || !_seats.TryGetValue(RejoinService.ToSeat((int)id), out Seat seat)) return;
        if (seat.State == SeatState.Rejoining) return;   // RejoinService handles that one
        seat.Gone = true;
        HostTick();
    }

    /// <summary>Steam's equivalent of the ENet timeout above; called once Steam is up.</summary>
    public static int SteamTimeoutMs => TransportTimeoutMaxMs;

    // ── UI ───────────────────────────────────────────────────────────────────

    private ConnectionBanner Banner => IsInstanceValid(_banner) ? _banner : null;

    private ConnectionBanner EnsureBanner()
    {
        if (Banner != null) return _banner;
        _banner = new ConnectionBanner();
        _banner.OptionsPressed += ReopenDecision;
        AddChild(_banner);
        return _banner;
    }
}
