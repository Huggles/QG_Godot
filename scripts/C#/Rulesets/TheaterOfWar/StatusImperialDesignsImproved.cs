using System.Collections.Generic;
using System.Linq;

/// <summary>Improved Theater of War: Imperial Designs without its cap, +1 VP for each of Iwo Jima and the Philippines held.</summary>
public partial class StatusImperialDesignsImproved : StatusImperialDesigns
{
    private static readonly List<Country> scoringCountries = [Country.IwoJima, Country.Philippines];

    public override VPEntry AddVictoryPoints(BoardState board)
    {
        string reason = $"{FactionState.ForEnum(Faction).FactionData.FactionAdjactiveLabel} army in {CountryState.ForEnum(scoringCountries[0]).Label} or {CountryState.ForEnum(scoringCountries[1]).Label}";
        // One army per held space, so a space with two Japanese pieces still scores once.
        List<UnitState> perSpace = board.ActiveUnits(Faction)
            .Where(unit => scoringCountries.Contains(board.CountryStateOf(unit).Country))
            .GroupBy(unit => board.CountryStateOf(unit).Id)
            .Select(group => group.First())
            .ToList();
        return perSpace.Count == 0 ? new VPEntry(0, reason) : VPEntry.ForUnits(perSpace, 1, reason);
    }
}
