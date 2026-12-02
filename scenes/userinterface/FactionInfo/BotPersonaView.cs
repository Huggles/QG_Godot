using Godot;

/// <summary>
/// The persona and agenda of a faction an AI plays (<see cref="BotPersonas"/>), hung under its pennant, with buttons that
/// print its map values. <see cref="FactionInfoRow"/> fades it in as the tail slides out. Never made in a production build.
/// Built in C#, in the pennant's white-on-black ink.
/// </summary>
public partial class BotPersonaView : PanelContainer
{
    private static readonly FontVariation Font = GD.Load<FontVariation>("res://scenes/menu/theme/MenuFontBodyBold.tres");
    private const int FontSize = 11;
    /// <summary>The faction whose persona this shows; set before it enters the tree.</summary>
    public Faction Faction;

    private Label _persona;
    private double _refresh;

    public override void _Ready()
    {
        Name = "BotPersonaView";
        MouseFilter = MouseFilterEnum.Ignore;
        AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.06f, 0.06f, 0.85f),
            BorderColor = StaticGameData.FactionDataMap[Faction].FactionColor,
            BorderWidthLeft = 2, BorderWidthTop = 2, BorderWidthRight = 2, BorderWidthBottom = 2,
            CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
            ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 6, ContentMarginBottom = 6,
        });

        var rows = new VBoxContainer();
        rows.AddThemeConstantOverride("separation", 2);
        AddChild(rows);
        rows.AddChild(Text("AI persona", new Color(0.961f, 0.851f, 0.541f)));
        _persona = Text(PersonaText(), Colors.White);
        _persona.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _persona.CustomMinimumSize = new Vector2(330, 0);
        rows.AddChild(_persona);
        rows.AddChild(MapValueButtons());
    }

    /// <summary>Buttons that, while hovered, print this AI's value of every space on the map (<see cref="MapValueOverlay"/>).</summary>
    private Control MapValueButtons()
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 6);
        row.AddChild(Text("Map values (hover):", new Color(0.961f, 0.851f, 0.541f)));
        foreach ((string label, MapValueOverlay.Layer layer, string tip) in new[]
        {
            ("Map", MapValueOverlay.Layer.Own, "Its fixed map: closeness to its capital, stars, and spaces its own cards name"),
            ("Enemy", MapValueOverlay.Layer.Enemy, "Spaces enemy cards name, as a minus"),
            ("Now", MapValueOverlay.Layer.Now, "What a piece of it is worth in each space on the board now: map × use − enemy"),
        })
        {
            var button = new Button { Text = label, TooltipText = tip, FocusMode = FocusModeEnum.None };
            button.AddThemeFontOverride("font", Font);
            button.AddThemeFontSizeOverride("font_size", FontSize);
            button.MouseEntered += () => MapValueOverlay.Show(Faction, layer);
            button.MouseExited += MapValueOverlay.Hide;
            row.AddChild(button);
        }
        return row;
    }

    /// <summary>Twice a second: the persona and agenda, which switches on its own as the board changes.</summary>
    public override void _Process(double delta)
    {
        if ((_refresh += delta) < 0.5) return;
        _refresh = 0;
        _persona.Text = PersonaText();
    }

    private string PersonaText() => BotPersonas.For(Faction) is { } state
        ? $"Persona {state.Persona.Name}, agenda {state.Agenda?.Name ?? "-"}" + (state.Agenda?.Description is { Length: > 0 } d ? $": {d}" : "")
        : "No persona";

    public override void _ExitTree()
    {
        // A view freed while one of its buttons is hovered must not leave the numbers on the map.
        MapValueOverlay.Hide();
    }

    private static Label Text(string text, Color color, float width = 0) => new()
    {
        Text = text,
        CustomMinimumSize = new Vector2(width, 0),
        VerticalAlignment = VerticalAlignment.Center,
        MouseFilter = MouseFilterEnum.Ignore,
        LabelSettings = new LabelSettings { Font = Font, FontSize = FontSize, FontColor = color, OutlineSize = 3, OutlineColor = Colors.Black },
    };
}
