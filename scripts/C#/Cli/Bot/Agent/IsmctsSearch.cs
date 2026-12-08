using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

/// <summary>
/// Search phase 3, single-observer ISMCTS: a tree of card choices, ours at the root and every faction's after it, searched
/// over a fresh deal of the hidden cards each pass (<see cref="PimcSearch.Deal"/>). Below each root choice a pass walks
/// down choosing only what is legal in its deal (UCB over availability counts), adds one new choice where gradual
/// widening allows, plays on with another faction's best build or battle a turn (<see cref="BuildBattleReplies"/>; on our
/// own turns, the best of every card), and scores the board <see cref="Depth"/> turns on. Each
/// turn's steps run with <see cref="TurnSimulator"/>; a card is played with its greedy targets, a pass pays its discard.
///
/// Each faction picks for its own team: an enemy minimises our value, a teammate maximises it. Every root choice is
/// searched over the same deals and dice (a lane), as PIMC compares its cards: by different deals, the luck of the deal
/// swamped the choice. Lanes share nothing, so the number of threads never changes a pick.
/// <c>bot_ismcts=all|none|AXIS|ALLIES</c>, none by default; it replaces <see cref="PimcSearch"/> where both apply.
/// </summary>
public static class IsmctsSearch
{
    /// <summary>Passes through each root choice's subtree, per tree (<c>bot_ismcts_iterations</c>).</summary>
    public static int Iterations => Math.Max(CliArgs.GetInt("bot_ismcts_iterations", 24), 1);

    /// <summary>Trees, each its own run of deals, merged at the root (<c>bot_ismcts_trees</c>).</summary>
    public static int Trees => Math.Max(CliArgs.GetInt("bot_ismcts_trees", 2), 1);

    /// <summary>Faction turns played before a board is scored, ours first (<c>bot_ismcts_depth</c>): 7 reaches our next turn.</summary>
    public static int Depth => Math.Max(CliArgs.GetInt("bot_ismcts_depth", 7), 1);

    /// <summary>UCB exploration, in units of the spread of the values seen (<c>bot_ismcts_c</c>).</summary>
    public static double Exploration => CliArgs.GetDouble("bot_ismcts_c", 0.7);

    /// <summary>Gradual widening below the root: a node with n passes may hold 1 + w·√n choices (<c>bot_ismcts_widen</c>).</summary>
    public static double Widen => CliArgs.GetDouble("bot_ismcts_widen", 1.0);

    /// <summary>
    /// The share of a card's gain added when our own next turn sets it off in the search (<c>bot_own_trigger_share</c>, 0.05;
    /// <c>bot_own_trigger=none</c> drops it): a Response or Status we can fire ourselves is a play we control (user, 2026-12-02).
    /// </summary>
    public static double OwnTriggerShare => CliArgs.GetDouble("bot_own_trigger_share", 0.05);

    /// <summary>
    /// Past the tree, another faction plays its best Build Army, Build Navy, Land Battle or Sea Battle for its team
    /// (<c>bot_ismcts_build_battle_replies=all|none|AXIS|ALLIES</c>, all). A random card let the Soviets leave Moscow and the
    /// Ukraine undefended, so Italy's march there looked worth 25 VP (2026-12-03). With none of those cards, a random card.
    /// </summary>
    public static bool BuildBattleReplies(Faction faction) => BotSides.Includes("bot_ismcts_build_battle_replies", "all", faction);

    /// <summary>Logs every pass: each turn's move and the scored board (<c>bot_ismcts_trace=true</c>, with verbose).</summary>
    private static bool Tracing => CliArgs.Verbose && CliArgs.GetBool("bot_ismcts_trace", false);

    internal const int Pass = -1;

    /// <summary>Whether <paramref name="faction"/> searches its play with the tree right now: its own play step only.</summary>
    public static bool Applies(Faction faction)
    {
        if (!BotSides.Includes("bot_ismcts", "none", faction)) return false;
        BoardState live = BoardState.Live;
        return live.CurrentFaction == faction && live.TurnStep == TurnStep.PLAY_CARD && GameSituation.Live.ReactionDepth == 0;
    }

    /// <summary>One choice: the card played (or <see cref="Pass"/>) by <see cref="Actor"/>, and what the passes through it scored for its team.</summary>
    private sealed class Node
    {
        public readonly int Action;
        public readonly Faction Actor;
        public int Visits, Available;
        public double Total;
        public readonly List<Node> Children = new();

        public Node(int action, Faction actor) { Action = action; Actor = actor; }
    }

    /// <summary>
    /// One root choice searched in one tree: the choice played first, every faction's choices below it. A lane replays its
    /// tree's deals and dice, the same for every root choice, so their means differ by the choice and not the luck.
    /// </summary>
    private sealed class Lane
    {
        public Node Top;
        public int Seed;
        public double Low = double.PositiveInfinity, High = double.NegativeInfinity;
        public int OwnFired, Depth;
        public List<int> Later;
        public readonly List<StepOption> Built = new();
        public readonly List<string> Trace = new();
        public readonly List<double> Values = new();
        public double Spread => High > Low ? High - Low : 1;
    }

    /// <summary>
    /// Each card's mean gain over passing, merged over the trees; a card no pass could play is left out. With <paramref name="plans"/>
    /// (<see cref="OwnPlans"/>), each root choice's lane plays its plan on our later turns, deep enough to reach the last of them.
    /// </summary>
    public static Dictionary<int, double> Values(IReadOnlyList<int> cardIds, Faction faction, IReadOnlyDictionary<int, List<int>> plans = null)
    {
        Stopwatch clock = Stopwatch.StartNew();
        PimcSearch.NotePutBacks(faction);
        List<int> rootActions = cardIds.Prepend(Pass).ToList();
        // A plan of n later turns needs n more rounds of every faction, our own last turn included.
        int depth = plans == null || plans.Count == 0 ? Depth
            : Math.Max(Depth, StaticGameData.PlayableFactions.Count * plans.Values.Max(p => p.Count) + 1);
        int seed = PimcSearch.Seed(faction);
        Lane[] lanes = new Lane[Trees * rootActions.Count];
        for (int l = 0; l < lanes.Length; l++)
            lanes[l] = new Lane { Top = new Node(rootActions[l % rootActions.Count], faction), Seed = unchecked(seed * 17 + l / rootActions.Count * 104729),
                                  Later = plans?.GetValueOrDefault(rootActions[l % rootActions.Count]), Depth = depth };

        try
        {
            // Filled here, once: a cache filled on several threads would not be the same from one run to the next.
            foreach (Faction each in StaticGameData.PlayableFactions)
                if (FactionState.ForEnum(each) != null) ProjectionValuer.CardWorth(each);
            IReadOnlyDictionary<int, double> prices = ProjectionValuer.HandPrices(faction);

            // Lanes share nothing they write, so they run side by side in any order.
            void Search(int l)
            {
                for (int i = 0; i < Iterations; i++) Iterate(lanes[l], i, faction, prices);
            }
            if (PimcSearch.Threads <= 1) for (int l = 0; l < lanes.Length; l++) Search(l);
            else
            {
                try { Parallel.For(0, lanes.Length, new ParallelOptions { MaxDegreeOfParallelism = PimcSearch.Threads }, Search); }
                catch (AggregateException e) { ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw(); }
            }
        }
        finally
        {
            // Here, once every lane is done: freeing a Godot object while another thread makes one crashes Godot.
            foreach (Lane lane in lanes) StepChoice.Release(lane.Built);
        }

        Dictionary<int, (double Total, int Visits, int Fired)> merged = new();
        foreach (Lane lane in lanes)
        {
            merged.TryGetValue(lane.Top.Action, out var sum);
            merged[lane.Top.Action] = (sum.Total + lane.Top.Total, sum.Visits + lane.Top.Visits, sum.Fired + lane.OwnFired);
        }
        if (Tracing)
            for (int l = 0; l < lanes.Length; l++)
                foreach (string line in lanes[l].Trace)
                    DebugUtilities.PrintAi($"TRACE tree {l / rootActions.Count} {Name(lanes[l].Top.Action)} {line}");
        Dictionary<int, double> gains = new();
        Dictionary<int, double> fired = new();
        bool bonus = BotSides.Includes("bot_own_trigger", "all", faction);
        if (merged.TryGetValue(Pass, out var pass) && pass.Visits > 0)
            foreach (int id in cardIds)
                if (merged.TryGetValue(id, out var arm) && arm.Visits > 0)
                {
                    // A card put down now that our own next turn sets off is ours to fire: a small share of its gain on top.
                    double gain = PairedGain(lanes, rootActions, rootActions.IndexOf(id));
                    fired[id] = (double)arm.Fired / arm.Visits;
                    gains[id] = gain + (bonus ? OwnTriggerShare * Math.Max(gain, 0) * fired[id] : 0);
                }

        if (CliArgs.Verbose)
            DebugUtilities.PrintAi($"ISMCTS {faction} {Trees}x{Iterations} passes, depth {depth}{(plans != null ? " (plans)" : "")}, {cardIds.Count} cards in {clock.ElapsedMilliseconds} ms: " +
                string.Join(", ", cardIds.Select(id => $"{CardState.ForId(id).CardName}=" + (gains.TryGetValue(id, out double g) ? g.ToString("0.##") : "?")
                    + (fired.GetValueOrDefault(id) > 0 ? $" (own-fired {100 * fired[id]:0}%)" : ""))));
        return gains;
    }

    /// <summary>
    /// The gain of root choice <paramref name="index"/> over passing: each deal's score minus the pass lane's on the same deal,
    /// with the <see cref="Trim"/> share cut from each end before the mean. Each lane grows its own enemy tree, so one enemy
    /// choice flipping (the UK battling Western Europe last, past Germany's answer) swung single deals by 34 VP and made Japan's
    /// China landing look worse than waiting a turn (2026-12-03), while 42 of 48 deals gave it exactly the +2 of a round of income.
    /// </summary>
    private static double PairedGain(Lane[] lanes, List<int> rootActions, int index)
    {
        List<double> diffs = new();
        for (int t = 0; t * rootActions.Count < lanes.Length; t++)
        {
            Lane arm = lanes[t * rootActions.Count + index], pass = lanes[t * rootActions.Count];
            for (int i = 0; i < Math.Min(arm.Values.Count, pass.Values.Count); i++) diffs.Add(arm.Values[i] - pass.Values[i]);
        }
        if (diffs.Count == 0) return 0;
        diffs.Sort();
        int cut = Math.Min((int)(diffs.Count * Trim), (diffs.Count - 1) / 2);
        return diffs.Skip(cut).Take(diffs.Count - 2 * cut).Average();
    }

    /// <summary>Share of paired deal differences cut from each end of a card's gain (<c>bot_ismcts_trim</c>, 0.1; 0 is the plain mean).</summary>
    public static double Trim => Math.Clamp(CliArgs.GetDouble("bot_ismcts_trim", 0.1), 0, 0.45);

    /// <summary>
    /// Pass <paramref name="i"/> through <paramref name="lane"/>: deal, play its root choice, walk down choosing what is legal
    /// in the deal, add one new choice, play on at random to <see cref="Depth"/>, and back the score up the path.
    /// </summary>
    private static void Iterate(Lane lane, int i, Faction faction, IReadOnlyDictionary<int, double> prices)
    {
        BoardState board = PimcSearch.Deal(faction, new Random(unchecked(lane.Seed * 31 + i)));
        Random rng = new(unchecked(lane.Seed * 131 + i * 7));
        List<Node> path = new() { lane.Top };
        Node node = lane.Top;
        bool inTree = true, over = false;
        HashSet<int> ownPlayed = new();
        int ownTurns = 0;
        List<string> moves = Tracing ? new() : null;

        for (int turn = 0; turn < lane.Depth && !over; turn++)
        {
            Faction actor = board.CurrentFaction;
            if (turn > 0 && FactionState.ForEnum(actor) != null
                && (!TurnSimulator.RunStep(board, TurnStep.START, actor, TurnSimulator.StepChoices.None, lane.Built)
                    || !TurnSimulator.RunStep(board, TurnStep.PLAY_CARD, actor, TurnSimulator.StepChoices.None, lane.Built))) break;

            if (FactionState.ForEnum(actor) != null)
            {
                GameSituation situation = turn == 0 ? GameSituation.Live.WithBoard(board) : GameSituation.NewTurnOn(board);
                if (turn > 0)
                {
                    board = FreeUses(board, situation, actor, lane.Built);
                    situation = GameSituation.NewTurnOn(board);
                }
                int action;
                if (turn == 0) action = lane.Top.Action;
                else if (actor == faction && lane.Later != null && ownTurns < lane.Later.Count
                         && Legal(situation, faction).Contains(lane.Later[ownTurns]))
                {
                    // The plan's card for this turn, if the enemies left it playable; else the best we have, below.
                    inTree = false;
                    action = lane.Later[ownTurns++];
                    moves?.Add($"{Short(actor)}:{Name(action)}*");
                    BoardState before = board;
                    bool planned = action != Pass && board.ForFaction(faction).Hand.Contains(action);
                    board = Act(board.Fork(), situation, faction, action, lane.Built);
                    if (planned) ownPlayed.Add(action);
                    bool finished = PimcSearch.FinishTurn(board, faction, lane.Built, out over);
                    if (FiredOnTable(lane.Top.Action, faction, before, board)) lane.OwnFired++;
                    if (!finished) break;
                    continue;
                }
                else if (actor == faction && BotSides.Includes("bot_ismcts_own_all", "all", faction))
                {
                    // Our later turns leave the tree: every legal choice is played and the best board for us goes on.
                    inTree = false;
                    BoardState before = board;
                    if (lane.Later != null) ownTurns++;
                    (board, over, bool finished, int chose) = BestOwn(board, situation, faction, ownPlayed, prices, lane.Built);
                    moves?.Add($"{Short(actor)}:{Name(chose)}+");
                    if (FiredOnTable(lane.Top.Action, faction, before, board)) lane.OwnFired++;
                    if (!finished) break;
                    continue;
                }
                else
                {
                    List<int> legal = Legal(situation, actor);
                    if (inTree)
                    {
                        (node, bool added) = Select(lane, node, legal, actor, rng);
                        path.Add(node);
                        inTree = !added;
                        action = node.Action;
                    }
                    else if (BuildBattleReplies(faction) && legal.Any(IsBuildOrBattle))
                    {
                        (board, over, bool finished, int chose) = BestReply(board, situation, actor, faction, legal, ownPlayed, prices, lane.Built);
                        moves?.Add($"{Short(actor)}:{Name(chose)}");
                        if (!finished) break;
                        continue;
                    }
                    else action = legal.Count > 1 ? legal[1 + rng.Next(legal.Count - 1)] : Pass;
                }

                moves?.Add($"{Short(actor)}:{Name(action)}");
                bool fromHand = action != Pass && board.ForFaction(actor).Hand.Contains(action);
                board = Act(board, situation, actor, action, lane.Built);
                if (actor == faction && fromHand) ownPlayed.Add(action);
            }
            if (!PimcSearch.FinishTurn(board, actor, lane.Built, out over)) break;
        }

        double value = ProjectionValuer.Leaf(board, faction, over, Horizon(board, over), ProjectionValuer.WithoutPlayed(prices, ownPlayed));
        if (moves != null) lane.Trace.Add($"#{i} v={value:0.0} | {string.Join(" ", moves)} | {Units(board)}");
        lane.Values.Add(value);
        lane.Low = Math.Min(lane.Low, value);
        lane.High = Math.Max(lane.High, value);
        FactionTeam ours = StaticGameData.FactionTeamForFaction(faction);
        foreach (Node visited in path)
        {
            visited.Visits++;
            visited.Total += StaticGameData.FactionTeamForFaction(visited.Actor) == ours ? value : -value;
        }
    }

    private static bool IsBuildOrBattle(int id) => id != Pass && CardState.ForId(id).CardData.CardType
        is CardType.BUILD_ARMY or CardType.BUILD_NAVY or CardType.LAND_BATTLE or CardType.SEA_BATTLE;

    /// <summary>
    /// Another faction past the tree (<see cref="BuildBattleReplies"/>): one copy of each build and battle card it holds, each
    /// played on a fork to the end of the turn; the worst board for us is kept for an enemy, the best for a teammate.
    /// </summary>
    private static (BoardState Board, bool Over, bool Finished, int Chose) BestReply(BoardState board, GameSituation situation, Faction actor, Faction faction,
        List<int> legal, HashSet<int> ownPlayed, IReadOnlyDictionary<int, double> prices, List<StepOption> built)
    {
        bool enemy = StaticGameData.FactionTeamForFaction(actor) != StaticGameData.FactionTeamForFaction(faction);
        (BoardState Board, bool Over, bool Finished, int Chose) best = default;
        double bestValue = double.NegativeInfinity;
        IReadOnlyDictionary<int, double> priced = ProjectionValuer.WithoutPlayed(prices, ownPlayed);
        foreach (int action in legal.Where(IsBuildOrBattle).GroupBy(id => CardState.ForId(id).CardData.CardType).Select(g => g.First()))
        {
            BoardState trial = board.Fork();
            trial = Act(trial, situation.WithBoard(trial), actor, action, built);
            bool finished = PimcSearch.FinishTurn(trial, actor, built, out bool over);
            double value = ProjectionValuer.Leaf(trial, faction, over, Horizon(trial, over), priced) * (enemy ? -1 : 1);
            if (value > bestValue) { bestValue = value; best = (trial, over, finished, action); }
        }
        return best;
    }

    /// <summary>
    /// Our own later turn (<c>bot_ismcts_own_all</c>, on by default): each legal choice played on its own fork to the end of
    /// the turn and scored as a pass's end is, the best kept. A random card here priced next-turn combos at a lucky draw.
    /// </summary>
    private static (BoardState Board, bool Over, bool Finished, int Chose) BestOwn(BoardState board, GameSituation situation, Faction faction,
        HashSet<int> ownPlayed, IReadOnlyDictionary<int, double> prices, List<StepOption> built)
    {
        (BoardState Board, bool Over, bool Finished, int Chose) best = default;
        double bestValue = double.NegativeInfinity;
        int bestPlayed = Pass;
        foreach (int action in Legal(situation, faction))
        {
            BoardState trial = board.Fork();
            bool fromHand = action != Pass && trial.ForFaction(faction).Hand.Contains(action);
            trial = Act(trial, situation.WithBoard(trial), faction, action, built);
            bool finished = PimcSearch.FinishTurn(trial, faction, built, out bool over);
            HashSet<int> played = fromHand ? new HashSet<int>(ownPlayed) { action } : ownPlayed;
            double value = ProjectionValuer.Leaf(trial, faction, over, Horizon(trial, over), ProjectionValuer.WithoutPlayed(prices, played));
            if (value > bestValue) { bestValue = value; best = (trial, over, finished, action); bestPlayed = fromHand ? action : Pass; }
        }
        if (bestPlayed != Pass) ownPlayed.Add(bestPlayed);
        return best;
    }

    /// <summary>
    /// Whether <paramref name="cardId"/>, on our table before our turn, was set off during it: activated that turn, or a
    /// Response gone to the discard.
    /// </summary>
    private static bool FiredOnTable(int cardId, Faction faction, BoardState before, BoardState after)
    {
        if (cardId == Pass) return false;
        FactionRecord table = before.ForFaction(faction);
        if (!table.Status.Contains(cardId) && !table.Response.Contains(cardId)) return false;
        CardState card = CardState.ForId(cardId);
        return after.Of(card).ActivatedInTurns.Contains(before.GameTurn) || (after.IsDiscarded(card) && !before.IsDiscarded(card));
    }

    /// <summary>
    /// The child of <paramref name="node"/> this pass takes: a new choice while widening allows one (at random, pass last),
    /// else the best by UCB among the choices legal in this deal. True when added.
    /// </summary>
    private static (Node Child, bool Added) Select(Lane lane, Node node, List<int> legal, Faction actor, Random rng)
    {
        List<Node> available = new();
        foreach (Node child in node.Children)
            if (legal.Contains(child.Action)) { child.Available++; available.Add(child); }

        int allowed = 1 + (int)(Widen * Math.Sqrt(node.Visits));
        List<int> untried = legal.Where(a => node.Children.All(c => c.Action != a)).ToList();
        if (untried.Count > 0 && available.Count < allowed)
        {
            List<int> cards = untried.Where(a => a != Pass).ToList();
            int action = cards.Count > 0 ? cards[rng.Next(cards.Count)] : Pass;
            Node added = new(action, actor) { Available = 1 };
            node.Children.Add(added);
            return (added, true);
        }

        double scale = Exploration * lane.Spread;
        Node best = available[0];
        double bestScore = double.NegativeInfinity;
        foreach (Node child in available)
        {
            double score = child.Visits == 0 ? double.PositiveInfinity
                : child.Total / child.Visits + scale * Math.Sqrt(Math.Log(child.Available) / child.Visits);
            if (score > bestScore) { bestScore = score; best = child; }
        }
        return (best, false);
    }

    /// <summary>
    /// <paramref name="actor"/>'s free start-of-turn Statuses (Superior Planning, Volkssturm) used before its play, as the live bot
    /// uses them (<see cref="PreferValuableCardRule.IsFreeStatus"/>): they leave the play unspent, so they are no turn's play here.
    /// </summary>
    internal static BoardState FreeUses(BoardState board, GameSituation situation, Faction actor, List<StepOption> built)
    {
        foreach (int id in board.ForFaction(actor).Status.ToList())
        {
            CardLogic logic = CardState.ForId(id)?.CardLogic;
            if (logic is not { IsFreePlayStepActivation: true } || !logic.CanBeActivated(situation.WithBoard(board))) continue;
            GameSituation used = ProjectionValuer.ProjectCard(id, situation.WithBoard(board.Fork()), actor, true, built);
            if (used != null) board = used.Board;
        }
        return board;
    }

    /// <summary>
    /// Pass first, then the cards <paramref name="actor"/> could play or activate in <paramref name="situation"/>; a free
    /// start-of-turn Status is no play, nor a battle card with nothing to hit or trigger (avoid_dead_battle_card's veto).
    /// </summary>
    internal static List<int> Legal(GameSituation situation, Faction actor)
    {
        FactionRecord piles = situation.Board.ForFaction(actor);
        List<int> legal = new() { Pass };
        foreach (CardState card in CardState.ForIds(piles.Hand.Concat(piles.Status).Concat(piles.Response).ToList()))
            if (card.CardLogic != null && !(card.CardLogic.IsFreePlayStepActivation && piles.Status.Contains(card.Id)) && card.CardLogic.CanBeActivated(situation)
                && !BotBattleFacts.IsDead(situation.Board, card.CardData.CardType, actor)) legal.Add(card.Id);
        return legal;
    }

    /// <summary>
    /// <paramref name="action"/> played by <paramref name="actor"/>: a card with its greedy targets, on a fork, or a pass, which
    /// costs a hand card (a VP with none) as the live play step charges it. A card that cannot be projected is a pass.
    /// </summary>
    internal static BoardState Act(BoardState board, GameSituation situation, Faction actor, int action, List<StepOption> built)
    {
        if (action != Pass)
        {
            GameSituation played = ProjectionValuer.ProjectCard(action, situation.WithBoard(board.Fork()), actor, true, built);
            if (played != null) return played.Board;
        }

        ChangeEvent penalty = board.ForFaction(actor).Hand.Count > 0
            ? new ForceDiscardHandCardsChangeEvent(actor, actor, 1) { IsTrigger = false }
            : new ScorePointsChangeEvent(new VPEntry(-1, "took no play action with no cards in hand"), actor) { IsTrigger = false };
        built.Add(new StepOption(null, penalty));
        board.Apply(penalty, GameSituation.NewTurnOn(board), cardTags: false);
        return board;
    }

    private static string Name(int id) => id == Pass ? "pass" : CardState.ForId(id)?.CardName ?? id.ToString();
    private static string Short(Faction f) => f switch { Faction.UNITED_KINGDOM => "UK", Faction.UNITED_STATES => "US", _ => f.ToString()[..2] };

    /// <summary>Each faction's pieces and score on <paramref name="board"/>, for the trace.</summary>
    private static string Units(BoardState board) => string.Join(" ", StaticGameData.PlayableFactions.Select(f =>
        $"{Short(f)}{board.ForFaction(f).Score}[" + string.Join(",", GameSession.Current.GameState.CountryStates
            .Where(c => board.ForCountry(c.Id).Units.GetValueOrDefault(f) > 0).Select(c => c.Name)) + "]"));

    /// <summary>Rounds of income left after the scored board: none once the game is over, else from the round of the turn it stands at.</summary>
    internal static int Horizon(BoardState board, bool over)
    {
        GameFlow flow = GameFlow.Instance;
        if (over || flow == null) return 0;
        return Math.Max(flow.MaxRound - StaticGameData.RoundForTurn(board.GameTurn) + 1, 0);
    }
}
