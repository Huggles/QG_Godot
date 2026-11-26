using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

/// <summary>
/// Search phase 1, sample-and-average ("PIMC"): a hand card is valued by playing it in several sampled
/// worlds rather than in the one board the bot can see. Each world deals every other faction's hidden
/// cards afresh from what it could hold (hand and deck pooled, hand size kept). The card is played, then
/// each faction until ours takes one cheap reply — a random card it can activate, targets picked greedily
/// for it — and its supply step. A card's worth is its mean value over the worlds less the same worlds
/// with no card played, on the same deals and the same reply dice.
///
/// <c>bot_pimc=all|none|AXIS|ALLIES</c>, none by default; <c>bot_pimc_worlds</c> (8) worlds per decision.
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

    /// <summary>Each card's mean gain over passing across the sampled worlds; a card no world could play is left out.</summary>
    public static Dictionary<int, double> Values(IReadOnlyList<int> cardIds, Faction faction)
    {
        Stopwatch clock = Stopwatch.StartNew();
        int seed = Seed(faction);
        Dictionary<int, (double Sum, int Count)> gains = cardIds.ToDictionary(id => id, _ => (0.0, 0));

        for (int w = 0; w < Worlds; w++)
        {
            List<StepOption> built = new();
            try
            {
                BoardState world = Deal(faction, new Random(unchecked(seed + w * 7919)));
                int replySeed = unchecked(seed * 31 + w);
                double? pass = Play(world, -1, faction, replySeed, built);
                if (pass == null) continue;
                foreach (int cardId in cardIds)
                    if (Play(world, cardId, faction, replySeed, built) is double value)
                        gains[cardId] = (gains[cardId].Sum + value - pass.Value, gains[cardId].Count + 1);
            }
            finally
            {
                StepChoice.Release(built);
            }
        }

        Dictionary<int, double> means = gains.Where(g => g.Value.Count > 0)
            .ToDictionary(g => g.Key, g => g.Value.Sum / g.Value.Count);
        if (CliArgs.Verbose)
            DebugUtilities.PrintPeer($"PIMC {faction} {Worlds} worlds, {cardIds.Count} cards in {clock.ElapsedMilliseconds} ms: " +
                string.Join(", ", cardIds.Select(id => $"{CardState.ForId(id).CardName}=" +
                    (means.TryGetValue(id, out double m) ? m.ToString("0.##") : "?"))));
        return means;
    }

    /// <summary>A fork of the live board with every other faction's hand redealt from its hand and deck.</summary>
    private static BoardState Deal(Faction faction, Random rng)
    {
        BoardState world = BoardState.Live.Fork();
        foreach (Faction other in StaticGameData.PlayableFactions)
        {
            if (other == faction || FactionState.ForEnum(other) == null) continue;
            FactionRecord piles = world.ForFaction(other);
            List<int> pool = piles.Hand.Concat(piles.Deck).ToList();
            for (int i = pool.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (pool[i], pool[j]) = (pool[j], pool[i]);
            }
            int handSize = piles.Hand.Count;
            piles.Hand = pool.Take(handSize).ToList();
            piles.Deck = pool.Skip(handSize).ToList();
        }
        return world;
    }

    /// <summary>
    /// <paramref name="world"/> after our play (none for -1), our supply step and one reply from each faction
    /// until our next turn, valued for <paramref name="faction"/>. A card that leaves the hand is added back,
    /// as every play spends one. Null when the card cannot be played there.
    /// </summary>
    private static double? Play(BoardState world, int cardId, Faction faction, int replySeed, List<StepOption> built)
    {
        GameSituation start = GameSituation.Live.WithBoard(world.Fork());
        double spent = 0;
        if (cardId >= 0)
        {
            bool spends = start.Board.ForFaction(faction).Hand.Contains(cardId);
            start = ProjectionValuer.ProjectCard(cardId, start, faction, true, built);
            if (start == null) return null;
            if (spends) spent = ProjectionValuer.CardWorth(faction);
        }

        BoardState board = SupplyStep(start.Board, faction, built);
        if (board == null) return null;

        Random rng = new(replySeed);
        int turn = board.GameTurn;
        for (int i = 1; i < StaticGameData.PlayableFactions.Count; i++)
        {
            Faction next = StaticGameData.FactionForTurn(turn + i);
            if (next == faction) break;
            if (FactionState.ForEnum(next) == null) continue;
            BoardState at = TurnLookahead.TurnOf(board, next, built);
            if (at == null) break;
            board = Reply(at, next, rng, built);
        }
        return ProjectionValuer.Value(board, faction) + spent;
    }

    /// <summary>One cheap turn for <paramref name="faction"/>: a random card it can activate (the next if one cannot be projected), then its supply step.</summary>
    private static BoardState Reply(BoardState at, Faction faction, Random rng, List<StepOption> built)
    {
        GameSituation turn = GameSituation.NewTurnOn(at);
        FactionRecord piles = at.ForFaction(faction);
        List<int> options = CardState.ForIds(piles.Hand.Concat(piles.Status).Concat(piles.Response).ToList())
            .Where(card => card.CardLogic != null && card.CardLogic.CanBeActivated(turn))
            .Select(card => card.Id)
            .ToList();

        BoardState after = at;
        while (options.Count > 0)
        {
            int pick = rng.Next(options.Count);
            int cardId = options[pick];
            options.RemoveAt(pick);
            GameSituation played = ProjectionValuer.ProjectCard(cardId, turn.WithBoard(at.Fork()), faction, true, built);
            if (played == null) continue;
            after = played.Board;
            break;
        }
        return SupplyStep(after, faction, built) ?? after;
    }

    /// <summary>The supply step: <paramref name="faction"/>'s units out of supply removed, on a fork when there are any. Null when a removal fails.</summary>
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

    /// <summary>A seed fixed by the board as the faction sees it, so a decision always samples the same worlds.</summary>
    private static int Seed(Faction faction)
    {
        BoardState live = BoardState.Live;
        int seed = unchecked(live.GameTurn * 1_000_003 + (int)faction * 7919);
        foreach (int id in live.ForFaction(faction).Hand) seed = unchecked(seed * 31 + id);
        return seed;
    }
}
