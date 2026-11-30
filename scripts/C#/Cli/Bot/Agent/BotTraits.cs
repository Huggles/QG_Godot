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
/// faction's chosen enemy. Defensive counts twice on a Response guarding a piece on the board. Preparation above 3 fades as the faction's Status cards reach a quarter on the table. An
/// enemy piece at its capital presses a battle on that piece. A trait plays at its set value, neutral moved one step by
/// the faction's persona (<see cref="BotPersonas"/>), plus one step either way from the board (<see cref="Situation"/>).
/// Changeable during a game from the traits view. <c>bot_traits=all|none|AXIS|ALLIES</c>, all by default.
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
        // Aggressive, Defensive, Expansionism, Preparation, EconomicWarfare, Opportunistic, Thrifty, Naval, Focus.
        // All neutral until a game's personas move them (BotPersonas): a purpose roll's weight is exponential, so one step is a strong lean.
        [Faction.GERMANY]        = Row(3, 3, 3, 3, 3, 3, 3, 3, 3),
        [Faction.UNITED_KINGDOM] = Row(3, 3, 3, 3, 3, 3, 3, 3, 3),
        [Faction.JAPAN]          = Row(3, 3, 3, 3, 3, 3, 3, 3, 3),
        [Faction.SOVIET]         = Row(3, 3, 3, 3, 3, 3, 3, 3, 3),
        [Faction.ITALY]          = Row(3, 3, 3, 3, 3, 3, 3, 3, 3),
        [Faction.UNITED_STATES]  = Row(3, 3, 3, 3, 3, 3, 3, 3, 3),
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

    /// <summary>The trait as set: neutral moved by the faction's persona (<see cref="BotPersonas"/>), or by hand in the traits view.</summary>
    public static int Get(Faction faction, BotTrait trait)
    {
        BotPersonas.For(faction);
        lock (Gate) return Values.TryGetValue(faction, out var row) ? row[trait] : Neutral;
    }

    public static void Set(Faction faction, BotTrait trait, int value)
    {
        lock (Gate)
            if (Values.TryGetValue(faction, out var row)) row[trait] = Math.Clamp(value, Min, Max);
    }

    /// <summary><paramref name="faction"/>'s trait as it plays now: its set value and the board's step (<see cref="Situation"/>), within 1-5.</summary>
    public static int Effective(Faction faction, BotTrait trait) => Math.Clamp(Get(faction, trait) + Situation(faction, trait), Min, Max);

    /// <summary>Rounds counted as the opening, when Preparation and Expansionism step up (<c>bot_opening_rounds</c>, 3).</summary>
    public static int OpeningRounds => CliArgs.GetInt("bot_opening_rounds", 3);

    /// <summary>
    /// The step the board adds to a trait now, -1 to +1 however many reasons agree (<c>bot_trait_situation=all|none|AXIS|ALLIES</c>):
    /// in the opening rounds Preparation and Expansionism +1; in contact with an enemy, Aggressive +1 where the faction's
    /// pieces in contact outnumber the enemy's, else Defensive +1; an enemy at the capital, Defensive, Thrifty and Aggressive
    /// +1; cards that cannot last the game, Thrifty +1.
    /// </summary>
    public static int Situation(Faction faction, BotTrait trait)
    {
        if (GameFlow.Instance == null || !BotSides.Includes("bot_trait_situation", "all", faction)) return 0;
        int step = 0;
        if (GameFlow.Instance.Round <= OpeningRounds && trait is BotTrait.Preparation or BotTrait.Expansionism) step++;
        if (trait is BotTrait.Aggressive or BotTrait.Defensive && Contact(faction) is { Own: > 0 } contact
            && (trait == BotTrait.Aggressive) == (contact.Own > contact.Enemy)) step++;
        if (trait is BotTrait.Defensive or BotTrait.Thrifty or BotTrait.Aggressive && CapitalThreatened(faction)) step++;
        if (trait == BotTrait.Thrifty && CardsRunOut(faction)) step++;
        return Math.Clamp(step, -1, 1);
    }

    /// <summary>The faction's pieces next to an enemy piece, and the enemy pieces next to them.</summary>
    private static (int Own, int Enemy) Contact(Faction faction)
    {
        BoardState live = BoardState.Live;
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        int own = 0;
        HashSet<(int, Faction)> enemies = new();
        foreach (UnitState unit in live.ActiveUnits(faction))
        {
            if (live.CountryStateOf(unit) is not { } at) continue;
            bool touching = false;
            foreach (int id in at.ConnectedCountryIds)
                if (CountryState.ForId(id) is { } next)
                    foreach (Faction occupant in live.UnitsIn(next).Keys)
                        if (StaticGameData.FactionTeamForFaction(occupant) != team) { enemies.Add((id, occupant)); touching = true; }
            if (touching) own++;
        }
        return (own, enemies.Count);
    }

    /// <summary>Whether the faction's hand and deck hold fewer cards than it has turns left to play.</summary>
    private static bool CardsRunOut(Faction faction)
    {
        FactionRecord piles = BoardState.Live.ForFaction(faction);
        return piles.Hand.Count + piles.Deck.Count < ProjectionValuer.Horizon;
    }

    /// <summary>How hard a battle on a piece at the capital is pressed, in points of the options' 1-10 scale.</summary>
    public const double CapitalPush = 2.0;

    /// <summary>
    /// The sea a faction cannot do without, its capital's only way out: the North Sea for the United Kingdom, the Sea of
    /// Japan for Japan. An enemy Navy there is the top priority (<see cref="VitalPush"/>).
    /// </summary>
    private static readonly Dictionary<Faction, string> VitalSeas = new()
    {
        [Faction.UNITED_KINGDOM] = "NORTH_SEA", [Faction.JAPAN] = "SEA_OF_JAPAN",
    };

    /// <summary>How hard clearing an enemy Navy from the vital sea is pressed: half the 1-10 scale, so only a far better play beats it.</summary>
    public const double VitalPush = 5.0;

    /// <summary>Whether <paramref name="countryId"/> is <paramref name="faction"/>'s vital sea and holds an enemy Navy.</summary>
    public static bool InVitalSea(Faction faction, int countryId)
    {
        if (!VitalSeas.TryGetValue(faction, out string sea) || CountryState.ForId(countryId) is not { } country || country.Name != sea) return false;
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        return BoardState.Live.UnitsIn(country).Keys.Any(f => StaticGameData.FactionTeamForFaction(f) != team);
    }

    /// <summary>Whether an enemy Navy stands in <paramref name="faction"/>'s vital sea.</summary>
    public static bool VitalSeaThreatened(Faction faction) =>
        VitalSeas.TryGetValue(faction, out string sea) && CountryState.ForName(sea) is { } country && InVitalSea(faction, country.Id);

    /// <summary>
    /// How hard dealing with an intruder is pressed, in points of the 1-10 scale: <see cref="VitalPush"/> in the vital sea,
    /// <see cref="CapitalPush"/> at the capital, half that once a Response on the table covers it (<see cref="Cover"/>).
    /// </summary>
    public static double Pressure(Faction faction, bool vital) =>
        (vital ? VitalPush : CapitalPush) * (Cover(faction).Table.Count > 0 ? 0.5 : 1);

    private static readonly Dictionary<Faction, (string Stamp, HashSet<int> Table, HashSet<int> Hand)> Covers = new();
    private static readonly (HashSet<int>, HashSet<int>) NoCover = (new HashSet<int>(), new HashSet<int>());

    /// <summary>
    /// The Response cards that would block or answer an enemy battle on <paramref name="faction"/>'s piece in its capital by
    /// the intruder (in the vital sea first, else at the capital): those on its table, and those in its hand once put down.
    /// Tested by the cards' own triggers on a fork at the intruder's turn. Empty without an intruder or a piece to cover.
    /// </summary>
    private static (HashSet<int> Table, HashSet<int> Hand) Cover(Faction faction)
    {
        BoardState live = BoardState.Live;
        if (FactionState.ForEnum(faction)?.FactionData.HomeSpaceCountryState is not { } home
            || !live.UnitsIn(home).TryGetValue(faction, out int ours) || Intruder(faction, home) is not { } enemy) return NoCover;

        FactionRecord own = live.ForFaction(faction);
        string stamp = $"{live.GameTurn}/{live.TurnStep}/{enemy}/{ours}/{string.Join(",", own.Hand)}/{string.Join(",", own.Response)}";
        lock (Gate)
            if (Covers.TryGetValue(faction, out var known) && known.Stamp == stamp) return (known.Table, known.Hand);

        HashSet<int> table = own.Response.Where(id => Answers(id, false, faction, enemy, ours)).ToHashSet();
        HashSet<int> hand = own.Hand.Where(id => CardState.ForId(id)?.CardData?.Type == "RESPONSE" && Answers(id, true, faction, enemy, ours)).ToHashSet();
        lock (Gate) Covers[faction] = (stamp, table, hand);
        return (table, hand);
    }

    /// <summary>The faction of an enemy piece in <paramref name="faction"/>'s vital sea, else in or next to its capital; null when none.</summary>
    private static Faction? Intruder(Faction faction, CountryState home)
    {
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        IEnumerable<int> places = VitalSeas.TryGetValue(faction, out string sea) && CountryState.ForName(sea) is { } vital
            ? new[] { vital.Id }.Concat(home.ConnectedCountryIds).Append(home.Id)
            : home.ConnectedCountryIds.Append(home.Id);
        foreach (int id in places)
            foreach (Faction occupant in BoardState.Live.UnitsIn(CountryState.ForId(id)).Keys)
                if (StaticGameData.FactionTeamForFaction(occupant) != team) return occupant;
        return null;
    }

    private static bool Answers(int cardId, bool fromHand, Faction faction, Faction enemy, int ours) =>
        Answers(cardId, fromHand, faction, enemy, [ours]);

    /// <summary>
    /// Whether Response <paramref name="cardId"/> (put on the table first when <paramref name="fromHand"/>) would block or answer
    /// <paramref name="enemy"/> battling any of units <paramref name="ours"/>, on a fork at the enemy's turn.
    /// </summary>
    private static bool Answers(int cardId, bool fromHand, Faction faction, Faction enemy, IReadOnlyList<int> ours)
    {
        if (ours.Count == 0 || CardState.ForId(cardId)?.CardLogic is not { } logic) return false;
        List<StepOption> built = new();
        try
        {
            BoardState with = BoardState.Live.Fork();
            if (fromHand)
            {
                PlayCardChangeEvent put = new(cardId) { IsTrigger = false };
                built.Add(new StepOption(null, put));
                if (!with.Apply(put, GameSituation.Live.WithBoard(with), cardTags: false)) return false;
            }
            BoardState turn = TurnLookahead.TurnOf(with, enemy, built);
            if (turn == null) return false;
            GameSituation at = GameSituation.NewTurnOn(turn);
            foreach (int unit in ours)
            {
                BattleUnitChangeEvent battle = new(enemy, unit, turn);
                built.Add(new StepOption(null, battle));
                if (logic.CanBeActivated(at.OfferingForBlock(battle)) || logic.CanBeActivated(at.ReactingTo(battle))) return true;
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            StepChoice.Release(built);
        }
    }

    private static readonly Dictionary<int, (string Stamp, bool Guards)> Guarding = new();

    /// <summary>
    /// Whether Response <paramref name="cardId"/> in <paramref name="faction"/>'s hand, once down, would block or answer an enemy
    /// battle on one of its pieces now on the board (Stalingrad with an Army in Ukraine), wherever the enemy stands: a
    /// defensive faction covers its pieces before the threat arrives. Cached per turn and piece layout.
    /// </summary>
    public static bool GuardsPiece(int cardId, Faction faction)
    {
        BoardState live = BoardState.Live;
        if (CardState.ForId(cardId)?.CardData?.Type != "RESPONSE" || !live.ForFaction(faction).Hand.Contains(cardId)) return false;
        List<int> pieces = live.ActiveUnitIds(faction);
        string stamp = $"{live.GameTurn}/{live.TurnStep}/{string.Join(",", pieces.Select(id => live.ForUnit(id).CountryId))}";
        lock (Gate)
            if (Guarding.TryGetValue(cardId, out var known) && known.Stamp == stamp) return known.Guards;

        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        bool guards = StaticGameData.PlayableFactions
            .Where(f => StaticGameData.FactionTeamForFaction(f) != team)
            .Any(enemy => Answers(cardId, true, faction, enemy, pieces));
        lock (Gate) Guarding[cardId] = (stamp, guards);
        return guards;
    }

    /// <summary>Whether Response <paramref name="cardId"/> in hand, once down, would block or answer an enemy battle on a piece of <paramref name="faction"/>'s in <paramref name="spaces"/>.</summary>
    public static bool GuardsPieceIn(int cardId, Faction faction, ISet<int> spaces)
    {
        BoardState live = BoardState.Live;
        if (CardState.ForId(cardId)?.CardData?.Type != "RESPONSE" || !live.ForFaction(faction).Hand.Contains(cardId)) return false;
        List<int> pieces = live.ActiveUnitIds(faction).Where(id => spaces.Contains(live.ForUnit(id).CountryId)).ToList();
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        return pieces.Count > 0 && StaticGameData.PlayableFactions
            .Where(f => StaticGameData.FactionTeamForFaction(f) != team)
            .Any(enemy => Answers(cardId, true, faction, enemy, pieces));
    }

    /// <summary>The id of <paramref name="faction"/>'s vital sea (<see cref="VitalSeas"/>), or null when it has none.</summary>
    public static int? VitalSeaId(Faction faction) =>
        VitalSeas.TryGetValue(faction, out string sea) && CountryState.ForName(sea) is { } country ? country.Id : null;

    /// <summary>Whether an enemy piece stands in or next to <paramref name="faction"/>'s capital on the live board.</summary>
    public static bool CapitalThreatened(Faction faction)
    {
        if (FactionState.ForEnum(faction)?.FactionData.HomeSpaceCountryState is not { } home) return false;
        return AtCapital(faction, home.Id) || home.ConnectedCountryIds.Any(id => AtCapital(faction, id));
    }

    /// <summary>Whether <paramref name="countryId"/> is <paramref name="faction"/>'s capital or next to it, and holds an enemy piece.</summary>
    public static bool AtCapital(Faction faction, int countryId)
    {
        if (FactionState.ForEnum(faction)?.FactionData.HomeSpaceCountryState is not { } home) return false;
        if (countryId != home.Id && !home.ConnectedCountryIds.Contains(countryId)) return false;
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        return CountryState.ForId(countryId) is { } country
               && BoardState.Live.UnitsIn(country).Keys.Any(f => StaticGameData.FactionTeamForFaction(f) != team);
    }

    /// <summary>Every faction's traits and Focus enemy as they stand, for a save file (<see cref="SaveGame.AiTraits"/>).</summary>
    public static SavedBotTraits Snapshot()
    {
        lock (Gate)
            return new SavedBotTraits
            {
                Values = Values.ToDictionary(row => row.Key, row => new Dictionary<BotTrait, int>(row.Value)),
                Focus = FocusEnemies.ToDictionary(pair => pair.Key, pair => pair.Value.ToString()),
                Personas = BotPersonas.Snapshot(),
            };
    }

    /// <summary>Puts back the traits a save was made with; a save without them (null) leaves the current ones.</summary>
    public static void Restore(SavedBotTraits saved)
    {
        if (saved == null) return;
        BotPersonas.Restore(saved.Personas);
        lock (Gate)
        {
            foreach ((Faction faction, Dictionary<BotTrait, int> row) in saved.Values ?? new())
                if (Values.TryGetValue(faction, out var current))
                    foreach ((BotTrait trait, int value) in row) current[trait] = Math.Clamp(value, Min, Max);
            foreach ((Faction faction, string enemy) in saved.Focus ?? new())
                if (Enum.TryParse(enemy, out Faction parsed)) FocusEnemies[faction] = parsed;
        }
        DebugUtilities.PrintPeer("AI traits restored from the save: " + string.Join("; ", Values.Select(row =>
            $"{row.Key} {string.Join(" ", row.Value.Values)} focus {FocusEnemies.GetValueOrDefault(row.Key)}")));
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
            int value = Effective(faction, trait);
            double step = trait == BotTrait.Thrifty ? Neutral - value : value - Neutral;
            if (trait == BotTrait.Preparation && step > 0) step *= Math.Max(0, 1 - StatusShare(faction) / PreparedShare);
            if (trait == BotTrait.Focus && !NamesFocus(card, faction)) step = 0;
            steps += step;
        }
        // A defensive faction counts Defensive twice on a Response that guards one of its pieces already on the board.
        int defensive = Effective(faction, BotTrait.Defensive);
        if (defensive > Neutral && TagsOf(card).Contains(BotTrait.Defensive) && GuardsPiece(cardId, faction)) steps += defensive - Neutral;
        // An intruder at the capital or in the vital sea: a card that battles Navies (vital sea), or a Response that would cover
        // the capital once down, deals with it; pressed less once a Response on the table already covers it.
        bool vital = VitalSeaThreatened(faction);
        if (!vital && !CapitalThreatened(faction)) return steps * Weight;
        IReadOnlyList<BotTrait> tags = TagsOf(card);
        bool seaBattle = card.CardData?.Type == "SEA_BATTLE" || (tags.Contains(BotTrait.Aggressive) && tags.Contains(BotTrait.Naval));
        var (table, hand) = Cover(faction);
        double pressure = Pressure(faction, vital);
        bool answers = (vital && seaBattle) || (table.Count == 0 && hand.Contains(cardId));
        return steps * Weight + (answers ? pressure : 0);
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

/// <summary>The bots' traits as a save file keeps them (<see cref="BotTraits.Snapshot"/>, <see cref="BotTraits.Restore"/>).</summary>
public sealed class SavedBotTraits
{
    public Dictionary<Faction, Dictionary<BotTrait, int>> Values { get; set; } = new();
    /// <summary>Each faction's Focus enemy by name, so the file reads (and edits) as "GERMANY": "SOVIET".</summary>
    public Dictionary<Faction, string> Focus { get; set; } = new();
    /// <summary>Each faction's persona, agenda and own turns on it as "PersonaId/AgendaId/Turns" (BotPersonas); null in a save from before personas.</summary>
    public Dictionary<Faction, string> Personas { get; set; }
}
