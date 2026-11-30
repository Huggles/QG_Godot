using Godot;
using System;
using System.Linq;

/// <summary>
/// The persona and agenda of a faction an AI plays (<see cref="BotPersonas"/>) and its traits (<see cref="BotTraits"/>), hung
/// under its pennant: a 1-5 slider per trait with the board's step beside it, and its
/// Focus enemy, changed live while a game runs. <see cref="FactionInfoRow"/> fades it in as the tail slides out. Never
/// made in a production build. Built in C#, in the pennant's white-on-black ink.
/// </summary>
public partial class BotTraitsView : PanelContainer
{
    private static readonly FontVariation Font = GD.Load<FontVariation>("res://scenes/menu/theme/MenuFontBodyBold.tres");
    private const int FontSize = 11;
    /// <summary>The faction whose traits this shows; set before it enters the tree.</summary>
    public Faction Faction;

    private Label _persona;
    private readonly System.Collections.Generic.Dictionary<BotTrait, Label> _values = new();
    private OptionButton _focus;
    private Faction[] _enemies;
    private double _refresh;

    public override void _Ready()
    {
        Name = "BotTraitsView";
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
        rows.AddChild(Text("AI traits  (1-5, 3 neutral; board step in brackets)", new Color(0.961f, 0.851f, 0.541f)));
        _persona = Text(PersonaText(), Colors.White);
        _persona.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _persona.CustomMinimumSize = new Vector2(330, 0);
        rows.AddChild(_persona);

        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 14);
        grid.AddThemeConstantOverride("v_separation", 1);
        rows.AddChild(grid);
        foreach (BotTrait trait in Enum.GetValues<BotTrait>()) grid.AddChild(TraitCell(trait));
        grid.AddChild(FocusCell());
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

    /// <summary>Twice a second: the persona and agenda, each trait's board step and the Focus enemy, which the game moves on its own.</summary>
    public override void _Process(double delta)
    {
        if ((_refresh += delta) < 0.5) return;
        _refresh = 0;
        _persona.Text = PersonaText();
        foreach ((BotTrait trait, Label value) in _values) value.Text = ValueText(trait);
        int focus = Array.IndexOf(_enemies, BotTraits.FocusEnemy(Faction));
        if (focus >= 0 && _focus.Selected != focus) _focus.Selected = focus;
    }

    private string PersonaText() => BotPersonas.For(Faction) is { } state
        ? $"Persona {state.Persona.Name}, agenda {state.Agenda?.Name ?? "-"}" + (state.Agenda?.Description is { Length: > 0 } d ? $": {d}" : "")
        : "No persona";

    /// <summary>"4", or "4 (+1)" while the board steps it.</summary>
    private string ValueText(BotTrait trait)
    {
        int step = BotTraits.Situation(Faction, trait);
        return BotTraits.Get(Faction, trait) + (step != 0 ? $" ({step:+0;-0})" : "");
    }

    public override void _ExitTree()
    {
        // A view freed while one of its buttons is hovered must not leave the numbers on the map.
        MapValueOverlay.Hide();
    }

    /// <summary>One trait: its name, a 1-5 slider writing straight into the faction's trait, and the value.</summary>
    private Control TraitCell(BotTrait trait)
    {
        var cell = new HBoxContainer();
        cell.AddThemeConstantOverride("separation", 4);
        cell.AddChild(Text(Words(trait), Colors.White, 92));
        var value = Text(ValueText(trait), Colors.White, 34);
        _values[trait] = value;
        var slider = new HSlider
        {
            MinValue = BotTraits.Min, MaxValue = BotTraits.Max, Step = 1, TickCount = BotTraits.Max, TicksOnBorders = true,
            Value = BotTraits.Get(Faction, trait), CustomMinimumSize = new Vector2(64, 14), SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        slider.ValueChanged += v =>
        {
            BotTraits.Set(Faction, trait, (int)v);
            value.Text = ValueText(trait);
        };
        cell.AddChild(slider);
        cell.AddChild(value);
        return cell;
    }

    /// <summary>The Focus enemy: a pick of this faction's enemies.</summary>
    private Control FocusCell()
    {
        var cell = new HBoxContainer();
        cell.AddThemeConstantOverride("separation", 4);
        cell.AddChild(Text("Focus on", Colors.White, 92));
        var picker = new OptionButton { CustomMinimumSize = new Vector2(78, 0), FitToLongestItem = false };
        picker.AddThemeFontOverride("font", Font);
        picker.AddThemeFontSizeOverride("font_size", FontSize);
        FactionTeam team = StaticGameData.FactionTeamForFaction(Faction);
        Faction[] enemies = _enemies = StaticGameData.PlayableFactions.Where(f => StaticGameData.FactionTeamForFaction(f) != team).ToArray();
        _focus = picker;
        foreach (Faction enemy in enemies) picker.AddItem(enemy.Label());
        picker.Selected = Math.Max(Array.IndexOf(enemies, BotTraits.FocusEnemy(Faction)), 0);
        picker.ItemSelected += index => BotTraits.SetFocusEnemy(Faction, enemies[index]);
        cell.AddChild(picker);
        return cell;
    }

    /// <summary>"EconomicWarfare" as "Economic warfare".</summary>
    private static string Words(BotTrait trait)
    {
        string name = trait.ToString();
        return name[0] + string.Concat(name.Skip(1).Select(c => char.IsUpper(c) ? " " + char.ToLowerInvariant(c) : c.ToString()));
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
