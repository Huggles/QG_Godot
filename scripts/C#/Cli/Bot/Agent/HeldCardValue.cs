using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

/// <summary>
/// What each card in a faction's hand is worth kept for its next <see cref="Turns"/> own turns in this game, by its outcome
/// there: in sampled futures (<see cref="PimcSearch.Deal"/>, every faction, ours included, taking one cheap play a turn) the
/// card is played at the start of each of those turns and the board after it valued against playing nothing; its worth in
/// a world is its best turn. A Land Battle with no target now but one next turn is worth that battle; Theater Shift, worth
/// nothing until the pieces it moves are built, is worth its play once they are.
///
/// A Status or Response card is worth one firing instead (Amphibious Landings once a US Navy stands by a space to battle):
/// put down, then the hand's best card played with it against without. A later turn counts its income only for the
/// rounds left by then and <see cref="Decay"/> less a turn, being less sure. One card is played a turn, so in each world a
/// second copy of a card counts half, a third a third. Cached while the board stands still.
/// <c>bot_held_value=all|none|AXIS|ALLIES</c>, all by default.
/// </summary>
public static class HeldCardValue
{
    /// <summary>Own turns a hand card is looked at (<c>bot_held_turns</c>, 6; about 0.5-1 s a hand); 1 is the next turn only.</summary>
    public static int Turns => Math.Max(CliArgs.GetInt("bot_held_turns", 6), 1);

    /// <summary>What a turn further off counts for against the one before (<c>bot_held_decay</c>, 0.8).</summary>
    public static double Decay => CliArgs.GetDouble("bot_held_decay", 0.8);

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

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Dictionary<int, double> values = Measure(faction, own.Hand.ToList());
        Cache[faction] = (stamp, values);
        if (CliArgs.Verbose)
            DebugUtilities.PrintPeer($"HELD {faction} ({Turns} turns, {clock.ElapsedMilliseconds} ms): " + string.Join(", ", own.Hand.Select(id => $"{CardState.ForId(id).CardName}={values.GetValueOrDefault(id):0.##}")));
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

    /// <summary>World <paramref name="w"/>: each hand card's best weighted gain over our next turns; null if the first is never reached.</summary>
    private static double[] World(int w, int seed, List<int> hand, Faction faction, List<StepOption> built)
    {
        Random rng = new(unchecked(seed * 31 + w));
        BoardState board = ToNextTurn(PimcSearch.Deal(faction, new Random(unchecked(seed + w * 7919))), faction, rng, built);
        if (board == null) return null;

        double[] best = new double[hand.Count];
        int turns = Turns;
        for (int t = 0; board != null; t++)
        {
            double weight = Math.Pow(Decay, t);
            Dictionary<int, (double Gain, BoardState After)> gains = Gains(board, faction, Math.Max(ProjectionValuer.Horizon - t, 1), built);
            Dictionary<string, int> copies = new();
            for (int i = 0; i < hand.Count; i++)
                if (gains.TryGetValue(hand[i], out var played))
                {
                    int copy = copies[CardState.ForId(hand[i]).CardName] = copies.GetValueOrDefault(CardState.ForId(hand[i]).CardName) + 1;
                    best[i] = Math.Max(best[i], weight * Math.Max(played.Gain, 0) / copy);
                }
            if (t + 1 >= turns) break;
            // Our own turn goes by with its best play, so the faction builds up as it would (a Navy before Amphibious Landings
            // fires); with none worth anything, a cheap one. A measured card played is spent for the later turns.
            var top = gains.Values.OrderByDescending(g => g.Gain).FirstOrDefault();
            BoardState next = top.After != null && top.Gain > 0 ? top.After : PimcSearch.Reply(board, faction, rng, built);
            board = ToNextTurn(next, faction, rng, built);
        }
        return best;
    }

    /// <summary>Each card in the faction's hand on <paramref name="board"/> played at the start of that turn: its gain, and the board after it.</summary>
    private static Dictionary<int, (double Gain, BoardState After)> Gains(BoardState board, Faction faction, int horizon, List<StepOption> built)
    {
        GameSituation turn = GameSituation.NewTurnOn(board);
        double pass = ProjectionValuer.Value(board, faction, horizon);
        Dictionary<int, (double, BoardState)> gains = new();
        Dictionary<string, double> without = new();
        foreach (int id in board.ForFaction(faction).Hand.Distinct().ToList())
        {
            CardState card = CardState.ForId(id);
            if (card?.CardLogic == null) continue;
            GameSituation after = ProjectionValuer.ProjectCard(id, turn.WithBoard(board.Fork()), faction, true, built);
            if (after == null) continue;
            bool table = card.CardLogic.IsStatus || card.CardLogic.IsResponse;
            // Played from hand it is spent, as every play spends a card: added back, so the gain is the play's own.
            double gain = table ? Firing(card.Id, after.Board, board, faction, horizon, without, built)
                : ProjectionValuer.Value(after.Board, faction, horizon) + ProjectionValuer.CardWorth(faction) - pass;
            gains[id] = (gain, after.Board);
        }
        return gains;
    }

    /// <summary>
    /// What a Status or Response card on the table (<paramref name="with"/>) adds to the best other hand card played next, against
    /// that card played without it (<paramref name="without"/>, cached per card name in <paramref name="plain"/>): one firing.
    /// Its income counts over half the rounds, as a firing comes on average halfway through them (DelayedCardValue).
    /// </summary>
    private static double Firing(int tableId, BoardState with, BoardState without, Faction faction, int horizon,
                                 Dictionary<string, double> plain, List<StepOption> built)
    {
        int half = Math.Max(horizon / 2, 1);
        double standWith = ProjectionValuer.Value(with, faction, half), standWithout = ProjectionValuer.Value(without, faction, half);
        double best = 0;
        foreach (CardState other in CardState.ForIds(without.ForFaction(faction).Hand.Where(id => id != tableId).ToList())
                     .Where(c => c.CardLogic != null && !c.CardLogic.IsStatus && !c.CardLogic.IsResponse)
                     .GroupBy(c => c.CardName).Select(g => g.First()))
        {
            if (!plain.TryGetValue(other.CardName, out double alone))
            {
                GameSituation b = ProjectionValuer.ProjectCard(other.Id, GameSituation.NewTurnOn(without.Fork()), faction, true, built);
                plain[other.CardName] = alone = b == null ? double.NaN : ProjectionValuer.Value(b.Board, faction, half) - standWithout;
            }
            if (double.IsNaN(alone)) continue;
            GameSituation a = ProjectionValuer.ProjectCard(other.Id, GameSituation.NewTurnOn(with.Fork()), faction, true, built);
            if (a == null) continue;
            best = Math.Max(best, ProjectionValuer.Value(a.Board, faction, half) - standWith - alone);
        }
        return best;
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
