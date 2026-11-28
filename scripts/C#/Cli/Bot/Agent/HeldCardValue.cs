using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

/// <summary>
/// What each card in a faction's hand is worth kept for its next turn in this game, by its outcome there: in sampled
/// futures (<see cref="PimcSearch.Deal"/>, every faction until then taking one cheap play and its steps) the card is played
/// at the start of that turn and the board after it valued against playing nothing. A Land Battle with no target now but
/// one next turn is worth that battle; one with no target either turn is worth nothing kept.
///
/// One card is played a turn, so in each world a second copy of a card counts half, a third a third. Cached while the board
/// stands still. <c>bot_held_value=all|none|AXIS|ALLIES</c>, all by default.
/// </summary>
public static class HeldCardValue
{
    private static readonly IReadOnlyDictionary<int, double> None = new Dictionary<int, double>();
    private static readonly Dictionary<Faction, (string Stamp, Dictionary<int, double> Values)> Cache = new();

    public static bool Applies(Faction faction) => BotSides.Includes("bot_held_value", "all", faction);

    /// <summary>The next-turn worth of each card in <paramref name="faction"/>'s hand, at least 0; empty when off.</summary>
    public static IReadOnlyDictionary<int, double> Of(Faction faction)
    {
        if (!Applies(faction) || GameFlow.Instance == null) return None;
        BoardState live = BoardState.Live;
        FactionRecord own = live.ForFaction(faction);
        string stamp = $"{live.GameTurn}/{live.TurnStep}/{string.Join(",", own.Hand)}/{own.Deck.Count}";
        if (Cache.TryGetValue(faction, out var known) && known.Stamp == stamp) return known.Values;

        Dictionary<int, double> values = Measure(faction, own.Hand.ToList());
        Cache[faction] = (stamp, values);
        if (CliArgs.Verbose)
            DebugUtilities.PrintPeer($"HELD {faction}: " + string.Join(", ", own.Hand.Select(id => $"{CardState.ForId(id).CardName}={values.GetValueOrDefault(id):0.##}")));
        return values;
    }

    /// <summary>Each of <paramref name="hand"/>'s mean gain when played on the faction's next turn, over the sampled worlds.</summary>
    private static Dictionary<int, double> Measure(Faction faction, List<int> hand)
    {
        int seed = PimcSearch.Seed(faction), worlds = PimcSearch.Worlds;
        double[][] gains = new double[worlds][];
        List<StepOption>[] built = new List<StepOption>[worlds];
        for (int w = 0; w < worlds; w++) built[w] = new List<StepOption>();
        try
        {
            // Filled here, once: a cache filled on several threads would not be the same from one run to the next.
            foreach (Faction each in StaticGameData.PlayableFactions)
                if (FactionState.ForEnum(each) != null) ProjectionValuer.CardWorth(each);

            void Search(int w) => gains[w] = World(w, seed, hand, faction, built[w]);
            if (PimcSearch.Threads <= 1 || worlds == 1) for (int w = 0; w < worlds; w++) Search(w);
            else
            {
                try { Parallel.For(0, worlds, new ParallelOptions { MaxDegreeOfParallelism = PimcSearch.Threads }, Search); }
                catch (AggregateException e) { ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw(); }
            }
        }
        finally
        {
            // Here, once every world is done: freeing a Godot object while another thread makes one crashes Godot.
            foreach (List<StepOption> each in built) StepChoice.Release(each);
        }

        List<double[]> reached = gains.Where(g => g != null).ToList();
        Dictionary<int, double> values = new();
        for (int i = 0; i < hand.Count; i++)
            values[hand[i]] = reached.Count == 0 ? 0 : reached.Average(g => g[i]);
        return values;
    }

    /// <summary>World <paramref name="w"/>: each hand card's gain on our next turn, copies after the first divided by their count; null if never reached.</summary>
    private static double[] World(int w, int seed, List<int> hand, Faction faction, List<StepOption> built)
    {
        BoardState board = ToNextTurn(PimcSearch.Deal(faction, new Random(unchecked(seed + w * 7919))), faction,
                                      new Random(unchecked(seed * 31 + w)), built);
        if (board == null) return null;

        GameSituation turn = GameSituation.NewTurnOn(board);
        double pass = ProjectionValuer.Value(board, faction);
        double[] gains = new double[hand.Count];
        Dictionary<string, int> copies = new();
        for (int i = 0; i < hand.Count; i++)
        {
            CardState card = CardState.ForId(hand[i]);
            if (card == null || !board.ForFaction(faction).Hand.Contains(hand[i])) continue;
            GameSituation after = ProjectionValuer.ProjectCard(hand[i], turn.WithBoard(board.Fork()), faction, true, built);
            if (after == null) continue;
            // Played from hand it is spent, as every play spends a card: added back, so the gain is the play's own.
            double gain = ProjectionValuer.Value(after.Board, faction) + ProjectionValuer.CardWorth(faction) - pass;
            int copy = copies[card.CardName] = copies.GetValueOrDefault(card.CardName) + 1;
            gains[i] = Math.Max(gain, 0) / copy;
        }
        return gains;
    }

    /// <summary>
    /// <paramref name="board"/>, a fork, moved to the play step of <paramref name="faction"/>'s next turn: the turn in progress
    /// finished (or, before its play, played), each faction after it taking one cheap play and its steps. Null when the game
    /// ends first or the fork refuses a step.
    /// </summary>
    private static BoardState ToNextTurn(BoardState board, Faction faction, Random rng, List<StepOption> built)
    {
        TurnSimulator.StepChoices none = TurnSimulator.StepChoices.None;
        // Before the first turn (the opening discard): the game starts at turn 1, a fresh turn.
        bool fresh = board.GameTurn < 1;
        if (fresh && !TurnSimulator.RunStep(board, TurnStep.END, board.CurrentFaction, none, built)) return null;

        for (int i = 0; i <= StaticGameData.PlayableFactions.Count; i++)
        {
            Faction actor = board.CurrentFaction;
            bool beforePlay = fresh || board.TurnStep == TurnStep.START;
            if (beforePlay)
            {
                if (!TurnSimulator.RunStep(board, TurnStep.PLAY_CARD, actor, none, built)) return null;
                if (actor == faction) return board;
                if (FactionState.ForEnum(actor) != null) board = PimcSearch.Reply(board, actor, rng, built);
            }
            if (!PimcSearch.FinishTurn(board, actor, built, out bool over) || over) return null;
            if (!TurnSimulator.RunStep(board, TurnStep.START, board.CurrentFaction, none, built)) return null;
            fresh = false;
        }
        return null;
    }
}
