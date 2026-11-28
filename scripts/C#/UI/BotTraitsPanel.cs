using Godot;
using System;
using System.Linq;

/// <summary>
/// Debug panel for the bots' traits (<see cref="BotTraits"/>): one 1-5 box per trait and faction, and each faction's Focus
/// enemy, changed live while a game runs. Opened from the debug overlay; never offered in a production build. Built in C#
/// like <see cref="DebugOverlay"/>.
/// </summary>
public partial class BotTraitsPanel : PanelContainer
{
    private static readonly Faction[] Factions = StaticGameData.PlayableFactions.ToArray();

    public override void _Ready()
    {
        ZIndex = 99;
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.05f, 0.05f, 0.9f),
            BorderColor = new Color(0.35f, 0.35f, 0.35f, 1f),
            BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6, CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
        };
        AddThemeStyleboxOverride("panel", style);

        var margin = new MarginContainer();
        foreach (string side in new[] { "left", "right", "top", "bottom" }) margin.AddThemeConstantOverride($"margin_{side}", 8);
        AddChild(margin);

        var vbox = new VBoxContainer();
        margin.AddChild(vbox);
        vbox.AddChild(Small("── Bot traits (1-5, 3 neutral) ──", new Color(0.7f, 0.85f, 1f)));

        var grid = new GridContainer { Columns = Factions.Length + 1 };
        grid.AddThemeConstantOverride("h_separation", 6);
        vbox.AddChild(grid);

        grid.AddChild(Small(""));
        foreach (Faction faction in Factions) grid.AddChild(Small(Short(faction), new Color(0.7f, 0.85f, 1f)));

        foreach (BotTrait trait in Enum.GetValues<BotTrait>())
        {
            grid.AddChild(Small(trait.ToString()));
            foreach (Faction faction in Factions) grid.AddChild(TraitBox(faction, trait));
        }

        grid.AddChild(Small("Focus enemy"));
        foreach (Faction faction in Factions) grid.AddChild(FocusPicker(faction));
    }

    /// <summary>A 1-5 box writing straight into the faction's trait.</summary>
    private static SpinBox TraitBox(Faction faction, BotTrait trait)
    {
        var box = new SpinBox { MinValue = BotTraits.Min, MaxValue = BotTraits.Max, Step = 1, Value = BotTraits.Get(faction, trait) };
        box.AddThemeFontSizeOverride("font_size", 11);
        box.ValueChanged += value => BotTraits.Set(faction, trait, (int)value);
        return box;
    }

    /// <summary>A pick of the faction's enemies for Focus.</summary>
    private static OptionButton FocusPicker(Faction faction)
    {
        var picker = new OptionButton();
        picker.AddThemeFontSizeOverride("font_size", 11);
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        Faction[] enemies = Factions.Where(f => StaticGameData.FactionTeamForFaction(f) != team).ToArray();
        foreach (Faction enemy in enemies) picker.AddItem(Short(enemy));
        picker.Selected = Math.Max(Array.IndexOf(enemies, BotTraits.FocusEnemy(faction)), 0);
        picker.ItemSelected += index => BotTraits.SetFocusEnemy(faction, enemies[index]);
        return picker;
    }

    private static string Short(Faction faction) => faction switch
    {
        Faction.UNITED_KINGDOM => "UK",
        Faction.UNITED_STATES => "US",
        _ => faction.ToString()[..3],
    };

    private static Label Small(string text, Color? color = null)
    {
        var label = new Label { Text = text };
        label.AddThemeFontSizeOverride("font_size", 11);
        label.AddThemeColorOverride("font_color", color ?? new Color(0.9f, 0.9f, 0.9f));
        return label;
    }
}
