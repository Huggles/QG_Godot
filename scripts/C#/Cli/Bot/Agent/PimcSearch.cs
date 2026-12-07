using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

/// <summary>
/// Search phase 1, sample-and-average ("PIMC"): a hand card is valued by playing it in several sampled
/// worlds rather than in the one board the bot can see. Each world deals every other faction's hidden
/// cards afresh from what it could hold (hand and deck pooled, hand size kept) and shuffles our own deck.
/// The card is played, the rest of our turn runs (<see cref="TurnSimulator"/>: supply, VP scored, discard,
/// draw), then each faction until ours plays a whole turn with one cheap reply — a random card it can
/// activate, targets picked greedily for it. A card's worth is its mean value over the worlds less the
/// same worlds with no card played, on the same deals and the same reply dice.
///
/// <c>bot_pimc=all|none|AXIS|ALLIES</c>, none by default; <c>bot_pimc_worlds</c> (8) worlds per decision.
/// <c>bot_pimc_turns=all|none|AXIS|ALLIES</c>, all by default: off, only the supply steps run and nothing is scored.
/// With it, <c>bot_card_prices=all|none|AXIS|ALLIES</c>, all by default: each of our hand cards a world loses costs its own price.
/// Its own seeded Random, never the decision stream: the same board always samples the same worlds.
/// </summary>
public static class PimcSearch
{
    public static int Worlds => Math.Max(CliArgs.GetInt("bot_pimc_worlds", 8), 1);

    /// <summary>How many of the best single-play cards are searched; the rest are pruned (<c>bot_pimc_top</c>, 5).</summary>
    public static int Top => Math.Max(CliArgs.GetInt("bot_pimc_top", 5), 1);

    /// <summary>Whether <paramref name="faction"/> values its play by sampled worlds right now: its own play step only.</summary>
    public static bool Applies(Faction faction)
    {
        if (!BotSides.Includes("bot_pimc", "none", faction)) return false;
        BoardState live = BoardState.Live;
        return live.CurrentFaction == faction && live.TurnStep == TurnStep.PLAY_CARD
               && GameSituation.Live.ReactionDepth == 0;
    }

    /// <summary>
    /// Worlds searched at once (<c>bot_pimc_threads</c>): by default one per core but one, kept for the game. 1 searches
    /// them one after another. Never changes a pick: each world has its own dice, and they are summed in world order.
    /// </summary>
    public static int Threads => Math.Max(CliArgs.GetInt("bot_pimc_threads", Environment.ProcessorCount - 1), 1);

    /// <summary>Each card's mean gain over passing across the sampled worlds; a card no world could play is left out.</summary>
    public static Dictionary<int, double> Values(IReadOnlyList<int> cardIds, Faction faction)
    {
        Stopwatch clock = Stopwatch.StartNew();
        NotePutBacks(faction);
        int seed = Seed(faction), worlds = Worlds;
        double?[][] results = new double?[worlds][];
        List<StepOption>[] built = new List<StepOption>[worlds];
        for (int w = 0; w < worlds; w++) built[w] = new List<StepOption>();

        try
        {
            // What the worlds read but must not each compute: card worths are cached, and a cache filled on
            // several threads at once would not be the same from one run to the next.
            foreach (Faction each in StaticGameData.PlayableFactions)
                if (FactionState.ForEnum(each) != null) ProjectionValuer.CardWorth(each);

            bool turns = BotSides.Includes("bot_pimc_turns", "all", faction);
            IReadOnlyDictionary<int, double> prices = turns ? ProjectionValuer.HandPrices(faction) : null;
            void Search(int w) => results[w] = World(w, seed, cardIds, faction, turns, prices, built[w]);
            if (Threads <= 1 || worlds == 1) for (int w = 0; w < worlds; w++) Search(w);
            else
            {
                try { Parallel.For(0, worlds, new ParallelOptions { MaxDegreeOfParallelism = Threads }, Search); }
                catch (AggregateException e) { ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw(); }
            }
        }
        finally
        {
            // Here, once every world is done: freeing a Godot object while another thread makes one crashes Godot.
            foreach (List<StepOption> each in built) StepChoice.Release(each);
        }

        Dictionary<int, (double Sum, int Count)> gains = cardIds.ToDictionary(id => id, _ => (0.0, 0));
        foreach (double?[] world in results)
        {
            if (world?[0] is not double pass) continue;
            for (int i = 0; i < cardIds.Count; i++)
                if (world[i + 1] is double value)
                    gains[cardIds[i]] = (gains[cardIds[i]].Sum + value - pass, gains[cardIds[i]].Count + 1);
        }

        Dictionary<int, double> means = gains.Where(g => g.Value.Count > 0)
            .ToDictionary(g => g.Key, g => g.Value.Sum / g.Value.Count);
        if (CliArgs.Verbose)
            DebugUtilities.PrintAi($"PIMC {faction} {Worlds} worlds, {cardIds.Count} cards in {clock.ElapsedMilliseconds} ms: " +
                string.Join(", ", cardIds.Select(id => $"{CardState.ForId(id).CardName}=" +
                    (means.TryGetValue(id, out double m) ? m.ToString("0.##") : "?"))));
        return means;
    }

    /// <summary>World <paramref name="w"/>: its pass value first, then each card's value, null where it could not be played.</summary>
    private static double?[] World(int w, int seed, IReadOnlyList<int> cardIds, Faction faction, bool turns, IReadOnlyDictionary<int, double> prices, List<StepOption> built)
    {
        BoardState world = Deal(faction, new Random(unchecked(seed + w * 7919)));
        int replySeed = unchecked(seed * 31 + w);
        double?[] values = new double?[cardIds.Count + 1];
        values[0] = Play(world, -1, faction, replySeed, turns, prices, built);
        if (values[0] == null) return values;
        for (int i = 0; i < cardIds.Count; i++) values[i + 1] = Play(world, cardIds[i], faction, replySeed, turns, prices, built);
        return values;
    }

    /// <summary>
    /// A fork of the live board with every other faction's hand redealt from its hand and deck, and our own
    /// deck shuffled: a draw takes the deck's top, which no player knows.
    /// </summary>
    internal static BoardState Deal(Faction faction, Random rng)
    {
        BoardState world = BoardState.Live.Fork();
        foreach (Faction other in StaticGameData.PlayableFactions)
        {
            if (FactionState.ForEnum(other) == null) continue;
            FactionRecord piles = world.ForFaction(other);
            bool own = other == faction;
            List<int> pool = own ? piles.Deck.ToList() : piles.Hand.Concat(piles.Deck).ToList();
            for (int i = pool.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (pool[i], pool[j]) = (pool[j], pool[i]);
            }
            int handSize = own ? 0 : piles.Hand.Count;
            if (!own) piles.Hand = pool.Take(handSize).ToList();
            piles.Deck = pool.Skip(handSize).ToList();
        }
        return world;
    }

    /// <summary>
    /// <paramref name="world"/> after our play (none for -1), the rest of our turn and one whole turn of each
    /// faction until our next, valued for <paramref name="faction"/>. A card that leaves the hand is added back,
    /// as every play spends one. Null when the card cannot be played there.
    /// </summary>
    private static double? Play(BoardState world, int cardId, Faction faction, int replySeed, bool turns, IReadOnlyDictionary<int, double> prices, List<StepOption> built)
    {
        GameSituation start = GameSituation.Live.WithBoard(world.Fork());
        bool spends = false;
        if (cardId >= 0)
        {
            spends = start.Board.ForFaction(faction).Hand.Contains(cardId);
            start = ProjectionValuer.ProjectCard(cardId, start, faction, true, built);
            if (start == null) return null;
        }

        Random rng = new(replySeed);
        if (!turns)
        {
            BoardState after = SupplyOnlyTurns(start.Board, faction, rng, built);
            return after == null ? null : ProjectionValuer.Value(after, faction) + (spends ? ProjectionValuer.CardWorth(faction) : 0);
        }

        BoardState board = start.Board.Fork();
        if (!FinishTurn(board, faction, built, out bool over)) return null;
        for (int i = 1; i < StaticGameData.PlayableFactions.Count && !over && board.CurrentFaction != faction; i++)
        {
            Faction next = board.CurrentFaction;
            if (FactionState.ForEnum(next) != null)
            {
                if (!TurnSimulator.RunStep(board, TurnStep.START, next, TurnSimulator.StepChoices.None, built)
                    || !TurnSimulator.RunStep(board, TurnStep.PLAY_CARD, next, TurnSimulator.StepChoices.None, built)) break;
                board = Reply(board, next, rng, built);
            }
            // A turn the fork cannot finish ends the line where it stands.
            if (!FinishTurn(board, next, built, out over)) break;
        }
        // Counted back in hand: every play spends one, and the valuer would charge it as a hand card lost.
        if (spends) board.ForFaction(faction).Hand.Add(cardId);
        return ProjectionValuer.Leaf(board, faction, over, RoundsAfter, prices);
    }

    /// <summary>
    /// With <c>bot_pimc_turns</c> off, as before it: our supply step, then each faction's reply and supply step, with
    /// nothing scored, discarded or drawn. Null when our supply step fails.
    /// </summary>
    private static BoardState SupplyOnlyTurns(BoardState board, Faction faction, Random rng, List<StepOption> built)
    {
        board = SupplyStep(board, faction, built);
        if (board == null) return null;
        int turn = board.GameTurn;
        for (int i = 1; i < StaticGameData.PlayableFactions.Count; i++)
        {
            Faction next = StaticGameData.FactionForTurn(turn + i);
            if (next == faction) break;
            if (FactionState.ForEnum(next) == null) continue;
            BoardState at = TurnLookahead.TurnOf(board, next, built);
            if (at == null) break;
            BoardState replied = Reply(at, next, rng, built);
            board = SupplyStep(replied, next, built) ?? replied;
        }
        return board;
    }

    /// <summary>The supply step alone: <paramref name="faction"/>'s units out of supply removed, on a fork when there are any. Null when a removal fails.</summary>
    private static BoardState SupplyStep(BoardState board, Faction faction, List<StepOption> built)
    {
        List<int> unsupplied = board.UnsuppliedUnitIds(faction);
        if (unsupplied.Count == 0) return board;

        BoardState next = board.Fork();
        GameSituation situation = GameSituation.NewTurnOn(next);
        foreach (int unitId in unsupplied)
        {
            RemoveUnitChangeEvent removal = new(faction, unitId, UnitRemovalReason.SUPPLY, next);
            built.Add(new StepOption(null, removal));
            if (!next.Apply(removal, situation, cardTags: false)) return null;
        }
        return next;
    }

    private static readonly TurnStep[] AfterPlay = [TurnStep.SUPPLY, TurnStep.VICTORY_POINT, TurnStep.DISCARD, TurnStep.DRAW];

    /// <summary>
    /// <paramref name="faction"/>'s steps after its play on <paramref name="board"/>, in place, then the move to the
    /// next turn, or <paramref name="over"/> when the game ends with it. The Total War Air step is left out: its
    /// choices are a player's. False when the fork refuses a step.
    /// </summary>
    internal static bool FinishTurn(BoardState board, Faction faction, List<StepOption> built, out bool over)
    {
        over = false;
        if (FactionState.ForEnum(faction) != null)
            foreach (TurnStep step in AfterPlay)
            {
                int before = board.ForFaction(faction).Hand.Count;
                if (!TurnSimulator.RunStep(board, step, faction, step == TurnStep.DISCARD ? Discards(board, faction) with { Picked = PutBacks(board, faction) } : TurnSimulator.StepChoices.None, built))
                    return false;
                // The refill is noted for the valuer, which would otherwise see the hand cards lost this turn as kept.
                if (step == TurnStep.DRAW) board.ForFaction(faction).StepDrawn += Math.Max(board.ForFaction(faction).Hand.Count - before, 0);
            }
        over = TurnSimulator.GameEndReason(board) != null;
        return over || TurnSimulator.RunStep(board, TurnStep.END, faction, TurnSimulator.StepChoices.None, built);
    }

    /// <summary>
    /// The Discard step's cards: only those over the hand size, the cheapest taken. An optional discard is skipped, in
    /// Total War too: its penalty falls alike on every play a world compares.
    /// </summary>
    private static TurnSimulator.StepChoices Discards(BoardState board, Faction faction)
    {
        int count = StepRules.RequiredDiscards(board, faction);
        if (count == 0) return TurnSimulator.StepChoices.None;
        List<int> hand = board.ForFaction(faction).Hand;
        return TurnSimulator.StepChoices.None with { Discards = ProjectionValuer.CheapestHandCards(board, faction, count) ?? hand.Skip(hand.Count - count).ToList() };
    }

    // The searching faction and the hand cards it would put back (Rosie the Riveter), weakest first; set before each search.
    private static (Faction Faction, List<int> Cards) _putBacks;

    /// <summary>
    /// The cards <paramref name="faction"/>'s live hand would put back under its deck, as <see cref="GiveUpWorstCardsRule"/> picks
    /// them (worth less than an average draw), for its forks. Measured here, before the search's threads start.
    /// </summary>
    internal static void NotePutBacks(Faction faction)
    {
        FactionRecord piles = BoardState.Live.ForFaction(faction);
        bool rosie = piles.Hand.Concat(piles.Status).Any(id => CardState.ForId(id)?.CardLogic is StatusRosietheRiveter);
        bool keepOrder = BotSides.Includes("bot_keep_discards", "all", faction);
        List<int> hand = piles.Hand.ToList();
        double draw = ProjectionValuer.CardWorth(faction);
        double[] keeps = rosie || keepOrder ? GiveUpWorstCardsRule.Keeps(hand, faction) : [];
        _putBacks = (faction, Enumerable.Range(0, keeps.Length).Where(i => keeps[i] < draw).OrderBy(i => keeps[i]).Select(i => hand[i]).ToList());
        _keeps = keepOrder ? (faction, BoardState.Live.GameTurn, hand.Select((id, i) => (id, keeps[i])).GroupBy(p => p.id).ToDictionary(g => g.Key, g => g.First().Item2)) : default;
        if (keepOrder && CliArgs.Verbose)
            DebugUtilities.PrintAi($"KEEPS {faction}: " + string.Join(", ", hand.Select((id, i) => $"{CardState.ForId(id).CardName}={keeps[i]:0.##} (price {ProjectionValuer.HandPrices(faction)?.GetValueOrDefault(id):0.##})")));
    }

    // The searching faction's live hand cards by what keeping each is worth (GiveUpWorstCardsRule), for the discards on its forks.
    private static (Faction Faction, int Turn, Dictionary<int, double> Keeps) _keeps;

    /// <summary>
    /// What keeping each of <paramref name="faction"/>'s live hand cards is worth, when its search noted them this turn
    /// (<c>bot_keep_discards</c>, all); null otherwise. A pass on a fork then gives up the card the live discard would: by
    /// play-now price alone a dead Theater Shift tied with Patton Advances, which pays after a Land Battle, and the pass
    /// threw Patton away, so playing Theater Shift for nothing looked 17 VP better than passing (2026-12-07).
    /// </summary>
    internal static IReadOnlyDictionary<int, double> KeepsFor(Faction faction)
    {
        var (owner, turn, keeps) = _keeps;
        return keeps != null && owner == faction && turn == BoardState.Live.GameTurn ? keeps : null;
    }

    /// <summary>The cards a step mutator takes on a fork: the put-backs still in hand, for the searching faction only (others' hands are dealt).</summary>
    private static IReadOnlyList<int> PutBacks(BoardState board, Faction faction)
    {
        (Faction owner, List<int> cards) = _putBacks;
        if (owner != faction || cards == null) return [];
        List<int> hand = board.ForFaction(faction).Hand;
        return cards.Where(hand.Contains).ToList();
    }

    /// <summary>
    /// Rounds of income still to come once the searched turns are played: each faction has scored this round's
    /// VP for real in them, so unlike <see cref="ProjectionValuer.Horizon"/> the last round adds none.
    /// </summary>
    private static int RoundsAfter
    {
        get
        {
            GameFlow flow = GameFlow.Instance;
            return flow == null ? 0 : Math.Max(flow.MaxRound - flow.Round, 0);
        }
    }

    /// <summary>One cheap play for <paramref name="faction"/>: a random card it can activate, the next if one cannot be projected.</summary>
    internal static BoardState Reply(BoardState at, Faction faction, Random rng, List<StepOption> built)
    {
        GameSituation turn = GameSituation.NewTurnOn(at);
        FactionRecord piles = at.ForFaction(faction);
        List<int> options = CardState.ForIds(piles.Hand.Concat(piles.Status).Concat(piles.Response).ToList())
            .Where(card => card.CardLogic != null && card.CardLogic.CanBeActivated(turn))
            .Select(card => card.Id)
            .ToList();

        while (options.Count > 0)
        {
            int pick = rng.Next(options.Count);
            int cardId = options[pick];
            options.RemoveAt(pick);
            GameSituation played = ProjectionValuer.ProjectCard(cardId, turn.WithBoard(at.Fork()), faction, true, built);
            if (played != null) return played.Board;
        }
        return at;
    }

    /// <summary>A seed fixed by the board as the faction sees it, so a decision always samples the same worlds.</summary>
    internal static int Seed(Faction faction)
    {
        BoardState live = BoardState.Live;
        int seed = unchecked(live.GameTurn * 1_000_003 + (int)faction * 7919);
        foreach (int id in live.ForFaction(faction).Hand) seed = unchecked(seed * 31 + id);
        return seed;
    }
}
