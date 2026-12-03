using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Danger first in a Hard seat's card choice: a card that answers an enemy able to attack a held star, the capital or the
/// vital sea is all that is compared, else one that takes an empty star; otherwise value decides (PreferValuableCardRule).
/// The danger carries into that card's target prompts (<see cref="Fits"/>), so a Build Army played to hold Moscow is placed
/// to hold it. <c>bot_danger=all|none|AXIS|ALLIES</c>, all by default.
/// </summary>
public static class BotDanger
{
    public static bool Applies(Faction faction) => BotSides.Includes("bot_danger", "all", faction);

    private static readonly object Gate = new();
    private static readonly Dictionary<Faction, (int Turn, Choice Choice)> Carried = new();
    private static readonly Dictionary<Faction, string> TargetNotes = new();

    /// <summary>The spaces a faction must hold now (in danger), the empty stars it can build on now, and the enemy pieces' spaces.</summary>
    public sealed record Danger(HashSet<int> Hold, HashSet<int> Take, List<int> Enemies);

    /// <summary>What a card choice answered (a space to hold, or a free star), carried to that turn's target prompts and the AI PICK line.</summary>
    public sealed record Choice(bool Holds, List<int> Shortlist, Danger Board, string Summary);

    /// <summary>
    /// The live board's dangers for <paramref name="faction"/>: its stars an enemy can attack (and that pay it), its capital
    /// while an enemy is in or next to it, its vital sea while an enemy Navy is in it; and the empty stars it can build on.
    /// </summary>
    public static Danger Read(Faction faction)
    {
        BoardAssessment board = BoardAssessment.For(faction);
        HashSet<int> hold = board.ThreatenedStarIds.Where(id => VpMath.VpDeltaOfRemoval(CountryState.ForId(id), faction) < 0).ToHashSet();
        if (BotThreats.CapitalThreatened(faction) && FactionState.ForEnum(faction)?.FactionData.HomeSpaceCountryState is { } home) hold.Add(home.Id);
        if (BotThreats.VitalSeaThreatened(faction) && BotThreats.VitalSeaId(faction) is int sea) hold.Add(sea);
        HashSet<int> take = board.TakeableStarIds.Where(id => VpMath.VpDeltaOfDeploy(CountryState.ForId(id), faction) > 0).ToHashSet();
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        return new Danger(hold, take, VpMath.EnemySpaces(team, BoardState.Live));
    }

    /// <summary>Whether <paramref name="countryId"/> is a space to hold or next to one.</summary>
    private static bool NearHold(int countryId, Danger danger) =>
        danger.Hold.Contains(countryId) || CountryState.ForId(countryId)?.ConnectedCountryIds.Any(danger.Hold.Contains) == true;

    /// <summary>
    /// Whether <paramref name="outcome"/> answers a danger (clears an enemy by a space to hold) or takes a free star. A star
    /// counts only while still free on the live board: a card's second deploy must not chase the star its first one took.
    /// </summary>
    private static (bool Holds, bool Takes) Serves(ChangeEvent outcome, Faction faction, Danger danger) => outcome switch
    {
        RemoveUnitChangeEvent removal when EnemyAt(removal.UnitId, faction) is int at => (NearHold(at, danger), false),
        DeployUnitChangeEvent deploy => (false, danger.Take.Contains(deploy.CountryId)
                                               && VpMath.VpDeltaOfDeploy(CountryState.ForId(deploy.CountryId), faction) > 0),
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

    /// <summary>
    /// Whether playing <paramref name="cardId"/> now answers a danger or takes a free star, read from what its first step's
    /// targets do; a Response by whether it would cover a piece on a space to hold. A Status, an EW card and a card that
    /// fetches another (Reallocate) answer neither.
    /// </summary>
    public static (bool Holds, bool Takes) Classify(int cardId, Faction faction, Danger danger)
    {
        CardState card = CardState.ForId(cardId);
        string type = card?.CardData?.Type ?? "";
        bool activation = card?.IsPlayed == true && card.CardLogic?.IsPlayStepActivation == true;
        if (type is "STATUS" or "EW" && !activation) return (false, false);
        if (type == "RESPONSE") return (danger.Hold.Count > 0 && BotThreats.GuardsPieceIn(cardId, faction, danger.Hold), false);

        bool hold = false, take = false;
        List<int> plays = ProjectionValuer.FirstOutcomes(cardId, faction, outcome =>
        {
            var (h, t) = Serves(outcome, faction, danger);
            hold |= h;
            take |= t;
        });
        return plays.Count > 0 ? (false, false) : (hold, take);
    }

    /// <summary>
    /// The danger the card choice answers first, carried for this turn (<see cref="CarriedFor"/>): the cards among
    /// <paramref name="eligible"/> (option indexes not vetoed and valued) that answer a threat to a space to hold, else those
    /// taking a free star. Null when there is none; the choice is then by value.
    /// </summary>
    public static Choice ChooseDanger(BotDecision decision, IReadOnlyList<int> eligible)
    {
        Faction faction = decision.Faction;
        Danger danger = Read(faction);
        Dictionary<int, (bool Holds, bool Takes)> uses = eligible.ToDictionary(i => i, i => Classify(decision.Options[i].Id, faction, danger));
        string Label(IEnumerable<int> spaces) => string.Join(", ", spaces.Select(id => CountryState.ForId(id)?.Label ?? id.ToString()));

        List<int> holds = eligible.Where(i => uses[i].Holds).ToList();
        if (holds.Count > 0) return Carry(faction, new Choice(true, holds, danger, $"danger at {Label(danger.Hold)}"));
        List<int> takes = eligible.Where(i => uses[i].Takes).ToList();
        if (takes.Count > 0) return Carry(faction, new Choice(false, takes, danger, $"free star {Label(danger.Take)}"));
        Clear(faction);
        return null;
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

    /// <summary>The danger <paramref name="faction"/> chose its card for on this turn, or null.</summary>
    public static Choice CarriedFor(Faction faction)
    {
        lock (Gate)
            return Carried.TryGetValue(faction, out var carried) && carried.Turn == BoardState.Live.GameTurn ? carried.Choice : null;
    }

    /// <summary>Remember how the carried danger narrowed a target prompt, for its AI CHOICE line.</summary>
    public static void NoteTargets(Faction faction, string note)
    {
        lock (Gate) TargetNotes[faction] = note;
    }

    /// <summary>The note left by the last target prompt of <paramref name="faction"/>, cleared on reading; null when none.</summary>
    public static string TakeTargetNote(Faction faction)
    {
        lock (Gate) return TargetNotes.Remove(faction, out string note) ? note : null;
    }

    /// <summary>Whether target outcome <paramref name="outcome"/> answers the carried <paramref name="choice"/>'s danger.</summary>
    public static bool Fits(ChangeEvent outcome, Faction faction, Choice choice)
    {
        var (holds, takes) = Serves(outcome, faction, choice.Board);
        return choice.Holds ? holds : takes;
    }
}
