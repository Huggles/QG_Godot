using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>What a card play is for: the kind of play a faction's traits roll each turn (<see cref="BotPurposes"/>).</summary>
public enum BotPurpose { Defend, Expand, Attack, Prepare, Economic }

/// <summary>
/// The order of authority in a Hard seat's card choice. First danger: a card that answers an enemy able to attack a held star,
/// the capital or the vital sea, else one that takes an empty star, is played whatever the traits say. Otherwise value
/// first: the search values the best cards, and only plays within a margin of the best stay (<see cref="MarginVp"/>,
/// <see cref="MarginShare"/>). Among those the traits roll a purpose, each weighted 3^(slider − 3) (<c>bot_purpose_step</c>),
/// and the best play of it is made; the purpose carries into the card's target prompt (<see cref="Fits"/>), so a Build Army
/// played to Defend is placed defensively. The traits choose between plays about as good, never a clearly worse one.
///
/// A card is for whatever its play does now, never fixed beforehand. A play read from its targets: a piece placed in a space
/// to hold, or between it and an enemy, is Defend, any other placed piece Expand; an enemy piece removed in or next to a space to hold is
/// Defend, any other Attack. Only a card without readable targets (Status, EW, Response, some Events) uses its
/// <c>Purposes</c> from QGData_Cards_V2.json, a Response only while it could fire; untagged, its type (Status Prepare, EW
/// Economic, Response Defend) and text. Reallocate serves what its fetches would do, each only while it stays within the
/// margin (bot_fetch_split). One with no purpose joins every list.
/// The other sliders (Naval, Focus, Opportunistic, Thrifty) still tilt the value within the list (<see cref="BotTraits.Bonus"/>).
/// <c>bot_purposes=all|none|AXIS|ALLIES</c>, all by default, wherever traits apply.
/// </summary>
public static class BotPurposes
{
    public static bool Applies(Faction faction) => BotTraits.Applies(faction) && BotSides.Includes("bot_purposes", "all", faction);

    /// <summary>How much more likely each slider step makes its purpose (<c>bot_purpose_step</c>, 3).</summary>
    public static double Step => CliArgs.GetDouble("bot_purpose_step", 3.0);

    private static readonly BotPurpose[] All = Enum.GetValues<BotPurpose>();
    private static readonly object Gate = new();
    private static readonly Dictionary<Faction, (int Turn, Choice Choice)> Carried = new();
    private static readonly Dictionary<Faction, string> TargetNotes = new();

    /// <summary>The spaces a faction must hold now (in danger), the empty stars it can build on now, and the enemy pieces' spaces.</summary>
    public sealed record Danger(HashSet<int> Hold, HashSet<int> Take, List<int> Enemies);

    /// <summary>
    /// A card's purposes now, whether it answers a danger or takes a free star, the cards it would fetch (Reallocate), and
    /// whether it joins every purpose's list (an untagged card with no purpose at all).
    /// </summary>
    public sealed record CardUse(HashSet<BotPurpose> Purposes, bool Holds, bool Takes, List<int> Plays, bool Free = false);

    /// <summary>What a card choice settled on, carried to that turn's target prompts and the AI PICK line.</summary>
    public sealed record Choice(BotPurpose Purpose, bool Danger, List<int> Shortlist, Dictionary<int, double> Penalty, Danger Board, string Summary);

    public static BotTrait TraitOf(BotPurpose purpose) => purpose switch
    {
        BotPurpose.Defend => BotTrait.Defensive,
        BotPurpose.Expand => BotTrait.Expansionism,
        BotPurpose.Attack => BotTrait.Aggressive,
        BotPurpose.Prepare => BotTrait.Preparation,
        _ => BotTrait.EconomicWarfare,
    };

    public static double Weight(Faction faction, BotPurpose purpose) =>
        Math.Pow(Step, BotTraits.Effective(faction, TraitOf(purpose)) - BotTraits.Neutral);

    /// <summary>
    /// The live board's dangers for <paramref name="faction"/>: its stars an enemy can attack (and that pay it), its capital
    /// while an enemy is in or next to it, its vital sea while an enemy Navy is in it; and the empty stars it can build on.
    /// </summary>
    public static Danger Read(Faction faction)
    {
        BoardAssessment board = BoardAssessment.For(faction);
        HashSet<int> hold = board.ThreatenedStarIds.Where(id => VpMath.VpDeltaOfRemoval(CountryState.ForId(id), faction) < 0).ToHashSet();
        if (BotTraits.CapitalThreatened(faction) && FactionState.ForEnum(faction)?.FactionData.HomeSpaceCountryState is { } home) hold.Add(home.Id);
        if (BotTraits.VitalSeaThreatened(faction) && BotTraits.VitalSeaId(faction) is int sea) hold.Add(sea);
        HashSet<int> take = board.TakeableStarIds.Where(id => VpMath.VpDeltaOfDeploy(CountryState.ForId(id), faction) > 0).ToHashSet();
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        return new Danger(hold, take, VpMath.EnemySpaces(team, BoardState.Live));
    }

    /// <summary>Whether <paramref name="countryId"/> is a space to hold or next to one.</summary>
    private static bool NearHold(int countryId, Danger danger) =>
        danger.Hold.Contains(countryId) || CountryState.ForId(countryId)?.ConnectedCountryIds.Any(danger.Hold.Contains) == true;

    /// <summary>
    /// Whether a piece placed at <paramref name="countryId"/> guards a space to hold: it is one, or it is next to one and
    /// closer than that space is to the enemy pieces nearest it (the threat), so it stands between them.
    /// </summary>
    private static bool Guards(int countryId, Danger danger)
    {
        if (danger.Hold.Contains(countryId)) return true;
        foreach (int hold in CountryState.ForId(countryId)?.ConnectedCountryIds.Where(danger.Hold.Contains) ?? Enumerable.Empty<int>())
        {
            int nearest = danger.Enemies.Select(enemy => MapDistance.Between(enemy, hold)).DefaultIfEmpty(MapDistance.Far).Min();
            if (danger.Enemies.Any(enemy => MapDistance.Between(enemy, hold) == nearest && MapDistance.Between(enemy, countryId) < nearest))
                return true;
        }
        return false;
    }

    /// <summary>What one outcome does for <paramref name="faction"/>, or null when it places or removes no piece of note.</summary>
    public static BotPurpose? Of(ChangeEvent outcome, Faction faction, Danger danger)
    {
        switch (outcome)
        {
            case DeployUnitChangeEvent deploy:
                return Guards(deploy.CountryId, danger) ? BotPurpose.Defend : BotPurpose.Expand;
            case RemoveUnitChangeEvent removal when EnemyAt(removal.UnitId, faction) is int at:
                return NearHold(at, danger) ? BotPurpose.Defend : BotPurpose.Attack;
            case BattleCountryChangeEvent:
                return BotPurpose.Attack;
            default:
                return null;
        }
    }

    /// <summary>Whether <paramref name="outcome"/> answers a danger (removes an enemy by a space to hold) or takes a free star.</summary>
    private static (bool Holds, bool Takes) Serves(ChangeEvent outcome, Faction faction, Danger danger) => outcome switch
    {
        RemoveUnitChangeEvent removal when EnemyAt(removal.UnitId, faction) is int at => (NearHold(at, danger), false),
        DeployUnitChangeEvent deploy => (false, danger.Take.Contains(deploy.CountryId)),
        _ => (false, false),
    };

    /// <summary>Where enemy piece <paramref name="unitId"/> stands on the live board, or null when it is no enemy's.</summary>
    private static int? EnemyAt(int unitId, Faction faction)
    {
        UnitState unit = UnitState.ForId(unitId);
        if (unit == null || StaticGameData.FactionTeamForFaction(unit.Faction) == StaticGameData.FactionTeamForFaction(faction)) return null;
        int at = BoardState.Live.ForUnit(unitId).CountryId;
        return at >= 0 ? at : null;
    }

    /// <summary>A card's purposes by its type and text alone, for a card that has no targets to read (or is fetched from the deck).</summary>
    public static HashSet<BotPurpose> ByType(CardState card)
    {
        HashSet<BotPurpose> purposes = new();
        switch (card?.CardData?.Type)
        {
            case "BUILD_ARMY" or "BUILD_NAVY": purposes.Add(BotPurpose.Expand); break;
            case "LAND_BATTLE" or "SEA_BATTLE": purposes.Add(BotPurpose.Attack); break;
            case "STATUS": purposes.Add(BotPurpose.Prepare); break;
            case "RESPONSE": purposes.Add(BotPurpose.Defend); break;
            case "EW": purposes.Add(BotPurpose.Economic); break;
            default:
                if (card == null) break;
                foreach (BotTrait trait in BotTraits.TagsOf(card))
                    foreach (BotPurpose purpose in All)
                        if (TraitOf(purpose) == trait) purposes.Add(purpose);
                break;
        }
        return purposes;
    }

    /// <summary>The purposes <paramref name="card"/> is tagged with in the card data, or null when it has none.</summary>
    public static HashSet<BotPurpose> Tagged(CardState card)
    {
        if (card?.CardData?.Purposes is not { Count: > 0 } names) return null;
        HashSet<BotPurpose> tagged = new();
        foreach (string name in names)
            if (Enum.TryParse(name, out BotPurpose purpose)) tagged.Add(purpose);
        return tagged;
    }

    /// <summary>A card's tagged purposes, else those of its type and text.</summary>
    public static HashSet<BotPurpose> TaggedOrByType(CardState card) => Tagged(card) ?? ByType(card);

    /// <summary>
    /// What playing <paramref name="cardId"/> now is for: what its first step's targets do, whatever its tags say. A card with
    /// no readable targets uses its tags (else its type's); a Response only while it can fire; a fetching card (Reallocate)
    /// serves what the cards it could fetch would do (<paramref name="fetch"/> false stops a fetch inside a fetch).
    /// </summary>
    public static CardUse Classify(int cardId, Faction faction, Danger danger, bool fetch = true)
    {
        CardState card = CardState.ForId(cardId);
        HashSet<BotPurpose> tagged = Tagged(card);
        string type = card?.CardData?.Type ?? "";
        // A card already beside the hand that plays another (Reallocate Resources, Conscription) is read by what it would fetch.
        bool activation = card?.IsPlayed == true && card.CardLogic?.IsPlayStepActivation == true;
        if (type is "STATUS" or "EW" && !activation) return new CardUse(tagged ?? ByType(card), false, false, null);
        if (type == "RESPONSE")
        {
            bool holds = danger.Hold.Count > 0 && BotTraits.GuardsPieceIn(cardId, faction, danger.Hold);
            bool fires = holds || BotTraits.GuardsPiece(cardId, faction) || DelayedCardValue.Of(cardId, faction) > 0;
            return new CardUse(fires ? tagged ?? ByType(card) : new HashSet<BotPurpose>(), holds, false, null);
        }

        HashSet<BotPurpose> read = new();
        bool hold = false, take = false;
        List<int> plays = ProjectionValuer.FirstOutcomes(cardId, faction, outcome =>
        {
            if (Of(outcome, faction, danger) is BotPurpose purpose) read.Add(purpose);
            var (h, t) = Serves(outcome, faction, danger);
            hold |= h;
            take |= t;
        });
        if (plays.Count > 0)
        {
            HashSet<BotPurpose> fetched = new();
            if (fetch) foreach (HashSet<BotPurpose> serves in FetchPurposes(plays, faction, danger).Values) fetched.UnionWith(serves);
            return new CardUse(fetched, false, false, plays);
        }
        if (read.Count > 0) return new CardUse(read, hold, take, null);
        HashSet<BotPurpose> fallback = tagged ?? ByType(card);
        return new CardUse(fallback, hold, take, null, Free: tagged == null && fallback.Count == 0);
    }

    /// <summary>A play this many VP below the best searched one still lets the traits choose it (<c>bot_purpose_margin</c>, 1).</summary>
    public static double MarginVp => CliArgs.GetDouble("bot_purpose_margin", 1.0);

    /// <summary>Or this share of the best play's value, when more (<c>bot_purpose_margin_share</c>, 0.15).</summary>
    public static double MarginShare => CliArgs.GetDouble("bot_purpose_margin_share", 0.15);

    /// <summary>
    /// The danger the card choice answers first, carried for this turn (<see cref="CarriedFor"/>): the cards among
    /// <paramref name="eligible"/> (option indexes not vetoed and valued) that answer a threat to a space to hold, else those
    /// taking a free star. Null when there is none; the choice is then by value, the traits rolling among the best (<see cref="Roll"/>).
    /// </summary>
    public static Choice ChooseDanger(BotDecision decision, IReadOnlyList<int> eligible)
    {
        Faction faction = decision.Faction;
        Danger danger = Read(faction);
        Dictionary<int, CardUse> uses = eligible.ToDictionary(i => i, i => Classify(decision.Options[i].Id, faction, danger));
        string Label(IEnumerable<int> spaces) => string.Join(", ", spaces.Select(id => CountryState.ForId(id)?.Label ?? id.ToString()));

        List<int> holds = eligible.Where(i => uses[i].Holds).ToList();
        if (holds.Count > 0)
            return Carry(faction, new Choice(BotPurpose.Defend, true, holds, new(), danger, $"purpose Defend (danger at {Label(danger.Hold)})"));
        List<int> takes = eligible.Where(i => uses[i].Takes).ToList();
        if (takes.Count > 0)
            return Carry(faction, new Choice(BotPurpose.Expand, true, takes, new(), danger, $"purpose Expand (free star {Label(danger.Take)})"));
        Clear(faction);
        return null;
    }

    /// <summary>
    /// Value first, then the traits: among <paramref name="near"/> (the searched plays within the margin of the best,
    /// <paramref name="best"/>), roll a purpose weighted 3^(slider − 3) from those they serve, and keep its plays. A card with
    /// no purpose at all joins every list; one fetching another is charged what fetching one of that purpose costs it. Null
    /// when the plays serve no purpose: the best play then stands. The choice is carried for this turn (<see cref="CarriedFor"/>).
    /// </summary>
    public static Choice Roll(BotDecision decision, IReadOnlyList<int> near, int searched, double best, double margin, Func<int, double> value)
    {
        Faction faction = decision.Faction;
        Danger danger = Read(faction);
        Dictionary<int, CardUse> uses = near.ToDictionary(i => i, i => Classify(decision.Options[i].Id, faction, danger));
        Dictionary<int, Dictionary<BotPurpose, double>> shortfalls = near.Where(i => uses[i].Plays is { Count: > 0 })
            .ToDictionary(i => i, i => FetchShortfalls(uses[i].Plays, faction, danger));
        // A fetching card is one play per fetch (bot_fetch_split): Reallocate offers Attack only if fetching a battle stays near the best.
        bool split = SplitsFetches(faction);
        bool Offers(int i, BotPurpose p) => uses[i].Purposes.Contains(p)
            && (!split || !shortfalls.TryGetValue(i, out var by) || value(i) - by.GetValueOrDefault(p) >= best - margin);
        List<BotPurpose> offered = All.Where(p => near.Any(i => Offers(i, p))).ToList();
        if (offered.Count == 0) { Clear(faction); return null; }
        double[] weights = offered.Select(p => Weight(faction, p)).ToArray();
        double roll = new Random(PimcSearch.Seed(faction) ^ 0x2545F491).NextDouble() * weights.Sum();
        int pick = 0;
        while (pick < offered.Count - 1 && roll >= weights[pick]) roll -= weights[pick++];
        BotPurpose purpose = offered[pick];

        List<int> shortlist = near.Where(i => Offers(i, purpose) || uses[i].Free).ToList();
        Dictionary<int, double> penalty = new();
        foreach (int i in shortlist)
            if (shortfalls.TryGetValue(i, out var by)) penalty[i] = by.GetValueOrDefault(purpose);
        string odds = string.Join(", ", offered.Select((p, k) => $"{p} {100 * weights[k] / weights.Sum():0}%"));
        // The fetches the split kept out of the roll: "Reallocate Resources not for Attack, 9.3 short".
        string dropped = string.Join("", shortfalls.SelectMany(s => uses[s.Key].Purposes.Where(p => !Offers(s.Key, p))
            .Select(p => $"; {decision.Options[s.Key].Label} not for {p}, {s.Value.GetValueOrDefault(p) - (value(s.Key) - (best - margin)):0.##} short")));
        return Carry(faction, new Choice(purpose, false, shortlist, penalty, danger,
            $"purpose {purpose} (rolled: {odds}; {near.Count} of {searched} plays within {margin:0.##} of the best {best:0.##}{dropped})"));
    }

    /// <summary>Whether a fetching card's purposes are checked per fetch against the margin (<c>bot_fetch_split</c>, all by default).</summary>
    public static bool SplitsFetches(Faction faction) => BotSides.Includes("bot_fetch_split", "all", faction);

    /// <summary>
    /// What a card that fetches another (Reallocate) loses, per purpose, when it must fetch one of it: its value is its best
    /// fetch, so the best fitting fetch falls short of it by this much. A purpose no valued fetch serves is left out. One
    /// projection per card name.
    /// </summary>
    private static Dictionary<BotPurpose, double> FetchShortfalls(List<int> plays, Faction faction, Danger danger)
    {
        List<(double Value, HashSet<BotPurpose> Serves)> fetches = new();
        foreach (var (play, serves) in FetchPurposes(plays.GroupBy(id => CardState.ForId(id)?.CardName).Select(g => g.First()), faction, danger))
            if (ProjectionValuer.ValuePlay(play, faction) is double value) fetches.Add((value, serves));
        if (fetches.Count == 0) return new();
        double best = fetches.Max(f => f.Value);
        return All.Where(p => fetches.Any(f => f.Serves.Contains(p)))
            .ToDictionary(p => p, p => best - fetches.Where(f => f.Serves.Contains(p)).Max(f => f.Value));
    }

    /// <summary>What each card a fetch could take would do if played now (read once per card name), as <see cref="Classify"/> reads it.</summary>
    public static Dictionary<int, HashSet<BotPurpose>> FetchPurposes(IEnumerable<int> plays, Faction faction, Danger danger)
    {
        Dictionary<int, HashSet<BotPurpose>> byCard = new();
        foreach (var group in plays.GroupBy(id => CardState.ForId(id)?.CardName))
        {
            HashSet<BotPurpose> serves = Classify(group.First(), faction, danger, fetch: false).Purposes;
            foreach (int play in group) byCard[play] = serves;
        }
        return byCard;
    }

    private static Choice Carry(Faction faction, Choice choice)
    {
        lock (Gate) Carried[faction] = (BoardState.Live.GameTurn, choice);
        return choice;
    }

    public static void Clear(Faction faction)
    {
        lock (Gate)
        {
            Carried.Remove(faction);
            TargetNotes.Remove(faction);
        }
    }

    /// <summary>The purpose <paramref name="faction"/> chose its card for on this turn, or null.</summary>
    public static Choice CarriedFor(Faction faction)
    {
        lock (Gate)
            return Carried.TryGetValue(faction, out var carried) && carried.Turn == BoardState.Live.GameTurn ? carried.Choice : null;
    }

    /// <summary>Remember how the carried purpose narrowed a target prompt, for its AI CHOICE line.</summary>
    public static void NoteTargets(Faction faction, string note)
    {
        lock (Gate) TargetNotes[faction] = note;
    }

    /// <summary>The note left by the last target prompt of <paramref name="faction"/>, cleared on reading; null when none.</summary>
    public static string TakeTargetNote(Faction faction)
    {
        lock (Gate)
        {
            if (!TargetNotes.Remove(faction, out string note)) return null;
            return note;
        }
    }

    /// <summary>Whether target outcome <paramref name="outcome"/> fits the carried <paramref name="choice"/>: serves its danger, or has its purpose.</summary>
    public static bool Fits(ChangeEvent outcome, Faction faction, Choice choice)
    {
        if (!choice.Danger) return Of(outcome, faction, choice.Board) == choice.Purpose;
        var (holds, takes) = Serves(outcome, faction, choice.Board);
        return choice.Purpose == BotPurpose.Defend ? holds : takes;
    }
}
