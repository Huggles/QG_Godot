using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// What each space is worth to an AI faction, printed on the map under every country's name while a button in its persona
/// view (<see cref="BotPersonaView"/>) is hovered: its fixed own map, the enemy map, or a piece's worth on the board now
/// (<see cref="SpaceMaps"/>). Green for the most, red below zero. A debug-build tool.
/// </summary>
public static class MapValueOverlay
{
    public enum Layer { Own, Enemy, Now }

    private static readonly Color High = new(0.45f, 1f, 0.45f), Low = new(1f, 0.4f, 0.4f);

    /// <summary>Prints <paramref name="layer"/> of <paramref name="faction"/>'s values on every country.</summary>
    public static void Show(Faction faction, Layer layer)
    {
        bool[] held = layer == Layer.Now ? SpaceMaps.HeldStars(StaticGameData.FactionTeamForFaction(faction), BoardState.Live) : null;
        Dictionary<CountryScene, double> values = new();
        foreach (CountryState country in CountryState.AllCountryStates)
        {
            double value = layer switch
            {
                Layer.Own => SpaceMaps.Own(faction, country.Id),
                Layer.Enemy => -SpaceMaps.Enemy(faction, country.Id),
                _ => SpaceMaps.Worth(faction, country.Id, held),
            };
            if (Scene(country) is { } scene) values[scene] = value;
        }

        double top = Math.Max(values.Values.DefaultIfEmpty(0).Max(), 0.01);
        foreach ((CountryScene scene, double value) in values)
            scene.ShowValue(value.ToString("0.00"), value < 0 ? Low : Colors.White.Lerp(High, (float)Math.Clamp(value / top, 0, 1)));
        _shown = true;
    }

    private static bool _shown;

    /// <summary>Puts every country's label back as it was; nothing when no values are shown, as when a game is torn down.</summary>
    public static void Hide()
    {
        if (!_shown) return;
        _shown = false;
        try
        {
            foreach (CountryState country in CountryState.AllCountryStates)
                if (Scene(country) is { } scene && GodotObject.IsInstanceValid(scene)) scene.ClearValue();
        }
        catch (Exception)
        {
            // The game is going away with its map: there is no label left to put back.
        }
    }

    private static CountryScene Scene(CountryState country)
    {
        try { return country.CountryScene; }
        catch (Exception) { return null; }
    }
}
