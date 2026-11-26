using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// What each automatic turn step does, as questions to a board. The live step handlers ask them of
/// <see cref="BoardState.Live"/>; the bot's turn simulator asks them of a fork. One definition, so an
/// imagined turn cannot drift from a real one. Prompts, animations, reactions and saves stay with the
/// handlers: none of them changes what a step does to the board.
/// </summary>
public static class StepRules
{
    // ── Supply ──────────────────────────────────────────────────────────────

    /// <summary>The factions whose units go in <paramref name="faction"/>'s Supply step: itself, then the minor factions it acts for.</summary>
    public static IEnumerable<Faction> SupplyFactions(Faction faction) => StaticGameData.MinorsOf(faction).Prepend(faction);

    /// <summary>
    /// <paramref name="faction"/>'s units its Supply step removes from <paramref name="board"/>: out of supply,
    /// and not protected this turn. Tags must be current.
    /// </summary>
    public static List<int> SupplyRemovals(BoardState board, Faction faction) =>
        board.ActiveUnitIds(faction).Where(id => IsSupplyRemoval(board, UnitState.ForId(id))).ToList();

    /// <summary>Whether <paramref name="unit"/> still goes: asked again per unit, as a reaction to an earlier removal may have saved it.</summary>
    public static bool IsSupplyRemoval(BoardState board, UnitState unit) =>
        board.IsDeployed(unit) && !board.InSupply(unit) && !board.ImmuneForTurn(unit);

    // ── Victory ─────────────────────────────────────────────────────────────

    /// <summary>Whether <paramref name="faction"/>'s Victory step is skipped whole: an enemy Army holds its Home space.</summary>
    public static bool SkipsVictoryStep(BoardState board, Faction faction) => board.IsHomeSpaceHeldByEnemy(faction);

    /// <summary>
    /// What <paramref name="scoring"/> scores in a Victory step on <paramref name="board"/>, added to
    /// <paramref name="summary"/>: each Supply space it occupies, then its Status cards' points.
    /// </summary>
    public static void AddVictoryPoints(BoardState board, Faction scoring, VPTurnSummary summary)
    {
        foreach (CountryState cs in CountryState.ForIds(board.OccupiedCountryIds(scoring)))
        {
            // A Supply space for this faction: a card may add one (Kuibyshev) or deny one (Scorched Earth).
            if (!board.IsSupplySpace(cs, scoring)) continue;
            int score = Math.Max(3 - board.UnitsIn(cs).Keys.Count, 1);
            summary.AddScore(VPEntry.ForCountry(score, $"supply star on {cs.StaticCountryData.Label}", cs.Id));
        }
        foreach (IVPModifier modifier in board.Modifiers<IVPModifier>().Where(m => m.Faction == scoring))
            summary.AddScore(modifier.AddVictoryPoints(board));
    }

    /// <summary>
    /// Whether minor faction <paramref name="minor"/> scores in its patron's Victory step: not with no
    /// pieces left, which would only add an empty line, nor with an enemy Army on its own Home space.
    /// </summary>
    public static bool MinorScores(BoardState board, Faction minor) =>
        board.ActiveUnitIds(minor).Count > 0 && !board.IsHomeSpaceHeldByEnemy(minor);

    // ── Discard and draw ────────────────────────────────────────────────────

    /// <summary>How many cards <paramref name="faction"/> must discard in its Discard step: those over the hand size.</summary>
    public static int RequiredDiscards(BoardState board, Faction faction) =>
        Math.Max(board.ForFaction(faction).Hand.Count - StaticGameData.HandSize, 0);

    /// <summary>How many cards <paramref name="faction"/> draws in its Draw step: back up to the hand size.</summary>
    public static int CardsToDraw(BoardState board, Faction faction) =>
        Math.Max(StaticGameData.HandSize - board.ForFaction(faction).Hand.Count, 0);

    // ── End of turn ─────────────────────────────────────────────────────────

    /// <summary>
    /// Why the game ends once the turn just finished on <paramref name="board"/> is over, or null when it
    /// goes on. Only after the United States, the last faction of each round: a 30-point lead, or the
    /// last round played.
    /// </summary>
    public static string GameEndReason(BoardState board, int maxRound)
    {
        if (board.CurrentFaction != Faction.UNITED_STATES) return null;
        int axis = TeamScore(board, FactionTeam.AXIS), allies = TeamScore(board, FactionTeam.ALLIES);
        if (Math.Abs(axis - allies) >= GameFlow.DecisiveLead) return "30-point lead";
        if (StaticGameData.RoundForTurn(board.GameTurn) >= maxRound) return $"Round {maxRound} reached";
        return null;
    }

    /// <summary>A team's score on <paramref name="board"/>: its board factions', minor factions included.</summary>
    public static int TeamScore(BoardState board, FactionTeam team) =>
        StaticGameData.BoardFactionsForTeam(team)
            .Where(faction => FactionState.ForEnum(faction) != null)
            .Sum(faction => board.ForFaction(faction).Score);
}
