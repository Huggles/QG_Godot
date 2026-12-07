using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

/// <summary>
/// Plans of our own cards (user, 2026-12-02, "option 3"): every order of the cards in hand over <see cref="Turns"/> own
/// turns, every other faction idle between them, so a plan that needs three turns (Blitzkrieg, Build Army, Land Battle) is
/// seen at all. Cheap: no enemy is played. The best few first cards then go to <see cref="IsmctsSearch"/>, which follows
/// each one's plan on our later turns against searched enemy replies. <c>bot_own_plans=all|none</c>, all by default.
/// </summary>
public static class OwnPlans
{
    /// <summary>Own turns a plan spans, the play now included (<c>bot_plan_turns</c>, 3).</summary>
    public static int Turns => Math.Max(CliArgs.GetInt("bot_plan_turns", 3), 1);

    /// <summary>First cards whose plans go on to the enemy search (<c>bot_plan_keep</c>, 3).</summary>
    public static int Keep => Math.Max(CliArgs.GetInt("bot_plan_keep", 3), 1);

    public static bool Applies(Faction faction) => BotSides.Includes("bot_own_plans", "all", faction);

    /// <summary>A plan: the card played now, the cards for our later turns (<see cref="IsmctsSearch.Pass"/> for a pass), its value.</summary>
    public sealed record Plan(int First, List<int> Later, double Value);

    /// <summary>The best plan starting with each of <paramref name="firstCards"/>, best first; a card no plan can start with is left out.</summary>
    public static List<Plan> Best(IReadOnlyList<int> firstCards, Faction faction)
    {
        Stopwatch clock = Stopwatch.StartNew();
        foreach (Faction each in StaticGameData.PlayableFactions)
            if (FactionState.ForEnum(each) != null) ProjectionValuer.CardWorth(each);
        IReadOnlyDictionary<int, double> prices = ProjectionValuer.HandPrices(faction);
        PimcSearch.NotePutBacks(faction);
        HashSet<int> hand = BoardState.Live.ForFaction(faction).Hand.ToHashSet();
        // One deal of what we cannot see: idle factions never play, so only our own draws depend on it.
        BoardState dealt = PimcSearch.Deal(faction, new Random(PimcSearch.Seed(faction)));

        Plan[] plans = new Plan[firstCards.Count];
        List<StepOption>[] built = firstCards.Select(_ => new List<StepOption>()).ToArray();
        try
        {
            void Plan(int i)
            {
                BoardState board = dealt.Fork();
                bool fromHand = board.ForFaction(faction).Hand.Contains(firstCards[i]);
                board = IsmctsSearch.Act(board, GameSituation.Live.WithBoard(board), faction, firstCards[i], built[i]);
                if (!PimcSearch.FinishTurn(board, faction, built[i], out bool over)) return;
                HashSet<int> played = fromHand ? new HashSet<int> { firstCards[i] } : new HashSet<int>();
                (double value, List<int> later) = Continue(board, faction, Turns - 1, over, played, hand, prices, built[i]);
                plans[i] = new Plan(firstCards[i], later, value);
            }
            if (PimcSearch.Threads <= 1) for (int i = 0; i < firstCards.Count; i++) Plan(i);
            else
            {
                try { Parallel.For(0, firstCards.Count, new ParallelOptions { MaxDegreeOfParallelism = PimcSearch.Threads }, Plan); }
                catch (AggregateException e) { ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw(); }
            }
        }
        finally
        {
            foreach (List<StepOption> list in built) StepChoice.Release(list);
        }

        List<Plan> best = plans.Where(p => p != null).OrderByDescending(p => p.Value).ToList();
        if (CliArgs.Verbose)
            DebugUtilities.PrintAi($"PLANS {faction} {Turns} turns in {clock.ElapsedMilliseconds} ms: " + string.Join("; ", best.Select(p =>
                string.Join(" > ", p.Later.Prepend(p.First).Select(Name)) + $" = {p.Value:0.##}")));
        return best;
    }

    /// <summary>The best of our next <paramref name="left"/> turns on <paramref name="board"/>, every other faction idle.</summary>
    private static (double Value, List<int> Later) Continue(BoardState board, Faction faction, int left, bool over, HashSet<int> played,
        HashSet<int> hand, IReadOnlyDictionary<int, double> prices, List<StepOption> built)
    {
        if (left == 0 || over || !ToOurTurn(board, faction, built, out over) || over)
            return (ProjectionValuer.Leaf(board, faction, over, IsmctsSearch.Horizon(board, over), ProjectionValuer.WithoutPlayed(prices, played)), new List<int>());

        // Only cards in hand now: what we draw by then is luck, and planning on it would be clairvoyance.
        board = IsmctsSearch.FreeUses(board, GameSituation.NewTurnOn(board), faction, built);
        GameSituation situation = GameSituation.NewTurnOn(board);
        (double Value, List<int> Later) best = (double.NegativeInfinity, null);
        foreach (int action in IsmctsSearch.Legal(situation, faction))
        {
            bool fromHand = action != IsmctsSearch.Pass && board.ForFaction(faction).Hand.Contains(action);
            if (fromHand && (!hand.Contains(action) || played.Contains(action))) continue;
            BoardState next = IsmctsSearch.Act(board.Fork(), situation, faction, action, built);
            if (!PimcSearch.FinishTurn(next, faction, built, out bool ended)) continue;
            HashSet<int> spent = fromHand ? new HashSet<int>(played) { action } : played;
            (double value, List<int> later) = Continue(next, faction, left - 1, ended, spent, hand, prices, built);
            if (value > best.Value) best = (value, later.Prepend(action).ToList());
        }
        return best.Later == null ? (ProjectionValuer.Value(board, faction, IsmctsSearch.Horizon(board, false), ProjectionValuer.WithoutPlayed(prices, played)), new List<int>()) : best;
    }

    /// <summary>Every other faction's turn passed with no play, in place, up to our own play step. False when the fork refuses a step.</summary>
    private static bool ToOurTurn(BoardState board, Faction faction, List<StepOption> built, out bool over)
    {
        over = false;
        for (int i = 0; i < StaticGameData.PlayableFactions.Count && board.CurrentFaction != faction; i++)
        {
            Faction actor = board.CurrentFaction;
            if (FactionState.ForEnum(actor) != null
                && (!TurnSimulator.RunStep(board, TurnStep.START, actor, TurnSimulator.StepChoices.None, built)
                    || !TurnSimulator.RunStep(board, TurnStep.PLAY_CARD, actor, TurnSimulator.StepChoices.None, built))) return false;
            if (!PimcSearch.FinishTurn(board, actor, built, out over)) return false;
            if (over) return true;
        }
        return board.CurrentFaction == faction
               && TurnSimulator.RunStep(board, TurnStep.START, faction, TurnSimulator.StepChoices.None, built)
               && TurnSimulator.RunStep(board, TurnStep.PLAY_CARD, faction, TurnSimulator.StepChoices.None, built);
    }

    private static string Name(int action) => action == IsmctsSearch.Pass ? "pass" : CardState.ForId(action).CardName;
}
