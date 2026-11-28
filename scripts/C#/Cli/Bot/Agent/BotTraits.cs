using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>A bot faction's leanings, each 1 to 5 with 3 neutral. See <see cref="BotTraits"/>.</summary>
public enum BotTrait
{
    Aggressive, Defensive, Expansionism, Preparation, EconomicWarfare, Opportunistic, Thrifty, Naval, Focus,
}

/// <summary>
/// A personality per bot faction: traits that tilt the card choice without overruling it. At each searched card choice the
/// hand's values are put on a 1-10 scale, and each card gains (trait − 3) × <see cref="Weight"/> for every trait it belongs
/// to (Thrifty the other way: a thrifty faction dislikes cards that cost cards). With the default weight an extreme trait
/// moves a card 1 point of 10, so a clearly better play still wins and a close one goes the faction's way.
///
/// A card's traits come from its type (a Land Battle is Aggressive, a Build Navy Expansionism and Naval, a Status card
/// Preparation) and its text ("eliminate", "recruit", "Navy", "victory points", "discard"). Focus favours cards naming the
/// faction's chosen enemy. Preparation above 3 fades as the faction's Status cards reach a quarter on the table.
/// Defaults below, changeable during a game from the debug overlay. <c>bot_traits=all|none|AXIS|ALLIES</c>, all by default.
/// </summary>
public static class BotTraits
{
    public const int Neutral = 3, Min = 1, Max = 5;

    /// <summary>Points on the hand's 1-10 scale one step from neutral is worth (<c>bot_trait_weight</c>, 0.5).</summary>
    public static double Weight => CliArgs.GetDouble("bot_trait_weight", 0.5);

    /// <summary>The share of a faction's Status cards on the table at which Preparation stops pushing for more.</summary>
    private const double PreparedShare = 0.25;

    private static readonly object Gate = new();
    private static readonly Dictionary<Faction, Dictionary<BotTrait, int>> Values = new()
    {
        // Aggressive, Defensive, Expansionism, Preparation, EconomicWarfare, Opportunistic, Thrifty, Naval, Focus
        [Faction.GERMANY]        = Row(4, 2, 4, 3, 3, 3, 3, 2, 4),
        [Faction.UNITED_KINGDOM] = Row(3, 4, 3, 3, 4, 3, 3, 4, 3),
        [Faction.JAPAN]          = Row(4, 3, 4, 2, 3, 4, 3, 4, 3),
        [Faction.SOVIET]         = Row(2, 4, 3, 3, 2, 3, 3, 1, 4),
        [Faction.ITALY]          = Row(3, 3, 3, 3, 3, 4, 3, 3, 3),
        [Faction.UNITED_STATES]  = Row(3, 3, 4, 4, 4, 2, 3, 4, 3),
    };

    private static readonly Dictionary<Faction, Faction> FocusEnemies = new()
    {
        [Faction.GERMANY] = Faction.SOVIET, [Faction.UNITED_KINGDOM] = Faction.GERMANY, [Faction.JAPAN] = Faction.UNITED_KINGDOM,
        [Faction.SOVIET] = Faction.GERMANY, [Faction.ITALY] = Faction.UNITED_KINGDOM, [Faction.UNITED_STATES] = Faction.JAPAN,
    };

    /// <summary>How each faction is named in card text, for Focus.</summary>
    private static readonly Dictionary<Faction, string[]> Names = new()
    {
        [Faction.GERMANY] = ["German", "Germany"], [Faction.UNITED_KINGDOM] = ["British", "United Kingdom"],
        [Faction.JAPAN] = ["Japanese", "Japan"], [Faction.SOVIET] = ["Soviet"], [Faction.ITALY] = ["Italian", "Italy"],
        [Faction.UNITED_STATES] = ["American", "United States"],
    };

    private static readonly Dictionary<string, BotTrait[]> TagCache = new();

    public static bool Applies(Faction faction) => BotSides.Includes("bot_traits", "all", faction);

    private static Dictionary<BotTrait, int> Row(params int[] values) =>
        Enum.GetValues<BotTrait>().Select((t, i) => (t, i)).ToDictionary(p => p.t, p => values[p.i]);

    public static int Get(Faction faction, BotTrait trait)
    {
        lock (Gate) return Values.TryGetValue(faction, out var row) ? row[trait] : Neutral;
    }

    public static void Set(Faction faction, BotTrait trait, int value)
    {
        lock (Gate)
            if (Values.TryGetValue(faction, out var row)) row[trait] = Math.Clamp(value, Min, Max);
    }

    public static Faction FocusEnemy(Faction faction)
    {
        lock (Gate) return FocusEnemies.GetValueOrDefault(faction, Faction.NONE);
    }

    public static void SetFocusEnemy(Faction faction, Faction enemy)
    {
        lock (Gate) FocusEnemies[faction] = enemy;
    }

    /// <summary>
    /// What <paramref name="faction"/>'s traits add to <paramref name="cardId"/>, in points of the hand's 1-10 scale: positive
    /// for a card the faction leans to.
    /// </summary>
    public static double Bonus(int cardId, Faction faction)
    {
        if (!Applies(faction) || CardState.ForId(cardId) is not { } card) return 0;
        double steps = 0;
        foreach (BotTrait trait in TagsOf(card))
        {
            int value = Get(faction, trait);
            double step = trait == BotTrait.Thrifty ? Neutral - value : value - Neutral;
            if (trait == BotTrait.Preparation && step > 0) step *= Math.Max(0, 1 - StatusShare(faction) / PreparedShare);
            if (trait == BotTrait.Focus && !NamesFocus(card, faction)) step = 0;
            steps += step;
        }
        return steps * Weight;
    }

    /// <summary>The traits <paramref name="card"/> belongs to, by its type and the words of its text; one list per card name.</summary>
    public static IReadOnlyList<BotTrait> TagsOf(CardState card)
    {
        lock (Gate)
        {
            if (TagCache.TryGetValue(card.CardName, out BotTrait[] known)) return known;
            HashSet<BotTrait> tags = new();
            string type = card.CardData?.Type ?? "";
            string text = (card.CardData?.Text ?? "").ToLowerInvariant();
            // Reallocate Resources names Builds and Battles only as what it fetches: it is a card spent, nothing more.
            if (text.Contains("discard") && text.Contains("draw deck and play it")) return TagCache[card.CardName] = [BotTrait.Thrifty];
            if (type is "LAND_BATTLE" or "SEA_BATTLE" || text.Contains("eliminate") || text.Contains("battle")) tags.Add(BotTrait.Aggressive);
            if (type is "BUILD_ARMY" or "BUILD_NAVY" || text.Contains("build") || text.Contains("recruit")) tags.Add(BotTrait.Expansionism);
            if (type is "SEA_BATTLE" or "BUILD_NAVY" || text.Contains("navy") || text.Contains("navies")) tags.Add(BotTrait.Naval);
            if (type == "STATUS") tags.Add(BotTrait.Preparation);
            if (type == "RESPONSE") tags.Add(BotTrait.Defensive);
            if (type == "EW") tags.Add(BotTrait.EconomicWarfare);
            if (text.Contains("victory point")) tags.Add(BotTrait.Opportunistic);
            if (text.Contains("discard")) tags.Add(BotTrait.Thrifty);
            if (tags.Contains(BotTrait.Aggressive) || tags.Contains(BotTrait.EconomicWarfare)) tags.Add(BotTrait.Focus);
            return TagCache[card.CardName] = tags.ToArray();
        }
    }

    /// <summary>Whether <paramref name="card"/>'s text names <paramref name="faction"/>'s chosen enemy.</summary>
    private static bool NamesFocus(CardState card, Faction faction)
    {
        string text = card.CardData?.Text ?? "";
        return Names.TryGetValue(FocusEnemy(faction), out string[] names) && names.Any(text.Contains);
    }

    /// <summary>The share of <paramref name="faction"/>'s Status cards on its table.</summary>
    private static double StatusShare(Faction faction)
    {
        int total = 0, played = 0;
        HashSet<int> table = BoardState.Live.ForFaction(faction).Status.ToHashSet();
        foreach (CardState card in GameSession.Current.GameState.CardStates)
            if (card.Faction == faction && card.CardData?.Type == "STATUS")
            {
                total++;
                if (table.Contains(card.Id)) played++;
            }
        return total == 0 ? 1 : played / (double)total;
    }
}
