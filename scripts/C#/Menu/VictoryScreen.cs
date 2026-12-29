using Godot;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// End-of-game overlay, laid over the finished game rather than replacing it: the board fades out behind
/// the result and the score overview, and Show Map fades the result away again to leave the board with
/// only the faction flags and their card fans.
/// </summary>
public partial class VictoryScreen : MenuModal
{
    /// <summary>Set by MultiplayerSession.BeginEndGame on every peer before the screen opens.</summary>
    public static GameResult PendingResult { get; set; }

    /// <summary>True while the screen is up; the game's Escape menu stays shut meanwhile.</summary>
    public static bool IsOpen { get; private set; }

    // On first use: Android runs static initializers while this very scene is still loading its script.
    private static PackedScene _scene;
    private static PackedScene Scene => _scene ??= GD.Load<PackedScene>("res://scenes/menu/VictoryScreen.tscn");

    private static readonly Color AxisColor   = new("#d98a8a");
    private static readonly Color AlliesColor = new("#8aa9d9");
    private static readonly Color GainColor   = new("#9fd98a");

    private const float GameFadeTime = 1.4f;
    private const float PanelFadeTime = 0.8f;
    private const float SwitchFadeTime = 0.45f;

    private Control Root => GetNode<Control>("Root");
    private Control Dim => GetNode<Control>("Root/Dim");
    private Control Centre => GetNode<Control>("Root/Centre");
    private Control MapBar => GetNode<Control>("%MapBar");

    private Tween _tween;
    private bool _mapShown;

    /// <summary>Lays the screen over <paramref name="parent"/>, normally the game scene; a second call is ignored.</summary>
    public static void Open(Node parent)
    {
        if (IsOpen || parent == null) return;
        parent.AddChild(Scene.Instantiate<VictoryScreen>());
    }

    public override void _Ready()
    {
        base._Ready();
        IsOpen = true;
        Guard.Try(ReadyInternal, "VictoryScreen._Ready");
    }

    public override void _ExitTree() => IsOpen = false;

    private void ReadyInternal()
    {
        GetNode<MenuPanelButton>("%MainMenuButton").Pressed += OnMainMenuPressed;
        GetNode<MenuPanelButton>("%ShowMapButton").Pressed += ShowMap;
        GetNode<MenuPanelButton>("%BackButton").Pressed += ShowResults;

        BuildHeading(PendingResult);
        GetNode<ScoreOverview>("%ScoreOverview").Select(InitialFaction(PendingResult));
        AudioManager.PlayMusic(AudioManager.MenuMusicTrack);
        FadeIn();
    }

    /// <summary>The game and its HUD fade out under the dim first, then the result fades in over them.</summary>
    private void FadeIn()
    {
        MapBar.Visible = false;
        Dim.Modulate = Colors.Transparent;
        Centre.Modulate = Colors.Transparent;

        List<CanvasItem> hud = HudItems().ToList();
        _tween = CreateTween();
        _tween.TweenProperty(Dim, "modulate:a", 1f, GameFadeTime).SetTrans(Tween.TransitionType.Sine);
        foreach (CanvasItem item in hud)
            _tween.Parallel().TweenProperty(item, "modulate:a", 0f, GameFadeTime);
        _tween.TweenCallback(Callable.From(() => StripHud(hud)));
        _tween.TweenProperty(Centre, "modulate:a", 1f, PanelFadeTime).SetTrans(Tween.TransitionType.Sine);
    }

    /// <summary>The local HUD's parts, minus the pile popup: it shows itself on hover and must still work on the map.</summary>
    private static IEnumerable<CanvasItem> HudItems()
    {
        Node hud = PlayerScene.Current?.GetNodeOrNull("Interface");
        if (hud == null) return Enumerable.Empty<CanvasItem>();
        return hud.GetChildren().OfType<CanvasItem>().Where(item => item is not PileDetailPopup);
    }

    /// <summary>Hides the faded HUD for good, except the flag pole, kept transparent for the map view.</summary>
    private static void StripHud(List<CanvasItem> hud)
    {
        foreach (CanvasItem item in hud.Where(GodotObject.IsInstanceValid))
            if (item is not FactionsContainer) item.Visible = false;
        if (IsInstanceValid(FactionsContainer.Current)) FactionsContainer.Current.ShowFlagsOnly();
    }

    private void ShowMap()
    {
        if (_mapShown) return;
        _mapShown = true;
        Switch(fadeOut: Root, fadeIn: MapBar);
    }

    private void ShowResults()
    {
        if (!_mapShown) return;
        _mapShown = false;
        Switch(fadeOut: MapBar, fadeIn: Root);
    }

    /// <summary>Cross-fades between the result and the map view; the flags fade with the map bar.</summary>
    private void Switch(Control fadeOut, Control fadeIn)
    {
        _tween?.Kill();
        // A switch mid-way through the opening fade lands where that fade would have.
        Dim.Modulate = Colors.White;
        Centre.Modulate = Colors.White;
        StripHud(HudItems().ToList());

        fadeIn.Visible = true;
        fadeIn.Modulate = fadeIn.Modulate with { A = 0f };
        _tween = CreateTween().SetParallel();
        _tween.TweenProperty(fadeOut, "modulate:a", 0f, SwitchFadeTime);
        _tween.TweenProperty(fadeIn, "modulate:a", 1f, SwitchFadeTime);
        if (IsInstanceValid(FactionsContainer.Current))
            _tween.TweenProperty(FactionsContainer.Current, "modulate:a", _mapShown ? 1f : 0f, SwitchFadeTime);
        _tween.Chain().TweenCallback(Callable.From(() => fadeOut.Visible = false));
    }

    /// <summary>Escape on the map goes back to the result; on the result it does nothing.</summary>
    protected override void Cancel() => ShowResults();

    private void BuildHeading(GameResult r)
    {
        Label title = GetNode<Label>("%Title");
        Label kicker = GetNode<Label>("%Kicker");
        Label scoreLine = GetNode<Label>("%ScoreLine");
        RichTextLabel ratingLine = GetNode<RichTextLabel>("%RatingLine");

        if (r == null)
        {
            title.Text = Tr("VICTORY_NO_RESULT");
            kicker.Visible = scoreLine.Visible = ratingLine.Visible = false;
            return;
        }

        title.Text = Tr(r.WinningTeam == FactionTeam.AXIS ? "VICTORY_BANNER_AXIS" : "VICTORY_BANNER_ALLIES");
        title.AddThemeColorOverride("font_color", r.WinningTeam == FactionTeam.AXIS ? AxisColor : AlliesColor);
        kicker.Text = string.Format(Tr("VICTORY_ENDED"), r.EndReason, r.FinalRound);
        scoreLine.Text = string.Format(Tr("VICTORY_SCORE_LINE"), r.AxisTotal, r.AlliesTotal);

        RatingChange change = r.LocalRatingChange;
        ratingLine.Visible = change != null;
        if (change == null) return;
        Color color = change.Delta >= 0 ? GainColor : AxisColor;
        string reasons = change.Reasons.Count > 0 ? $"[color=#b0a894]  ({string.Join(", ", change.Reasons)})[/color]" : string.Empty;
        ratingLine.Text = $"[center][color={color.ToHtml(false)}]{string.Format(Tr("VICTORY_RATING"), change.Delta.ToString("+0;-0"))}[/color]{reasons}[/center]";
    }

    /// <summary>The local player's first faction, or the winning team's top scorer when nobody here played.</summary>
    private static Faction InitialFaction(GameResult r)
    {
        Faction local = PlayerFactionRegistry.GetLocalPlayerFactions().FirstOrDefault(Faction.NONE);
        if (local != Faction.NONE) return local;
        FactionTeam team = r?.WinningTeam ?? FactionTeam.AXIS;
        return StaticGameData.PlayableFactions
            .OrderByDescending(f => StaticGameData.FactionTeamForFaction(f) == team)
            .ThenByDescending(VPHistory.CombinedScore)
            .FirstOrDefault(Faction.NONE);
    }

    private void OnMainMenuPressed()
    {
        if (Resolved) return;
        Resolved = true;
        // Cleanly leave the session so a fresh game can be hosted or joined.
        SceneFlow.ChangeScene(this, "res://scenes/menu/Menu.tscn", leaveSession: true);
    }
}
