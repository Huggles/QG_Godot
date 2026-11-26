using Godot;
using System;
using System.Collections.Generic;

/// <summary>
/// Plain data, not a GodotObject: one is made per unit on every tag pass (bot forks included), from parallel
/// threads, and a Godot object is never collected — they leaked about a million per game.
/// </summary>
public sealed class AttackOption
{
    public int AttackingUnit;
    public Faction Faction;
    public List<int> AttackableUnits = new List<int>();
    public List<int> AttackableCountries = new List<int>();

    public AttackOption(int attackingUnit)
    {
        this.AttackingUnit = attackingUnit;
    }

    /// <summary>What the unit could battle from where it stands on <paramref name="board"/>: enemy units not immune, and empty neighbours.</summary>
    public static AttackOption CalculateAttackOptions(int unitId, BoardState board)
    {
        AttackOption attackOption = new AttackOption(unitId);
        attackOption.Faction = UnitState.ForId(unitId).Faction;
        CollectTargets(unitId, board, attackOption.AttackableUnits, attackOption.AttackableCountries);
        return attackOption;
    }

    /// <summary>The same targets added to the caller's collections, in the same order: for a tag pass that needs no option object.</summary>
    public static void CollectTargets(int unitId, BoardState board, ICollection<int> units, ICollection<int> countries)
    {
        UnitState unitState = UnitState.ForId(unitId);
        FactionTeam enemyTeam = StaticGameData.OpponentFactionTeamForFaction(unitState.Faction);
        CountryState from = CountryState.ForId(board.CountryOf(unitState));
        IReadOnlyList<int> adjacent = board.AdjacentIdsToRead(unitState.Faction, from);
        for (int i = 0; i < adjacent.Count; i++)
        {
            CountryState countryState = CountryState.ForId(adjacent[i]);
            FactionTeam occupying = board.OccupyingTeam(countryState);
            if (occupying == enemyTeam)
            {
                foreach (int targetUnitId in board.UnitsIn(countryState).Values)
                    if (board.ImmuneForTurn(UnitState.ForId(targetUnitId)) == false)
                        units.Add(targetUnitId);
            }
            if (occupying == FactionTeam.NONE)
                countries.Add(countryState.Id);
        }
    }
}
