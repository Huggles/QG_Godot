using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The rule questions a board can answer about itself: occupancy, adjacency, supply, buildability,
/// battle targets, the unit pool and the card piles. The state objects' own methods (CountryState.CanBuild
/// and friends) forward here with <see cref="Live"/>, so the live game and a fork share one definition.
///
/// Identity and topology come from the state objects — a CountryState is "the country" — and every
/// changing value is read from this board through <see cref="Of(CountryState)"/> and its overloads.
/// </summary>
public sealed partial class BoardState
{
    // ── Records by identity ─────────────────────────────────────────────────
    // The live board short-circuits to the object's own record, which keeps the calculator's hot
    // paths at the field reads they were before.

    public CountryRecord Of(CountryState country) => _source != null ? country.Record : _countries[country.Id];
    public UnitRecord Of(UnitState unit) => _source != null ? unit.Record : _units[unit.Id];
    // Static factories with the state passed as an argument: a capturing lambda allocated a closure on
    // every call, live board included, and the calculator makes these calls by the hundred thousand.
    public CardRecord Of(CardState card) =>
        _source != null ? card.Record : _cards.GetOrAdd(card.Id, static (_, c) => c.Record.Clone(), card);
    public StraitRecord Of(StraightState strait) => _source != null ? strait.Record : _straits[strait.ControllingCountryId];
    /// <summary>A step's record to WRITE: on a fork, copied in from the live step first (copy-on-write). Reads use <see cref="IsStepExecutable"/>.</summary>
    public StepRecord Of(CardStep step) =>
        _source != null ? step.Record : _steps.GetOrAdd(step.Id, static (_, s) => s.Record.Clone(), step);

    /// <summary>Whether <paramref name="step"/> could run on this board, read without copying it into a fork.</summary>
    public bool IsStepExecutable(CardStep step) => ReadStep(step).Tags.HasForAny(Tag.IsExecutable);

    /// <summary>A step's record for reading only: this fork's copy if it wrote one, otherwise the live step's. Never write to it.</summary>
    private StepRecord ReadStep(CardStep step) =>
        _source == null && _steps.TryGetValue(step.Id, out StepRecord own) ? own : step.Record;

    // ── Occupancy ───────────────────────────────────────────────────────────

    public Dictionary<Faction, int> UnitsIn(CountryState country) => Of(country).Units;

    /// <summary>
    /// The team holding a country. A country locks to its first occupier's team, so any occupant
    /// answers it, and this avoids materialising the occupant list on the CanBuild hot path.
    /// </summary>
    public FactionTeam OccupyingTeam(CountryState country)
    {
        foreach (Faction occupant in Of(country).Units.Keys)
            return StaticGameData.FactionTeamForFaction(occupant);
        return FactionTeam.NONE;
    }

    public bool IsEmpty(CountryState country) => Of(country).Units.Count == 0;
    public bool HasUnit(Faction faction, CountryState country) => Of(country).Units.ContainsKey(faction);

    public bool CanRecruit(Faction faction, CountryState country)
    {
        FactionTeam occupying = OccupyingTeam(country);
        return occupying == FactionTeam.NONE || occupying == StaticGameData.FactionTeamForFaction(faction);
    }

    public bool HasHarbor(Faction faction, CountryState country)
    {
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        List<CountryState> neighbours = country.ConnectedCountryStates;
        for (int i = 0; i < neighbours.Count; i++)
            if (neighbours[i].IsLand && OccupyingTeam(neighbours[i]) == team) return true;
        return false;
    }

    // ── Adjacency ───────────────────────────────────────────────────────────

    /// <summary>
    /// A strait belongs to its controlling country's team, and to the Allies while that is empty — unless
    /// a card in play decides it (<see cref="ForcedStraitController"/>).
    /// </summary>
    public FactionTeam StraitController(StraightState strait)
    {
        if (ForcedStraitController(strait) is { } forced) return forced;
        FactionTeam team = OccupyingTeam(strait.ControllingCountryState);
        return team == FactionTeam.NONE ? FactionTeam.ALLIES : team;
    }

    /// <summary>The team an IStraitControlModifier card gives <paramref name="strait"/>, or null when none has a say (always, in the base game).</summary>
    public FactionTeam? ForcedStraitController(StraightState strait)
    {
        foreach (IStraitControlModifier modifier in Modifiers<IStraitControlModifier>())
            if (modifier.StraitControl(strait) is { } team) return team;
        return null;
    }

    public bool IsStraitControlledBy(StraightState strait, Faction faction) =>
        StraitController(strait) == StaticGameData.FactionTeamForFaction(faction);

    /// <summary>
    /// The neighbours a faction can reach from a country: all of them, less any strait the enemy holds,
    /// plus any an IAdjacencyModifier card adds for it (none in the base game).
    /// </summary>
    public List<int> AdjacentCountryIds(Faction faction, CountryState country)
    {
        List<int> ids = MapAdjacentCountryIds(faction, country);
        foreach (IAdjacencyModifier modifier in Modifiers<IAdjacencyModifier>())
            foreach (int id in modifier.ExtraAdjacentCountryIds(faction, country))
                if (!ids.Contains(id)) ids.Add(id);
        return ids;
    }

    /// <summary>
    /// <see cref="AdjacentCountryIds"/> for a caller that only reads it: the map's own list, never to be changed,
    /// when no strait borders the country and no card adds a neighbour. The tag passes ask this for every
    /// country on every fork, and a fresh list each time was most of what they allocated.
    /// </summary>
    public IReadOnlyList<int> AdjacentIdsToRead(Faction faction, CountryState country) =>
        country.ControlledByStraightStates.Count == 0 && !AnyRegistered<IAdjacencyModifier>()
            ? country.ConnectedCountryIds
            : AdjacentCountryIds(faction, country);

    /// <summary>Whether any registered modifier is a <typeparamref name="T"/>, ignored or not, without allocating.</summary>
    private bool AnyRegistered<T>() where T : IModifier
    {
        IReadOnlyList<IModifier> modifiers = _source != null ? ModifierRegistry.Registered : _modifiers;
        for (int i = 0; i < modifiers.Count; i++)
            if (modifiers[i] is T) return true;
        return false;
    }

    private List<int> MapAdjacentCountryIds(Faction faction, CountryState country)
    {
        List<StraightState> straits = country.ControlledByStraightStates;
        if (straits.Count == 0) return new List<int>(country.ConnectedCountryIds);

        List<int> ids = new(country.ConnectedCountryIds.Count);
        foreach (CountryState neighbour in country.ConnectedCountryStates)
            if (!StraitBlocks(straits, faction, country, neighbour)) ids.Add(neighbour.Id);
        return ids;
    }

    /// <summary>Whether an enemy-held strait cuts the crossing from <paramref name="country"/> to <paramref name="neighbour"/>.</summary>
    private bool StraitBlocks(List<StraightState> straits, Faction faction, CountryState country, CountryState neighbour)
    {
        for (int i = 0; i < straits.Count; i++)
            if (!IsStraitControlledBy(straits[i], faction) && straits[i].IsForIds(country.Id, neighbour.Id)) return true;
        return false;
    }

    public List<CountryState> AdjacentCountryStates(Faction faction, CountryState country) =>
        CountryState.ForIds(AdjacentCountryIds(faction, country));

    // ── Units and supply ────────────────────────────────────────────────────

    public int CountryOf(UnitState unit) => Of(unit).CountryId;

    /// <summary>The country a unit stands in on this board, or null while it is in the pool.</summary>
    public CountryState CountryStateOf(UnitState unit) => CountryOf(unit) is >= 0 and var id ? CountryState.ForId(id) : null;

    /// <summary>The faction's units on the board, as objects.</summary>
    public List<UnitState> ActiveUnits(Faction faction) => UnitState.ForIds(ActiveUnitIds(faction));
    public bool IsDeployed(UnitState unit) => Of(unit).CountryId >= 0;

    /// <summary>In supply as of this board's last tag pass, or granted supply for the turn.</summary>
    public bool InSupply(UnitState unit)
    {
        UnitRecord record = Of(unit);
        if (record.SuppliedForTurn) return true;
        // On a fork, from the masks: an Air Force shares its faction's supplied Army or Navy's space.
        if (ReadsMasks) return record.CountryId >= 0 && _masks.Supplied[(int)unit.Faction].Has(record.CountryId);
        return record.Tags.Has(Tag.InSupply, unit.Faction);
    }

    public bool ImmuneForTurn(UnitState unit) => Of(unit).ImmuneForTurn;

    /// <summary>
    /// The faction's Armies and Navies on the board, in ownership order. Air Forces are left out: they
    /// never occupy, supply, battle or score, so every rule that walks a faction's units means its
    /// ground units — see <see cref="ActiveAirForceIds"/> for the others.
    /// </summary>
    public List<int> ActiveUnitIds(Faction faction)
    {
        List<int> active = new();
        foreach (int unitId in FactionState.ForEnum(faction).AllUnits)
        {
            UnitState unit = UnitState.ForId(unitId);
            if (!unit.IsAirForce && CountryOf(unit) >= 0) active.Add(unitId);
        }
        return active;
    }

    // ── Air Forces ──────────────────────────────────────────────────────────
    //
    // An Air Force stands in a space with its own faction's Army or Navy, at most one per faction per
    // space. It is NOT in CountryRecord.Units, which holds the ground piece that occupies the space, so
    // occupancy, battle targets, supply paths and scoring never see it; where it is comes from its own
    // UnitRecord.CountryId, which the sync hash and snapshots already cover.

    /// <summary>The faction's Air Forces on the board, in ownership order.</summary>
    public List<int> ActiveAirForceIds(Faction faction)
    {
        List<int> active = new();
        FactionState factionState = FactionState.ForEnum(faction);
        if (factionState == null) return active;
        foreach (int unitId in factionState.AllUnits)
        {
            UnitState unit = UnitState.ForId(unitId);
            if (unit.IsAirForce && CountryOf(unit) >= 0) active.Add(unitId);
        }
        return active;
    }

    /// <summary>The faction's Air Force in <paramref name="country"/>, or -1.</summary>
    public int AirForceIn(Faction faction, CountryState country)
    {
        foreach (int unitId in ActiveAirForceIds(faction))
            if (CountryOf(UnitState.ForId(unitId)) == country.Id) return unitId;
        return -1;
    }

    /// <summary>Every Air Force in <paramref name="country"/>, of any faction.</summary>
    public List<int> AirForcesIn(CountryState country) => StaticGameData.BoardFactions
        .Select(faction => AirForceIn(faction, country))
        .Where(unitId => unitId >= 0)
        .ToList();

    /// <summary>The faction has an Army or Navy here, and it is in supply: what an Air Force needs to stand here.</summary>
    public bool HasSuppliedGroundUnit(Faction faction, CountryState country)
        => UnitsIn(country).TryGetValue(faction, out int unitId) && InSupply(UnitState.ForId(unitId));

    /// <summary>Where the faction could deploy an Air Force: with its own supplied Army or Navy, and none of its Air Forces yet.</summary>
    public bool CanDeployAirForce(Faction faction, CountryState country)
        => HasSuppliedGroundUnit(faction, country) && AirForceIn(faction, country) < 0;

    /// <summary>
    /// Where an Air Force left without its own Army or Navy may go: an adjacent space with one of its
    /// faction's supplied Armies or Navies, and none of its Air Forces. Empty means it is lost.
    /// </summary>
    public List<int> RepositionTargets(UnitState airForce) => AdjacentCountryStates(airForce.Faction, CountryStateOf(airForce))
        .Where(country => CanDeployAirForce(airForce.Faction, country))
        .Select(country => country.Id)
        .ToList();

    /// <summary>
    /// The faction's supplied Air Forces in spaces adjacent to <paramref name="country"/>: what may pay
    /// for an air attack on it. An Air Force is supplied when the Army or Navy it stands with is.
    /// </summary>
    public List<int> SuppliedAirForcesAdjacentTo(Faction faction, CountryState country)
    {
        HashSet<int> adjacent = new(AdjacentCountryIds(faction, country));
        return ActiveAirForceIds(faction)
            .Where(unitId => adjacent.Contains(CountryOf(UnitState.ForId(unitId))) && InSupply(UnitState.ForId(unitId)))
            .ToList();
    }

    /// <summary>The faction's Air Forces on the board whose Army or Navy is in supply.</summary>
    public List<int> SuppliedAirForceIds(Faction faction) =>
        ActiveAirForceIds(faction).Where(unitId => InSupply(UnitState.ForId(unitId))).ToList();

    /// <summary>Every space the faction could deploy an Air Force to now. See <see cref="CanDeployAirForce"/>.</summary>
    public List<int> AirDeployTargets(Faction faction) => CountryState.AllCountryStates
        .Where(country => CanDeployAirForce(faction, country))
        .Select(country => country.Id)
        .ToList();

    /// <summary>
    /// Where a marshal may take <paramref name="airForce"/>: any space with its faction's supplied Army or
    /// Navy and none of its other Air Forces. Its own space counts: a marshal may stay put to trigger a reaction.
    /// </summary>
    public List<int> MarshalTargets(UnitState airForce) => CountryState.AllCountryStates
        .Where(country => HasSuppliedGroundUnit(airForce.Faction, country)
                          && AirForceIn(airForce.Faction, country) is var there && (there < 0 || there == airForce.Id))
        .Select(country => country.Id)
        .ToList();

    /// <summary>
    /// The spaces adjacent to one of the faction's supplied Air Forces that hold no Air Force of its own team:
    /// what its Air Superiority may target. A space with no Air Force at all counts, to trigger a reaction.
    /// </summary>
    public List<int> AirSuperiorityTargets(Faction faction) => SuppliedAirForceIds(faction)
        .SelectMany(unitId => AdjacentCountryIds(faction, CountryStateOf(UnitState.ForId(unitId))))
        .Distinct()
        .Where(countryId => !HasFriendlyAirForce(faction, CountryState.ForId(countryId)))
        .OrderBy(countryId => countryId)
        .ToList();

    private bool HasFriendlyAirForce(Faction faction, CountryState country)
        => AirForcesIn(country).Count > EnemyAirForcesIn(faction, country).Count;

    /// <summary>The Air Forces in <paramref name="country"/> belonging to the faction's enemies, minor factions included.</summary>
    public List<int> EnemyAirForcesIn(Faction faction, CountryState country) => AirForcesIn(country)
        .Where(unitId => StaticGameData.FactionTeamForFaction(UnitState.ForId(unitId).Faction) != StaticGameData.FactionTeamForFaction(faction))
        .ToList();

    public List<int> SuppliedUnitIds(Faction faction) =>
        ActiveUnitIds(faction).Where(id => InSupply(UnitState.ForId(id))).ToList();

    public List<int> UnsuppliedUnitIds(Faction faction) =>
        ActiveUnitIds(faction).Where(id => !InSupply(UnitState.ForId(id))).ToList();

    public List<int> AdjacentUnits(Faction faction, CountryState country) =>
        AdjacentCountryStates(faction, country).Where(ccs => UnitsIn(ccs).ContainsKey(faction)).Select(ccs => UnitsIn(ccs)[faction]).ToList();

    public List<int> AdjacentSuppliedUnits(Faction faction, CountryState country) =>
        UnitState.ForIds(AdjacentUnits(faction, country)).Where(InSupply).Select(unit => unit.Id).ToList();

    /// <summary>
    /// Whether ANY adjacent unit of this faction is in supply — the question CanBuild asks. Short-circuits
    /// rather than building <see cref="AdjacentSuppliedUnits"/>: it usually resolves on the first neighbour.
    /// </summary>
    public bool HasAdjacentSuppliedUnit(Faction faction, CountryState country)
    {
        IReadOnlyList<int> ids = AdjacentIdsToRead(faction, country);
        for (int i = 0; i < ids.Count; i++)
            if (CountryState.ForId(ids[i]) is { } neighbour
                && UnitsIn(neighbour).TryGetValue(faction, out int unitId)
                && UnitState.ForId(unitId) is { } unit && InSupply(unit))
                return true;
        return false;
    }

    /// <summary>The supply spaces a faction holds that no modifier blocks, as GameAPI.GetSupplyCountryIds lists them.</summary>
    public List<int> SupplyCountryIds(Faction faction) => SupplySpaceIds(faction, new List<Faction> { faction });

    /// <summary>The supply spaces <paramref name="faction"/> traces to: those held by any <see cref="SupplyLinkFactions"/> country, the same as SupplyCountryIds in the base game.</summary>
    public List<int> SupplySourceIds(Faction faction) => SupplySpaceIds(faction, SupplyLinkFactions(faction));

    /// <summary>The countries whose pieces <paramref name="faction"/> traces supply through: itself, plus any an ISupplyShareModifier card adds.</summary>
    public List<Faction> SupplyLinkFactions(Faction faction)
    {
        var factions = new List<Faction> { faction };
        foreach (Faction owner in StaticGameData.BoardFactions)
        {
            if (owner == faction) continue;
            foreach (ISupplyShareModifier modifier in Modifiers<ISupplyShareModifier>())
                if (modifier.SharesSupply(faction, owner)) { factions.Add(owner); break; }
        }
        return factions;
    }

    private List<int> SupplySpaceIds(Faction faction, List<Faction> holders)
    {
        var response = new List<int>();
        foreach (CountryState countryState in CountryState.AllCountryStates)
        {
            if (!IsSupplySpace(countryState, faction)) continue;
            Dictionary<Faction, int> units = UnitsIn(countryState);
            for (int i = 0; i < holders.Count; i++)
                if (units.ContainsKey(holders[i])) { response.Insert(0, countryState.Id); break; }
        }
        return response;
    }

    /// <summary>
    /// Whether a space is a Supply space for a faction, both to trace supply to and to score its star:
    /// the map's star or an ISupplySpaceModifier card's, unless an ISupplyBlockModifier card denies it.
    /// </summary>
    public bool IsSupplySpace(CountryState country, Faction faction) =>
        (country.IsSupply || AddsSupplySpace(country, faction)) && !BlocksSupply(country, faction);

    // Loops, not queries: a lambda capturing the parameters allocated its closure on every call, card or not.
    private bool AddsSupplySpace(CountryState country, Faction faction)
    {
        foreach (ISupplySpaceModifier modifier in Modifiers<ISupplySpaceModifier>())
            if (modifier.AddsSupplySpace(country.Id, faction)) return true;
        return false;
    }

    private bool BlocksSupply(CountryState country, Faction faction)
    {
        foreach (ISupplyBlockModifier modifier in Modifiers<ISupplyBlockModifier>())
            if (modifier.BlocksSupply(country.Id, faction)) return true;
        return false;
    }

    // ── Placement ───────────────────────────────────────────────────────────

    /// <summary>A country's Home space: its printed one, unless an IHomeSpaceModifier card in play moves it (never in the base game).</summary>
    public CountryState HomeSpaceOf(Faction faction)
    {
        foreach (IHomeSpaceModifier modifier in Modifiers<IHomeSpaceModifier>())
            if (modifier.HomeSpace(this, faction) is { } moved) return moved;
        return StaticGameData.FactionDataMap[faction].HomeSpaceCountryState;
    }

    public bool IsHomeSpace(Faction faction, CountryState country) => HomeSpaceOf(faction).Id == country.Id;

    /// <summary>Whether an enemy Army stands on the faction's Home space, wherever a card has moved it: it then skips its Victory step. Ground units on land are Armies.</summary>
    public bool IsHomeSpaceHeldByEnemy(Faction faction)
    {
        if (HomeSpaceOf(faction) is not { } home) return false;
        FactionTeam holder = OccupyingTeam(home);
        return holder != FactionTeam.NONE && holder != StaticGameData.FactionTeamForFaction(faction);
    }

    /// <summary>
    /// Recruitable, and off the home space an adjacent supplied unit, and at sea a harbour. A faction may
    /// build where it already stands — see CountryState.CanBuild for why that is not excluded.
    /// </summary>
    public bool CanBuild(Faction faction, CountryState country) =>
        CanRecruit(faction, country) && CanBuildWhereRecruitable(faction, country, HomeSpaceOf(faction));

    /// <summary>
    /// <see cref="CanBuild(Faction, CountryState)"/> with the faction's <see cref="HomeSpaceOf"/> looked up by
    /// the caller, once for a sweep over every country: the lookup scans the modifiers in play.
    /// </summary>
    public bool CanBuild(Faction faction, CountryState country, CountryState home) =>
        CanRecruit(faction, country) && CanBuildWhereRecruitable(faction, country, home);

    private bool CanBuildWhereRecruitable(Faction faction, CountryState country, CountryState home) =>
        (home.Id != country.Id ? HasAdjacentSuppliedUnit(faction, country) : true) &&
        (country.IsSea ? HasHarbor(faction, country) : true);

    public int AvailableUnitCount(Faction faction, UnitType unitType)
    {
        FactionState factionState = FactionState.ForEnum(faction);
        if (factionState == null) return 0;
        return UnitState.ForIds(factionState.AllUnits).Count(unit => unit.Type == unitType && !IsDeployed(unit));
    }

    /// <summary>The piece a deploy of this type would use: the first undeployed one in creation order, or -1.</summary>
    public int NextAvailableUnit(Faction faction, UnitType unitType)
    {
        foreach (UnitState unit in UnitState.ForIds(FactionState.ForEnum(faction).AllUnits))
            if (!IsDeployed(unit) && unit.Type == unitType) return unit.Id;
        return -1;
    }

    // ── Battle ──────────────────────────────────────────────────────────────

    public bool HasAttackableUnit(Faction faction, CountryState country) =>
        OccupyingTeam(country) == StaticGameData.OpponentFactionTeamForFaction(faction);

    public bool CanAttack(Faction faction, CountryState country) =>
        HasAdjacentSuppliedUnit(faction, country) && HasAttackableUnit(faction, country);

    public bool CanAttackWhenEmpty(Faction faction, CountryState country) =>
        HasAdjacentSuppliedUnit(faction, country) && IsEmpty(country);

    public List<BattleTarget> AdjacentBattleTargets(Faction attackingFaction, CountryType countryType, CountryState country)
    {
        List<BattleTarget> targets = new List<BattleTarget>();
        List<BattleTarget> targetableUnitIds = AdjacentCountryStates(attackingFaction, country)
            .Where(connected => connected.Type == countryType && CanAttack(attackingFaction, connected)).ToList()
            .SelectMany(withUnits => UnitsIn(withUnits).Values.Where(unitId => !ImmuneForTurn(UnitState.ForId(unitId)))).Distinct().ToList()
            .Map(unitId => new BattleTarget(unitId, TargetType.UNIT));
        List<BattleTarget> targetableEmptyCountriesIds = AdjacentCountryStates(attackingFaction, country)
            .Where(connected => connected.Type == countryType && CanAttackWhenEmpty(attackingFaction, connected)).ToList().ToCountryIds()
            .Map(countryId => new BattleTarget(countryId, TargetType.COUNTRY));
        targets.AddRange(targetableUnitIds);
        targets.AddRange(targetableEmptyCountriesIds);
        return targets;
    }

    public List<BattleTarget> BattleTargets(Faction attackingFaction, CountryState country)
    {
        if (!HasAdjacentSuppliedUnit(attackingFaction, country) || OccupyingTeam(country) == StaticGameData.FactionTeamForFaction(attackingFaction))
            return [];
        if (IsEmpty(country))
            return [new BattleTarget(country.Id, TargetType.COUNTRY)];
        return UnitsIn(country).Values.ToList().Map(unitId => new BattleTarget(unitId, TargetType.UNIT));
    }

    // ── Tags ────────────────────────────────────────────────────────────────

    public List<CountryState> CountriesWithTag(Tag tag, Faction faction) =>
        CountryState.AllCountryStates.Where(cs => HasBoardTag(cs, tag, faction)).ToList();

    /// <summary>The countries carrying every one of <paramref name="tags"/> for the faction. A loop: the query made a closure per country.</summary>
    public List<CountryState> CountriesWithTags(Tag[] tags, Faction faction)
    {
        List<CountryState> found = new();
        foreach (CountryState country in CountryState.AllCountryStates)
            if (HasTags(country, tags, faction)) found.Add(country);
        return found;
    }

    public bool HasTags(CountryState country, Tag[] tags, Faction faction)
    {
        for (int i = 0; i < tags.Length; i++)
            if (!HasBoardTag(country, tags[i], faction)) return false;
        return true;
    }

    public static readonly Tag[] BuildableLandTags = { Tag.Buildable, Tag.LandCountry };
    public static readonly Tag[] BuildableSeaTags = { Tag.Buildable, Tag.SeaCountry };

    public List<CountryState> BuildableLand(Faction faction) => CountriesWithTags(BuildableLandTags, faction);
    public List<CountryState> BuildableSea(Faction faction) => CountriesWithTags(BuildableSeaTags, faction);
    public List<CountryState> RecruitableLand(Faction faction) => CountriesWithTags(new[] { Tag.Recruitable, Tag.LandCountry }, faction);
    public List<CountryState> RecruitableSea(Faction faction) => CountriesWithTags(new[] { Tag.Recruitable, Tag.SeaCountry }, faction);
    public List<CountryState> AttackableLand(Faction faction) => CountriesWithTags(new[] { Tag.Attackable, Tag.LandCountry }, faction);
    public List<CountryState> AttackableSea(Faction faction) => CountriesWithTags(new[] { Tag.Attackable, Tag.SeaCountry }, faction);

    public List<int> BuildableLandIds(Faction faction) => BuildableLand(faction).Select(c => c.Id).ToList();
    public List<int> BuildableSeaIds(Faction faction) => BuildableSea(faction).Select(c => c.Id).ToList();
    public List<int> RecruitableLandIds(Faction faction) => RecruitableLand(faction).Select(c => c.Id).ToList();
    public List<int> RecruitableSeaIds(Faction faction) => RecruitableSea(faction).Select(c => c.Id).ToList();
    public List<int> AttackableLandIds(Faction faction) => AttackableLand(faction).Select(c => c.Id).ToList();
    public List<int> AttackableSeaIds(Faction faction) => AttackableSea(faction).Select(c => c.Id).ToList();

    public List<UnitState> UnitsWithTag(Tag tag, Faction faction) =>
        UnitState.AllUnitStates.Where(us => HasBoardTag(us, tag, faction)).ToList();

    public List<UnitState> AttackableArmies(Faction faction) =>
        UnitState.AllUnitStates.Where(us => HasBoardTag(us, Tag.Attackable, faction) && us.Type == UnitType.ARMY).ToList();

    public List<UnitState> AttackableNavies(Faction faction) =>
        UnitState.AllUnitStates.Where(us => HasBoardTag(us, Tag.Attackable, faction) && us.Type == UnitType.NAVY).ToList();

    public List<int> AttackableArmyIds(Faction faction) => AttackableArmies(faction).Select(u => u.Id).ToList();
    public List<int> AttackableNavyIds(Faction faction) => AttackableNavies(faction).Select(u => u.Id).ToList();

    /// <summary>The countries the faction's units stand in, one per unit, in ownership order.</summary>
    public List<int> OccupiedCountryIds(Faction faction) =>
        ActiveUnitIds(faction).Select(id => CountryOf(UnitState.ForId(id))).ToList();

    // ── Cards ───────────────────────────────────────────────────────────────

    // Through the card: a Bulletin is always played and never discarded, whatever the piles say.
    public bool IsPlayed(CardState card) => card.IsPlayedOn(this);
    public bool IsDiscarded(CardState card) => card.IsDiscardedOn(this);
    public int ScoreOf(Faction faction) => ForFaction(faction).Score;
}
