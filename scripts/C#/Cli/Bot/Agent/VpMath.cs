using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The game's own victory-point formula, exposed so the bot can value a board position and the CHANGE a
/// candidate move would make to it.
///
/// **This is a mirror of <see cref="StepRules.AddVictoryPoints"/> and must not drift
/// from it.** That method is the authority; if its formula changes, this file is wrong until it is
/// changed too. Nothing here mutates state or draws from any RNG stream.
///
/// The formula it mirrors is <c>Math.Max(3 - cs.Units.Keys.Count, 1)</c>, paid once per turn for every
/// supply country a faction occupies. Two properties of it drive the whole design:
///
///  - **It is exact and cheap.** The bot does not need to estimate positional value; it can compute the
///    actual number the game will pay. No heuristic, no tuning constant, no search.
///  - **It is LOCAL.** <see cref="CountryState.Units"/> is keyed by faction, so the payout for a country
///    depends only on who is standing in that one country. A deploy or a battle changes exactly one
///    country's occupancy, so the team-VP delta of a candidate move is an O(occupants ≤ 3) recompute of
///    that single country — not a sweep of the board.
///
/// **The occupant count is never zero, and that is easy to get wrong.** The scoring loop walks
/// <see cref="FactionState.OccupiedCountryIds"/>, which is built from the faction's own active units, so
/// every country it scores already counts that faction as an occupant. The real payouts are therefore:
///
/// <code>
///   occupants   VP each   team total
///       1          2           2
///       2          1           2
///       3          1           3
/// </code>
///
/// A solo star pays **2**, not 3. And joining a teammate's star is **team-neutral** — the newcomer gains
/// 1 while the teammate drops from 2 to 1 — so it is a wasted unit, not a small gain. Both of those read
/// the other way round in <see cref="PreferSupplyStarDeployRule"/>'s doc-comment, which derives its
/// weights from a 3/2 payout that cannot occur. Computing the number instead of deriving it by hand is
/// the point of this class.
/// </summary>
public static class VpMath
{
    /// <summary>
    /// What <paramref name="country"/> pays <paramref name="faction"/> per turn, right now.
    /// Zero unless it is a supply country the faction actually occupies.
    /// </summary>
    public static int StarVp(CountryState country, Faction faction)
    {
        if (country == null || !country.Units.ContainsKey(faction)) return 0;
        return BoardState.Live.IsSupplySpace(country, faction) ? PayoutFor(country.Units.Count) : 0;
    }

    /// <summary>
    /// What <paramref name="country"/> pays <paramref name="team"/> per turn, summed over however many of
    /// its factions are standing there.
    ///
    /// A country locks to its first occupier's team (<see cref="CountryState.OccupyingTeam"/>), so in
    /// practice this is either the whole payout or nothing. It is still written as a sum so the caller
    /// does not have to know that, and so a rules change that permitted mixed occupancy would not quietly
    /// make this wrong.
    /// </summary>
    public static int TeamStarVpAt(CountryState country, FactionTeam team)
        => country == null ? 0 : TeamStarVpAt(country, country.Units, team, BoardState.Live);

    /// <summary>
    /// As above, for occupants from <paramref name="board"/> (a fork). Each occupant on the team is paid only where the space
    /// is a Supply space for it (<see cref="BoardState.IsSupplySpace"/>): Scorched Earth denies Ukraine to the Axis.
    /// </summary>
    public static int TeamStarVpAt(CountryState country, IReadOnlyDictionary<Faction, int> units, FactionTeam team, BoardState board)
    {
        if (country == null || units == null || units.Count == 0) return 0;
        return PaidOnTeam(country, units, team, board) * PayoutFor(units.Count);
    }

    /// <summary>
    /// The change to <paramref name="faction"/>'s TEAM per-turn VP if it gained a unit in
    /// <paramref name="country"/>.
    ///
    /// Zero when the faction is already there: a deploy onto a country you occupy is a real, reactable
    /// event (see <see cref="CountryState.CanBuild"/>) but the board — and so the payout — is unchanged.
    ///
    /// Assumes the deploy is legal; legality is the offer set's job, never this class's.
    /// </summary>
    public static int VpDeltaOfDeploy(CountryState country, Faction faction, BoardState board)
    {
        if (country == null) return 0;
        Dictionary<Faction, int> units = board.UnitsIn(country);
        if (units.ContainsKey(faction)) return 0;
        bool pays = board.IsSupplySpace(country, faction);
        if (units.Count == 0 && !pays) return 0;

        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        int before = TeamStarVpAt(country, units, team, board);
        int after = (PaidOnTeam(country, units, team, board) + (pays ? 1 : 0)) * PayoutFor(units.Count + 1);
        return after - before;
    }

    /// <summary>
    /// The most per-turn VP <paramref name="faction"/>'s team could add with one build on
    /// <paramref name="board"/>: the best <see cref="VpDeltaOfDeploy(CountryState, Faction, BoardState)"/>
    /// over the spaces it may build in now. How close its pieces stand to income it does not have yet.
    /// </summary>
    public static int BestBuildVp(Faction faction, BoardState board)
    {
        int best = 0;
        foreach (CountryState country in board.BuildableLand(faction).Concat(board.BuildableSea(faction)))
            best = Math.Max(best, VpDeltaOfDeploy(country, faction, board));
        return best;
    }

    /// <summary>
    /// The VP <paramref name="team"/> could add with one build per member, each space counted once, each build's per-turn VP
    /// counted for the rounds the space stays out of enemy reach: the spaces from the nearest enemy piece to it, both ends
    /// counted (Japan in China is India, South East Asia, China: 3), at most <paramref name="horizon"/>. The best builds are
    /// matched greedily, a member and a space used at most once, so a star two teammates both reach counts once.
    /// </summary>
    public static int TeamBuildReachVp(FactionTeam team, BoardState board, int horizon)
    {
        // Loops and one sort: the queries this replaced were most of what a bot valuation allocated.
        List<(Faction Member, int CountryId, int Vp)> builds = new();
        List<CountryState> countries = CountryState.AllCountryStates;
        List<int> enemies = null;
        foreach (Faction member in StaticGameData.FactionsForTeam(team))
        {
            if (FactionState.ForEnum(member) == null) continue;
            foreach (CountryState country in countries)
                if ((board.HasTags(country, BoardState.BuildableLandTags, member) || board.HasTags(country, BoardState.BuildableSeaTags, member))
                    && VpDeltaOfDeploy(country, member, board) is > 0 and int vp)
                {
                    enemies ??= EnemySpaces(team, board);
                    builds.Add((member, country.Id, vp * RoundsOutOfReach(country.Id, enemies, horizon)));
                }
        }
        if (builds.Count == 0) return 0;

        // Most VP first, then member and space: a key no two builds share, so the order is fixed.
        builds.Sort(ByVpThenMemberThenCountry);
        List<Faction> built = new();
        List<int> taken = new();
        int total = 0;
        foreach (var build in builds)
            if (!built.Contains(build.Member) && !taken.Contains(build.CountryId))
            {
                built.Add(build.Member);
                taken.Add(build.CountryId);
                total += build.Vp;
            }
        return total;
    }

    /// <summary>The spaces <paramref name="team"/>'s enemies have pieces in on <paramref name="board"/>.</summary>
    internal static List<int> EnemySpaces(FactionTeam team, BoardState board)
    {
        List<int> spaces = new();
        foreach (Faction enemy in StaticGameData.FactionsForTeam(StaticGameData.OpponentTeam(team)))
            if (FactionState.ForEnum(enemy) != null)
                foreach (int unitId in board.ActiveUnitIds(enemy))
                    if (board.ForUnit(unitId).CountryId is >= 0 and int at && !spaces.Contains(at)) spaces.Add(at);
        return spaces;
    }

    /// <summary>The spaces from the nearest enemy piece to <paramref name="countryId"/>, both ends counted, at most <paramref name="horizon"/>.</summary>
    private static int RoundsOutOfReach(int countryId, List<int> enemies, int horizon)
    {
        int nearest = MapDistance.Far;
        foreach (int at in enemies) nearest = Math.Min(nearest, MapDistance.Between(at, countryId));
        return nearest >= MapDistance.Far ? horizon : Math.Min(nearest + 1, horizon);
    }

    private static readonly Comparison<(Faction Member, int CountryId, int Vp)> ByVpThenMemberThenCountry = (a, b) =>
        a.Vp != b.Vp ? b.Vp.CompareTo(a.Vp)
        : a.Member != b.Member ? a.Member.CompareTo(b.Member)
        : a.CountryId.CompareTo(b.CountryId);

    /// <inheritdoc cref="VpDeltaOfDeploy(CountryState, Faction, BoardState)"/>
    /// <remarks>On the live board.</remarks>
    public static int VpDeltaOfDeploy(CountryState country, Faction faction) => VpDeltaOfDeploy(country, faction, BoardState.Live);

    /// <summary>
    /// The change to <paramref name="faction"/>'s TEAM per-turn VP if its unit left
    /// <paramref name="country"/> — whether removed by a battle, by supply, or by a card.
    ///
    /// The sign is always "what this does to that faction's own team", so removing your own unit returns
    /// a negative number and a caller weighing an attack on an enemy star wants the negation of this.
    /// Stating it once here is cheaper than every caller re-deciding which way is up.
    /// </summary>
    public static int VpDeltaOfRemoval(CountryState country, Faction faction)
    {
        if (country == null || !country.Units.ContainsKey(faction)) return 0;

        BoardState board = BoardState.Live;
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        int before = TeamStarVpAt(country, country.Units, team, board);

        int occupantsAfter = country.Units.Count - 1;
        int paidAfter = PaidOnTeam(country, country.Units, team, board) - (board.IsSupplySpace(country, faction) ? 1 : 0);
        int after = paidAfter <= 0 || occupantsAfter <= 0 ? 0 : paidAfter * PayoutFor(occupantsAfter);

        return after - before;
    }

    /// <summary>
    /// Everything <paramref name="team"/> currently earns per turn: supply stars plus status cards.
    ///
    /// A board sweep, unlike the delta helpers — for the periodic assessment, not for scoring a candidate
    /// option.
    /// </summary>
    public static int TeamVpRate(FactionTeam team)
        => SupplyStarVpRate(team) + StatusCardVpRate(team);

    /// <summary>
    /// The board half of <see cref="TeamVpRate"/>: supply stars only, no cards.
    ///
    /// Walks countries rather than each faction's OccupiedCountryIds so a shared star is visited once and
    /// its payout is computed once.
    /// </summary>
    public static int SupplyStarVpRate(FactionTeam team) => SupplyStarVpRate(team, BoardState.Live);

    /// <summary>
    /// The board half of the rate on <paramref name="board"/>. Only units in supply count: every
    /// faction's supply step removes the rest before its victory step scores. A supplied unit on a space
    /// that is no Supply space for it (Ukraine under Scorched Earth, fed from Eastern Europe) earns nothing.
    /// </summary>
    public static int SupplyStarVpRate(FactionTeam team, BoardState board)
    {
        List<CountryState> countries = CountryState.AllCountryStates;
        if (countries == null) return 0;

        int total = 0;
        Dictionary<Faction, int> supplied = new();
        for (int i = 0; i < countries.Count; i++)
        {
            CountryState country = countries[i];
            if (country == null || !MayPay(country, board)) continue;

            supplied.Clear();
            foreach (KeyValuePair<Faction, int> occupant in board.UnitsIn(country))
                if (UnitState.ForId(occupant.Value) is { } unit && board.InSupply(unit))
                    supplied[occupant.Key] = occupant.Value;
            total += TeamStarVpAt(country, supplied, team, board);
        }
        return total;
    }

    /// <summary>
    /// The status-card half of <see cref="TeamVpRate"/>.
    ///
    /// **The one place in the bot's agent layer that reads anything card-derived**, deliberately isolated
    /// to a single method: the card system is being reworked, and this is the only seam that rework has to
    /// touch here. It cannot simply be dropped — twelve status cards implement
    /// <see cref="IVPModifier"/> and a VP rate that ignored them would be wrong by a wide margin on a
    /// developed board.
    ///
    /// Each modifier is guarded individually. <see cref="IVPModifier.AddVictoryPoints"/> is a pure query
    /// in every current implementation, but it is card-authored code reading live state (indexing a
    /// scoring-country list, dereferencing FactionData), so one card throwing must cost its own
    /// contribution and nothing else. Silently returning a slightly low rate is a bad answer; aborting
    /// the prompt over a display-detail exception is a worse one.
    /// </summary>
    /// <summary>
    /// Supply-star VP the team collects over <paramref name="horizon"/> rounds, less <paramref name="threatRounds"/>
    /// rounds of a star's income where an enemy can attack it: what losing it and winning it back would cost.
    /// </summary>
    public static double SupplyStarVpHeld(FactionTeam team, BoardState board, int horizon, double threatRounds)
    {
        List<CountryState> countries = CountryState.AllCountryStates;
        if (countries == null) return 0;

        List<Faction> enemies = StaticGameData.FactionsForTeam(StaticGameData.OpponentTeam(team))
            .Where(f => FactionState.ForEnum(f) != null).ToList();
        double total = 0;
        Dictionary<Faction, int> supplied = new();
        foreach (CountryState country in countries)
        {
            if (country == null || !MayPay(country, board)) continue;

            supplied.Clear();
            foreach (KeyValuePair<Faction, int> occupant in board.UnitsIn(country))
                if (UnitState.ForId(occupant.Value) is { } unit && board.InSupply(unit))
                    supplied[occupant.Key] = occupant.Value;
            int vp = TeamStarVpAt(country, supplied, team, board);
            if (vp == 0) continue;

            total += vp * (horizon - Math.Min(threatRounds * ThreatShare(board, country, team, enemies), horizon));
        }
        return total;
    }

    /// <summary>Of a threat to a star, what is left when the star's team can attack every piece making it first (<c>bot_threat_exposed</c>, 0.5).</summary>
    public static double ExposedThreat => CliArgs.GetDouble("bot_threat_exposed", 0.5);

    /// <summary>
    /// How much of a threat to <paramref name="star"/> counts: 0 when no enemy can attack it, 1 when one can, and
    /// <see cref="ExposedThreat"/> when <paramref name="team"/> can attack every enemy piece next to it first (an Army in
    /// the Balkans, between Germany and Italy, may well be gone before it battles either).
    /// </summary>
    private static double ThreatShare(BoardState board, CountryState star, FactionTeam team, List<Faction> enemies)
    {
        List<Faction> defenders = StaticGameData.FactionsForTeam(team);
        bool threatened = false;
        foreach (Faction enemy in enemies)
        {
            if (!board.CanAttack(enemy, star)) continue;
            threatened = true;
            IReadOnlyList<int> ids = board.AdjacentIdsToRead(enemy, star);
            for (int i = 0; i < ids.Count; i++)
                if (CountryState.ForId(ids[i]) is { } from && board.UnitsIn(from).TryGetValue(enemy, out int unitId)
                    && UnitState.ForId(unitId) is { } unit && board.InSupply(unit) && !TeamCanAttack(board, defenders, from))
                    return 1;
        }
        return threatened ? ExposedThreat : 0;
    }

    private static bool TeamCanAttack(BoardState board, List<Faction> team, CountryState country)
    {
        foreach (Faction member in team)
            if (FactionState.ForEnum(member) != null && board.CanAttack(member, country)) return true;
        return false;
    }

    public static int StatusCardVpRate(FactionTeam team) => StatusCardVpRate(team, BoardState.Live);

    /// <summary>The status-card half of the rate on <paramref name="board"/>.</summary>
    public static int StatusCardVpRate(FactionTeam team, BoardState board)
    {
        int total = 0;
        foreach (IVPModifier modifier in ModifierRegistry.GetAll<IVPModifier>())
        {
            if (StaticGameData.FactionTeamForFaction(modifier.Faction) != team) continue;

            try { total += modifier.AddVictoryPoints(board)?.VictoryPoints ?? 0; }
            catch { /* see summary: one card's failure costs one card's points */ }
        }
        return total;
    }

    /// <summary>
    /// The status-card rate from <paramref name="board"/>'s own Status piles rather than the live
    /// registry, so a Status card the valuer played onto a fork counts. Guarded per card like the above.
    /// </summary>
    public static int StatusCardVpRateOn(FactionTeam team, BoardState board)
    {
        int total = 0;
        foreach (Faction member in StaticGameData.FactionsForTeam(team))
        {
            if (FactionState.ForEnum(member) == null) continue;
            foreach (int cardId in board.ForFaction(member).Status)
            {
                if (CardState.ForId(cardId)?.CardLogic is not IVPModifier modifier) continue;
                try { total += modifier.AddVictoryPoints(board)?.VictoryPoints ?? 0; }
                catch { /* one card's failure costs one card's points */ }
            }
        }
        return total;
    }

    /// <summary>
    /// The payout formula itself, for a country held by <paramref name="occupantCount"/> distinct
    /// factions. Kept in one place so every helper above shares it verbatim.
    /// </summary>
    private static int PayoutFor(int occupantCount) => Math.Max(3 - occupantCount, 1);

    /// <summary>How many of the occupants on <paramref name="team"/> <paramref name="country"/> is a Supply space for, so pays.</summary>
    private static int PaidOnTeam(CountryState country, IReadOnlyDictionary<Faction, int> units, FactionTeam team, BoardState board)
    {
        int count = 0;
        foreach (Faction occupant in units.Keys)
            if (StaticGameData.FactionTeamForFaction(occupant) == team && board.IsSupplySpace(country, occupant)) count++;
        return count;
    }

    /// <summary>Whether <paramref name="country"/> could pay anyone: a printed star, or any space while a card adds Supply spaces.</summary>
    private static bool MayPay(CountryState country, BoardState board) =>
        country.IsSupply || board.Modifiers<ISupplySpaceModifier>().Any();
}
