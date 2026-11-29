using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>What a card play is for: the kind of play a faction's traits roll each turn (<see cref="BotPurposes"/>).</summary>
public enum BotPurpose { Defend, Expand, Attack, Prepare, Economic }

/// <summary>
/// The order of authority in a Hard seat's card choice. First danger: a card that answers an enemy able to attack a held star,
/// the capital or the vital sea, else one that takes an empty star, is played whatever the traits say. Otherwise the traits
/// roll a purpose, each weighted 3^(slider − 3) (<c>bot_purpose_step</c>), so a 1 against a 5 comes up about once in 82 turns.
/// The search then picks the best card of that purpose, and the purpose carries into the card's target prompt
/// (<see cref="Fits"/>), so a Build Army played to Defend is placed defensively.
///
/// A play's purpose is what it does: a piece placed in or next to a space to hold is Defend, any other placed piece Expand;
/// an enemy piece removed in or next to a space to hold is Defend, any other Attack. Cards without targets go by type:
/// Status Prepare, EW Economic, Response Defend. A card with no purpose at all (a VP event) joins every purpose's list.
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

    /// <summary>The spaces a faction must hold now (in danger), and the empty stars it can build on now.</summary>
    public sealed record Danger(HashSet<int> Hold, HashSet<int> Take);

    /// <summary>A card's purposes, whether it answers a danger or takes a free star, and the cards it would fetch (Reallocate).</summary>
    public sealed record CardUse(HashSet<BotPurpose> Purposes, bool Holds, bool Takes, List<int> Plays);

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
        return new Danger(hold, take);
    }

    /// <summary>Whether <paramref name="countryId"/> is a space to hold or next to one.</summary>
    private static bool NearHold(int countryId, Danger danger) =>
        danger.Hold.Contains(countryId) || CountryState.ForId(countryId)?.ConnectedCountryIds.Any(danger.Hold.Contains) == true;

    /// <summary>What one outcome does for <paramref name="faction"/>, or null when it places or removes no piece of note.</summary>
    public static BotPurpose? Of(ChangeEvent outcome, Faction faction, Danger danger)
    {
        switch (outcome)
        {
            case DeployUnitChangeEvent deploy:
                return NearHold(deploy.CountryId, danger) ? BotPurpose.Defend : BotPurpose.Expand;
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

    /// <summary>What playing <paramref name="cardId"/> now could be for, read from its first step's outcomes.</summary>
    public static CardUse Classify(int cardId, Faction faction, Danger danger)
    {
        CardState card = CardState.ForId(cardId);
        string type = card?.CardData?.Type ?? "";
        if (type is "STATUS" or "EW") return new CardUse(ByType(card), false, false, null);
        if (type == "RESPONSE")
            return new CardUse(ByType(card), danger.Hold.Count > 0 && BotTraits.GuardsPieceIn(cardId, faction, danger.Hold), false, null);

        HashSet<BotPurpose> purposes = new();
        bool holds = false, takes = false;
        List<int> plays = ProjectionValuer.FirstOutcomes(cardId, faction, outcome =>
        {
            if (Of(outcome, faction, danger) is BotPurpose purpose) purposes.Add(purpose);
            var (h, t) = Serves(outcome, faction, danger);
            holds |= h;
            takes |= t;
        });
        if (plays.Count > 0)
        {
            foreach (int play in plays) purposes.UnionWith(ByType(CardState.ForId(play)));
            return new CardUse(purposes, false, false, plays);
        }
        if (purposes.Count == 0) purposes = ByType(card);
        return new CardUse(purposes, holds, takes, null);
    }

    /// <summary>
    /// The card choice's purpose for <paramref name="faction"/>. <paramref name="eligible"/> are the option indexes that are not
    /// vetoed and have a value, <paramref name="totals"/> their play and later value. Null when no purpose applies: the
    /// choice is then by value alone. The choice is carried for this turn (<see cref="CarriedFor"/>).
    /// </summary>
    public static Choice Choose(BotDecision decision, IReadOnlyList<int> eligible, IReadOnlyDictionary<int, double> totals)
    {
        Faction faction = decision.Faction;
        Danger danger = Read(faction);
        Dictionary<int, CardUse> uses = eligible.ToDictionary(i => i, i => Classify(decision.Options[i].Id, faction, danger));
        string Label(IEnumerable<int> spaces) => string.Join(", ", spaces.Select(id => CountryState.ForId(id)?.Label ?? id.ToString()));

        // 1. Danger: answer a threat to a space to hold, else take a free star.
        List<int> holds = eligible.Where(i => uses[i].Holds).ToList();
        if (holds.Count > 0)
            return Carry(faction, new Choice(BotPurpose.Defend, true, holds, new(), danger, $"purpose Defend (danger at {Label(danger.Hold)})"));
        List<int> takes = eligible.Where(i => uses[i].Takes).ToList();
        if (takes.Count > 0)
            return Carry(faction, new Choice(BotPurpose.Expand, true, takes, new(), danger, $"purpose Expand (free star {Label(danger.Take)})"));

        // 2. Roll a purpose among those with a card worth playing; a card without a purpose joins every list.
        List<int> worth = eligible.Where(i => totals[i] >= 0).ToList();
        List<BotPurpose> offered = All.Where(p => worth.Any(i => uses[i].Purposes.Contains(p))).ToList();
        if (offered.Count == 0) { Clear(faction); return null; }
        double[] weights = offered.Select(p => Weight(faction, p)).ToArray();
        double roll = new Random(PimcSearch.Seed(faction) ^ 0x2545F491).NextDouble() * weights.Sum();
        int pick = 0;
        while (pick < offered.Count - 1 && roll >= weights[pick]) roll -= weights[pick++];
        BotPurpose purpose = offered[pick];

        List<int> shortlist = worth.Where(i => uses[i].Purposes.Contains(purpose) || uses[i].Purposes.Count == 0).ToList();
        Dictionary<int, double> penalty = new();
        foreach (int i in shortlist)
            if (uses[i].Plays is { Count: > 0 } plays) penalty[i] = FetchShortfall(plays, purpose, faction);
        string odds = string.Join(", ", offered.Select((p, k) => $"{p} {100 * weights[k] / weights.Sum():0}%"));
        return Carry(faction, new Choice(purpose, false, shortlist, penalty, danger, $"purpose {purpose} (rolled: {odds})"));
    }

    /// <summary>
    /// What a card that fetches another (Reallocate) loses when it must fetch one of <paramref name="purpose"/>: its value is its
    /// best fetch, so the best fitting fetch falls short of it by this much. One projection per card name.
    /// </summary>
    private static double FetchShortfall(List<int> plays, BotPurpose purpose, Faction faction)
    {
        double best = double.NegativeInfinity, fitting = double.NegativeInfinity;
        foreach (int play in plays.GroupBy(id => CardState.ForId(id)?.CardName).Select(g => g.First()))
        {
            if (ProjectionValuer.ValuePlay(play, faction) is not double value) continue;
            best = Math.Max(best, value);
            if (ByType(CardState.ForId(play)).Contains(purpose)) fitting = Math.Max(fitting, value);
        }
        return double.IsNegativeInfinity(best) || double.IsNegativeInfinity(fitting) ? 0 : best - fitting;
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
