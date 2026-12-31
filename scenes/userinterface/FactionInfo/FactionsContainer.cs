using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

public partial class FactionsContainer : Control
{
    public static FactionsContainer Current;

    private VBoxContainer Column => GetNode<VBoxContainer>("%FactionsColumn");
    private Panel Pole => GetNode<Panel>("%Pole");
    private Control FactionsPole => GetNode<Control>("FactionsPole");

    public Dictionary<Faction, FactionInfoRow> FactionInfoNodes = new();

    /// <summary>
    /// Whether <see cref="_Ready"/> got as far as connecting. Only the authority peer subscribes, so
    /// tearing down unconditionally would disconnect signals that were never connected.
    /// </summary>
    private bool _subscribed;

    /// <summary>How much larger than on the desktop the pole is on the phone, where there is room for it.</summary>
    private const float PhoneScale = 1.75f;
    /// <summary>The gap between pennants, which the cards in play stick up into. Larger on the phone, as those cards are.</summary>
    private const int RowGap = 26;
    public const int PhoneRowGap = 30;
    /// <summary>Pole above the first pennant and below the last.</summary>
    private const float PoleEnds = 16f;

    public override void _Ready()
    {
        ApplyLayout();
        PhoneLayout.Changed += ApplyLayout;
        if(SessionIdentity.IsLocalAuthority(this))
        {
            DebugUtilities.PrintPeerFinest($"Setting up FactionsContainer for local player: {GetMultiplayerAuthority()}");
            Current = this;
            EventBus.Instance.PlayerJoined += InitChildElements;
            EventBus.Instance.PlayerLeft += InitChildElements;
            EventBus.Instance.FactionsAssigned += InitChildElements;
            EventBus.Instance.GameSessionStarted += InitChildElements;
            EventBus.Instance.UserInterfaceReady += OnUserInterfaceReady;
            _subscribed = true;
        }
        DebugUtilities.PrintPeerFinest($"FactionsContainer ready: {GetMultiplayerAuthority()}");
    }

    public override void _ExitTree()
    {
        // EventBus is a process-wide static, so anything left connected here outlives the game scene.
        // That is not merely a leak: a Godot C# signal invokes all of its handlers through ONE
        // multicast delegate, so the first stale handler to throw ObjectDisposedException aborts the
        // whole emission and every handler behind it — including the next game's — is silently
        // skipped. That is exactly how quitting and loading a second game left the faction strip empty.
        if (Current == this) Current = null;
        PhoneLayout.Changed -= ApplyLayout;

        if (!_subscribed || EventBus.Instance == null) return;
        _subscribed = false;

        EventBus.Instance.PlayerJoined -= InitChildElements;
        EventBus.Instance.PlayerLeft -= InitChildElements;
        EventBus.Instance.FactionsAssigned -= InitChildElements;
        EventBus.Instance.GameSessionStarted -= InitChildElements;
        // A named method, not the lambda this used to be: `-=` can only match a delegate built from
        // the same method, and there is no way to name an inline closure at teardown.
        EventBus.Instance.UserInterfaceReady -= OnUserInterfaceReady;
    }

    // ── Phone: hold a flag to read its cards in play ─────────────────────────

    /// <summary>The flag under the finger, or null when it has slid off them all.</summary>
    private FactionInfoRow _underFinger;
    private bool _pressing;
    private bool _pressedDeckCount;
    private bool _reading;
    private ulong _pressedAt;
    private Vector2 _pressedFrom;

    /// <summary>
    /// A finger went down on a flag. Lifted soon it is a tap; held, the flag's status and response cards
    /// show until it lifts, and sliding goes from flag to flag, as over the hand and the history strip.
    /// </summary>
    public void PressFlag(FactionInfoRow row, bool onDeckCount, Vector2 at)
    {
        _pressing = true;
        _reading = false;
        _underFinger = row;
        _pressedDeckCount = onDeckCount;
        _pressedAt = Time.GetTicksMsec();
        _pressedFrom = at;
    }

    public override void _Process(double delta)
    {
        if (!_pressing || _reading || Time.GetTicksMsec() - _pressedAt < FactionHandDisplay.TapMilliseconds) return;
        _reading = true;
        if (IsInstanceValid(_underFinger)) _underFinger.ShowCardsInPlay();
    }

    public override void _Input(InputEvent e)
    {
        if (!_pressing) return;
        if (e is InputEventMouseMotion motion) SlideTo(motion.Position);
        else if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false } release) LiftFinger(release.Position);
    }

    private void SlideTo(Vector2 at)
    {
        FactionInfoRow under = FactionInfoNodes.Values.FirstOrDefault(row => IsInstanceValid(row) && row.IsUnderFinger(at));
        if (under == _underFinger) return;
        if (_reading && IsInstanceValid(_underFinger)) _underFinger.HideCardsInPlay();
        _underFinger = under;
        if (_reading) under?.ShowCardsInPlay();
    }

    private void LiftFinger(Vector2 at)
    {
        _pressing = false;
        // The rows are rebuilt when players join or leave, which can happen under the finger.
        if (!IsInstanceValid(_underFinger)) return;
        if (_reading) _underFinger.HideCardsInPlay();
        else if (at.DistanceTo(_pressedFrom) < FactionHandDisplay.TapDrift) _underFinger.Tap(_pressedDeckCount);
    }

    private void OnUserInterfaceReady()
    {
        DebugUtilities.PrintPeerFinest("FactionsContainer received UserInterfaceReady signal, initializing child elements");
        InitChildElements();
    }


    private void InitChildElements()
    {
        DebugUtilities.PrintPeerFinest("FactionsContainer initializing child elements");
        foreach (Node child in Column.GetChildren())
        {
            Column.RemoveChild(child);
            child.QueueFree();
        }

        FactionInfoNodes.Clear();

        // One row per faction that takes turns. A minor faction (France, China) shares its patron's row:
        // FactionInfoRow folds its score in and hangs its pieces as extra tags.
        List<Faction> playerFactions = StaticGameData.PlayableFactions;
        
        // If no factions assigned yet, don't show any rows
        if (playerFactions.Count == 0)
        {
            return;
        }

        foreach (Faction faction in playerFactions)
        {
            FactionInfoRow rowInstance = AssetRepository.FactionInfoRowScenePacked.Instantiate<FactionInfoRow>();
            rowInstance.Faction = faction;
            Column.AddChild(rowInstance);
            FactionInfoNodes[faction] = rowInstance;
            rowInstance.HeightChanged += SizePole;
        }
        SizePole();
        ApplyBannerScale();
    }

    private void ApplyLayout()
    {
        Column.AddThemeConstantOverride("separation", PhoneLayout.IsActive ? PhoneRowGap : RowGap);
        SizePole();
        ApplyBannerScale();
    }

    /// <summary>The pole runs from the finial to just past the last pennant, however tall an open row's AI persona view makes it.</summary>
    private void SizePole()
    {
        List<FactionInfoRow> rows = FactionInfoNodes.Values.Where(IsInstanceValid).ToList();
        if (rows.Count == 0) return;
        float rowHeight = rows.Sum(row => row.CustomMinimumSize.Y) + (rows.Count - 1) * Column.GetThemeConstant("separation");
        Pole.Size = Pole.Size with { Y = rowHeight + PoleEnds };
    }

    /// <summary>
    /// Draws the flagpole, its banners and their card fans at the Faction Banner Size setting. Scaled
    /// as one piece from the top of the pole, so the finial stays put and the column grows downward.
    /// On the phone they are larger, up to where the tucked-in pennants would reach the toolbar.
    /// </summary>
    public void ApplyBannerScale()
    {
        float scale = GameSettings.BannerScale;
        if (PhoneLayout.IsActive)
        {
            int rows = Mathf.Max(FactionInfoNodes.Count, 1);
            float height = rows * FactionInfoRow.Height + (rows - 1) * PhoneRowGap + PoleEnds;
            scale = Mathf.Min(scale * PhoneScale, PhoneHud.PoleRoom(GetViewportRect().Size.Y) / height);
        }
        FactionsPole.Scale = Vector2.One * scale;
    }

    /// <summary>Opens or closes every pennant at once, when the Open Faction Banners setting changes mid-game.</summary>
    public void SetAllOpen(bool open)
    {
        foreach (FactionInfoRow row in FactionInfoNodes.Values)
            if (IsInstanceValid(row)) row.SetOpen(open);
    }

    /// <summary>For the victory screen's map view: only the pole and its pennants stay, each showing just its flag and card fans.</summary>
    public void ShowFlagsOnly()
    {
        foreach (CanvasItem child in GetChildren().OfType<CanvasItem>())
            if (child != FactionsPole) child.Visible = false;
        foreach (FactionInfoRow row in FactionInfoNodes.Values)
            if (IsInstanceValid(row)) row.ShowFlagOnly();
    }

    public FactionInfoRow GetFactionInfoNodeForFaction(Faction faction)
    {
        return FactionInfoNodes[faction];
    }
}
