using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The threats a bot faction answers before anything else: an enemy piece at or next to its capital, an enemy Navy in its
/// vital sea, and the Response cards that would cover them. <see cref="Bonus"/> presses the cards that deal with an intruder,
/// on the hand's 1-10 scale; <see cref="BotDanger"/> reads the same threats for its danger-first card choice.
/// </summary>
public static class BotThreats
{
    private static readonly object Gate = new();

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

    /// <summary>
    /// What dealing with an intruder adds to <paramref name="cardId"/>, in points of the hand's 1-10 scale: a card that battles
    /// Navies while one is in the vital sea, or a Response that would cover the capital once down, gets <see cref="Pressure"/>.
    /// </summary>
    public static double Bonus(int cardId, Faction faction)
    {
        if (CardState.ForId(cardId) is not { } card) return 0;
        bool vital = VitalSeaThreatened(faction);
        if (!vital && !CapitalThreatened(faction)) return 0;
        var (table, hand) = Cover(faction);
        bool answers = (vital && BattlesNavies(card)) || (table.Count == 0 && hand.Contains(cardId));
        return answers ? Pressure(faction, vital) : 0;
    }

    /// <summary>Whether <paramref name="card"/> fights Navies: a Sea Battle, or a card whose text battles or eliminates a Navy.</summary>
    private static bool BattlesNavies(CardState card)
    {
        string type = card.CardData?.Type ?? "";
        string text = (card.CardData?.Text ?? "").ToLowerInvariant();
        // Reallocate Resources names Battles only as what it fetches: it is a card spent, nothing more.
        if (text.Contains("discard") && text.Contains("draw deck and play it")) return false;
        bool battles = type is "LAND_BATTLE" or "SEA_BATTLE" || text.Contains("eliminate") || text.Contains("battle");
        bool navies = type is "SEA_BATTLE" or "BUILD_NAVY" || text.Contains("navy") || text.Contains("navies");
        return battles && navies;
    }
}
