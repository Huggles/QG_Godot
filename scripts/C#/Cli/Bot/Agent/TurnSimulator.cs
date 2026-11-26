using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Search phase 2: the automatic steps of a turn played on a fork, so an imagined game can run turn
/// after turn. Each step applies the events the live step would, in the same order, decided by the same
/// <see cref="StepRules"/>: the step change, then supply removals, scoring, the discard, the draw, and the
/// move to the next turn or the end of the game. <c>turn_check=true</c> (<see cref="TurnCheck"/>) proves it
/// against live games.
///
/// Step mutators run where the live runner runs them, those a fork can play (<see cref="IForkableStepMutator"/>:
/// Rosie the Riveter, a recycle after a step); scenario ones are skipped. Not simulated: the reaction windows
/// the steps open, and the Total War Air step, whose choices are a player's. A draw takes the fork's deck in its order, so
/// a bot's imagined world must shuffle the decks it cannot see, its own included.
/// </summary>
public static class TurnSimulator
{
    /// <summary>
    /// The choices a player makes inside the automatic steps: the cards discarded, the cards a step mutator takes,
    /// and where each stranded Air Force repositions, in order (the first space it may go to when none is given).
    /// </summary>
    public sealed record StepChoices(IReadOnlyList<int> Discards, IReadOnlyList<int> Picked, IReadOnlyList<int> Destinations)
    {
        public static readonly StepChoices None = new(System.Array.Empty<int>(), System.Array.Empty<int>(), System.Array.Empty<int>());
    }

    /// <summary>
    /// Runs <paramref name="step"/> for <paramref name="faction"/> on <paramref name="board"/>, a fork, with the
    /// player's <paramref name="choices"/>. Every event made is added to <paramref name="built"/> for the caller to
    /// release, and to <paramref name="applied"/> when given. False when the fork refuses an event or the step is one
    /// it cannot play.
    /// </summary>
    public static bool RunStep(BoardState board, TurnStep step, Faction faction, StepChoices choices,
                               List<StepOption> built, List<ChangeEvent> applied = null, bool cardTags = false)
    {
        Run run = new(board, faction, choices ?? StepChoices.None, built, applied, cardTags);
        switch (step)
        {
            case TurnStep.START:
            case TurnStep.PLAY_CARD:
                // The step change only: what is played in it is a choice, the caller's to project.
                return run.Apply(new ChangeStepChangeEvent(step));

            case TurnStep.END:
                // The game-end check is GameEndReason's: a turn that ends the game moves nowhere.
                return run.Apply(new ChangeRoundChangeEvent(board.GameTurn + 1));

            case TurnStep.VICTORY_POINT when StepRules.SkipsVictoryStep(board, faction):
                // Skipped whole: no step opens, so no mutator runs either.
                return true;

            case TurnStep.SUPPLY:
            case TurnStep.VICTORY_POINT:
            case TurnStep.DISCARD:
            case TurnStep.DRAW:
                return run.Apply(new ChangeStepChangeEvent(step))
                       && run.Mutators(step, MutatorTiming.BEFORE)
                       && Body(run, step)
                       && run.Mutators(step, MutatorTiming.AFTER);

            default:
                return false;
        }
    }

    /// <summary>What the step itself does, between its BEFORE and AFTER mutators.</summary>
    private static bool Body(Run run, TurnStep step)
    {
        BoardState board = run.Board;
        Faction faction = run.Faction;
        switch (step)
        {
            case TurnStep.SUPPLY:
                foreach (Faction checkedFaction in StepRules.SupplyFactions(faction))
                    foreach (int unitId in StepRules.SupplyRemovals(board, checkedFaction))
                    {
                        UnitState unit = UnitState.ForId(unitId);
                        if (!StepRules.IsSupplyRemoval(board, unit)) continue;
                        if (!run.Apply(new RemoveUnitChangeEvent(unit.Faction, unitId, UnitRemovalReason.SUPPLY, board))) return false;
                    }
                return true;

            case TurnStep.VICTORY_POINT:
                VPTurnSummary own = new(board.GameTurn, faction);
                StepRules.AddVictoryPoints(board, faction, own);
                if (!run.Apply(new ScorePointsChangeEvent(own))) return false;
                foreach (Faction minor in StaticGameData.MinorsOf(faction))
                {
                    if (!StepRules.MinorScores(board, minor)) continue;
                    VPTurnSummary summary = new(board.GameTurn, minor);
                    StepRules.AddVictoryPoints(board, minor, summary);
                    if (!run.Apply(new ScorePointsChangeEvent(summary))) return false;
                }
                return true;

            case TurnStep.DISCARD:
                IReadOnlyList<int> discards = run.Choices.Discards;
                bool discarded = discards.Count > 0 && board.ForFaction(faction).Hand.Count > 0;
                if (discarded && !run.Apply(new DiscardHandCardsChangeEvent(faction, faction, discards.OrderBy(id => id).ToList()) { IsDiscardStep = true }))
                    return false;
                // Total War: discarding nothing, an empty hand included, costs the country VP.
                int penalty = GameOptions.Rules.DiscardNothingPenaltyVP;
                if (penalty > 0 && !discarded)
                    return run.Apply(new ScorePointsChangeEvent(new VPEntry(-penalty, "Discarded nothing in the Discard step"), faction));
                return true;

            case TurnStep.DRAW:
                int cards = StepRules.CardsToDraw(board, faction);
                return cards <= 0 || run.Apply(new DrawCardsChangeEvent(Faction.NONE, faction, cards));

            default:
                return false;
        }
    }

    /// <summary>One step in progress on a fork: what it applies, and where the events it makes are kept.</summary>
    private sealed record Run(BoardState Board, Faction Faction, StepChoices Choices, List<StepOption> Built,
                              List<ChangeEvent> Applied, bool CardTags)
    {
        private int _destinations;

        public bool Apply(ChangeEvent change)
        {
            Built.Add(new StepOption(null, change));
            return ApplyKept(change);
        }

        private bool ApplyKept(ChangeEvent change)
        {
            if (!Board.Apply(change, GameSituation.NewTurnOn(Board), CardTags)) return false;
            Applied?.Add(change);
            return change is not RemoveUnitChangeEvent removal || Reposition(removal);
        }

        /// <summary>An Army or Navy removed may strand its Air Force: it moves on, or is lost (AirForces.RepositionStranded).</summary>
        private bool Reposition(RemoveUnitChangeEvent removal)
        {
            UnitState unit = UnitState.ForId(removal.UnitId);
            if (unit.IsAirForce || AirForces.Stranded(Board, unit.Faction, removal.CountryId) is not var (airForce, targets)) return true;
            if (targets.Count == 0)
                return Apply(new RemoveUnitChangeEvent(unit.Faction, airForce, UnitRemovalReason.REPOSITION_LOST, Board) { IsTrigger = false, RegisterInPool = false });
            int chosen = _destinations < Choices.Destinations.Count ? Choices.Destinations[_destinations++] : -1;
            int destination = targets.Contains(chosen) ? chosen : targets[0];
            return Apply(new MoveAirForceChangeEvent(unit.Faction, airForce, destination, AirForceMoveReason.REPOSITION, Board) { IsTrigger = false, RegisterInPool = false });
        }

        /// <summary>
        /// The mutators due at <paramref name="timing"/> of <paramref name="step"/>, in the live runner's order
        /// (by Order, then registration), those a fork can play. One that cannot be played is skipped.
        /// </summary>
        public bool Mutators(TurnStep step, MutatorTiming timing)
        {
            // Retired first, as the live runner does at every window, ignored or not.
            foreach (IStepMutator expired in Board.RegisteredModifiers<IStepMutator>().Where(m => m.IsExpired).ToList())
                Board.UnregisterModifier(expired);

            List<IForkableStepMutator> due = Board.Modifiers<IStepMutator>()
                .Where(m => m.Step == step && m.Timing == timing)
                .OrderBy(m => m.Order)
                .OfType<IForkableStepMutator>()
                .Where(m => m.ShouldRunOn(Board, Faction))
                .ToList();
            foreach (IForkableStepMutator mutator in due)
            {
                // Kept before any applies: a refusal part-way must not leave the rest unreleased.
                List<ChangeEvent> events = mutator.EventsOn(Board, Faction, Choices.Picked);
                foreach (ChangeEvent change in events) Built.Add(new StepOption(null, change));
                foreach (ChangeEvent change in events)
                    if (!ApplyKept(change)) return false;
            }
            return true;
        }
    }

    /// <summary>Why the game is over once the turn on <paramref name="board"/> ends, or null when it goes on to the next.</summary>
    public static string GameEndReason(BoardState board)
    {
        GameFlow flow = GameFlow.Instance;
        return flow == null ? null : StepRules.GameEndReason(board, flow.MaxRound);
    }
}
