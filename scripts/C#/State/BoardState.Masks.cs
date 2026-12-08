using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The derived board answers per faction as <see cref="CountrySet"/>s, written by the tag pass beside the tags
/// they mirror: supply, Buildable, Recruitable, Attackable. Indexed by (int)Faction.
/// </summary>
public sealed class BoardMasks
{
    private const int Slots = 16;

    /// <summary>Spaces holding one of the faction's supplied Armies or Navies.</summary>
    public readonly CountrySet[] Supplied = new CountrySet[Slots];
    public readonly CountrySet[] Buildable = new CountrySet[Slots];
    public readonly CountrySet[] Recruitable = new CountrySet[Slots];
    /// <summary>Empty spaces next to one of the faction's supplied units: Tag.Attackable on a country.</summary>
    public readonly CountrySet[] AttackableCountries = new CountrySet[Slots];
    /// <summary>Enemy-held spaces next to one: their units carry Tag.Attackable, immune ones aside.</summary>
    public readonly CountrySet[] AttackableUnitSpaces = new CountrySet[Slots];

    public BoardMasks Clone()
    {
        BoardMasks copy = new();
        Array.Copy(Supplied, copy.Supplied, Slots);
        Array.Copy(Buildable, copy.Buildable, Slots);
        Array.Copy(Recruitable, copy.Recruitable, Slots);
        Array.Copy(AttackableCountries, copy.AttackableCountries, Slots);
        Array.Copy(AttackableUnitSpaces, copy.AttackableUnitSpaces, Slots);
        return copy;
    }
}

public sealed partial class BoardState
{
    private BoardMasks _masks;

    /// <summary>This board's masks as of its last tag pass; null before the first.</summary>
    public BoardMasks Masks => _masks;

    /// <summary>Whether a fork answers from its masks: the live board keeps the tags, as they are what a multiplayer client is sent.</summary>
    private bool ReadsMasks => _source == null && _masks != null;

    /// <summary>
    /// A country's tag, with Buildable, Recruitable and Attackable read from the masks on a fork: the same answer
    /// as the tag (mask_check), without the fork having to keep the tag.
    /// </summary>
    public bool HasBoardTag(CountryState country, Tag tag, Faction faction)
    {
        if (ReadsMasks)
            switch (tag)
            {
                case Tag.Buildable: return _masks.Buildable[(int)faction].Has(country.Id);
                case Tag.Recruitable: return _masks.Recruitable[(int)faction].Has(country.Id);
                case Tag.Attackable: return _masks.AttackableCountries[(int)faction].Has(country.Id);
            }
        return Of(country).Tags.Has(tag, faction);
    }

    /// <summary>A unit's tag, Attackable read from the masks on a fork: a non-immune Army or Navy in an enemy space in reach.</summary>
    public bool HasBoardTag(UnitState unit, Tag tag, Faction faction)
    {
        UnitRecord record = Of(unit);
        if (ReadsMasks && tag == Tag.Attackable)
            return record.CountryId >= 0 && !unit.IsAirForce && !record.ImmuneForTurn
                   && _masks.AttackableUnitSpaces[(int)faction].Has(record.CountryId);
        return record.Tags.Has(tag, faction);
    }

    /// <summary>Whether any faction may attack into <paramref name="country"/>, as TagContainer.HasForAny on Attackable.</summary>
    public bool AnyAttackableCountry(CountryState country)
    {
        if (!ReadsMasks) return Of(country).Tags.HasForAny(Tag.Attackable);
        foreach (CountrySet attackable in _masks.AttackableCountries)
            if (attackable.Has(country.Id)) return true;
        return false;
    }

    /// <summary>The map as sets, built once a session: the country list is replaced wholesale for each one.</summary>
    private sealed class MapTopology
    {
        public readonly List<CountryState> Source;
        public readonly CountrySet All, Land, SupplyStars;
        public readonly CountrySet[] Neighbours = new CountrySet[CountrySet.Capacity];
        public readonly List<CountryState> StraitBordered = new();
        /// <summary>The straits that cut a crossing: the game keeps a strait record for every country, most of them for nothing.</summary>
        public readonly List<StraightState> Straits = new();
        // Keyed by team and each real strait's controller, two bits apiece: the neighbours a team sees, straits applied, and their undirected closure.
        public readonly ConcurrentDictionary<int, (CountrySet[] Directed, CountrySet[] Linked)> ByControl = new();

        public MapTopology(List<CountryState> countries)
        {
            Source = countries;
            foreach (CountryState country in countries)
            {
                if (country.Id < 0 || country.Id >= CountrySet.Capacity)
                    throw new InvalidOperationException($"Country id {country.Id} ({country.Name}) does not fit a CountrySet");
                All = All.With(country.Id);
                if (country.IsLand) Land = Land.With(country.Id);
                if (country.IsSupply) SupplyStars = SupplyStars.With(country.Id);
                Neighbours[country.Id] = CountrySet.Of(country.ConnectedCountryIds);
                if (country.ControlledByStraightStates.Count == 0) continue;
                StraitBordered.Add(country);
                foreach (StraightState strait in country.ControlledByStraightStates)
                    if (!Straits.Contains(strait)) Straits.Add(strait);
            }
            if (Straits.Count > 12)
                throw new InvalidOperationException($"{Straits.Count} straits do not fit the neighbour cache key");
        }
    }

    private static MapTopology _topology;

    private static MapTopology Topology
    {
        get
        {
            List<CountryState> countries = CountryState.AllCountryStates;
            MapTopology map = _topology;
            if (map != null && ReferenceEquals(map.Source, countries)) return map;
            return _topology = new MapTopology(countries);
        }
    }

    /// <summary>What every faction's masks share, gathered once per tag pass before the factions run in parallel.</summary>
    public sealed class MaskContext
    {
        public CountrySet Empty;
        public readonly CountrySet[] HeldByFaction = new CountrySet[16];
        /// <summary>By (int)FactionTeam, the team OccupyingTeam names; NONE holds the empty spaces.</summary>
        public readonly CountrySet[] HeldByTeam = new CountrySet[4];
        /// <summary>By team: the seas next to land the team holds, as HasHarbor asks.</summary>
        public readonly CountrySet[] Harbours = new CountrySet[4];
        public int StraitControl;
    }

    /// <summary>Gather the shared inputs and make sure the masks exist, before the per-faction passes.</summary>
    public MaskContext BeginMasks()
    {
        _masks ??= new BoardMasks();
        MapTopology map = Topology;
        MaskContext context = new();
        foreach (CountryState country in map.Source)
        {
            FactionTeam team = OccupyingTeam(country);
            context.HeldByTeam[(int)team] = context.HeldByTeam[(int)team].With(country.Id);
            foreach (Faction occupant in Of(country).Units.Keys)
                context.HeldByFaction[(int)occupant] = context.HeldByFaction[(int)occupant].With(country.Id);
        }
        context.Empty = context.HeldByTeam[(int)FactionTeam.NONE];
        foreach (CountryState country in map.Source)
        {
            if (!country.IsSea) continue;
            CountrySet landNext = map.Neighbours[country.Id] & map.Land;
            for (int team = 0; team < 4; team++)
                if (landNext.Overlaps(context.HeldByTeam[team])) context.Harbours[team] = context.Harbours[team].With(country.Id);
        }
        for (int i = 0; i < map.Straits.Count; i++)
            context.StraitControl |= (int)StraitController(map.Straits[i]) << (2 * i);
        return context;
    }

    /// <summary>
    /// The neighbours <paramref name="faction"/> reads from each country, as AdjacentIdsToRead lists them, and the
    /// undirected closure the supply trace walks. Cached by strait control unless a card adds adjacency.
    /// </summary>
    private (CountrySet[] Directed, CountrySet[] Linked) NeighboursFor(Faction faction, FactionTeam team, MaskContext context)
    {
        MapTopology map = Topology;
        if (!AnyRegistered<IAdjacencyModifier>())
            return map.ByControl.GetOrAdd(((int)team << 24) | context.StraitControl, _ => StraitNeighbours(map, team));

        CountrySet[] directed = new CountrySet[CountrySet.Capacity];
        foreach (CountryState country in map.Source)
            directed[country.Id] = CountrySet.Of(AdjacentCountryIds(faction, country));
        return (directed, Undirected(map, directed));
    }

    /// <summary>The map's neighbours less every crossing a strait the team does not control cuts, as MapAdjacentCountryIds.</summary>
    private (CountrySet[] Directed, CountrySet[] Linked) StraitNeighbours(MapTopology map, FactionTeam team)
    {
        CountrySet[] directed = (CountrySet[])map.Neighbours.Clone();
        foreach (CountryState country in map.StraitBordered)
            foreach (int neighbour in country.ConnectedCountryIds)
                foreach (StraightState strait in country.ControlledByStraightStates)
                    if (StraitController(strait) != team && strait.IsForIds(country.Id, neighbour))
                        directed[country.Id] = directed[country.Id].Without(neighbour);
        return (directed, Undirected(map, directed));
    }

    private static CountrySet[] Undirected(MapTopology map, CountrySet[] directed)
    {
        CountrySet[] linked = (CountrySet[])directed.Clone();
        foreach (CountryState country in map.Source)
            foreach (int neighbour in directed[country.Id])
                linked[neighbour] = linked[neighbour].With(country.Id);
        return linked;
    }

    /// <summary>
    /// One faction's masks, by the rules the tag pass applies one country at a time: the supply trace as a
    /// flood fill over sets, then attack, build and recruit from the supplied spaces.
    /// </summary>
    public void ComputeMasks(Faction faction, MaskContext context)
    {
        MapTopology map = Topology;
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        (CountrySet[] directed, CountrySet[] linked) = NeighboursFor(faction, team, context);

        // Supply: spaces reached from a supply space through spaces holding a linked country's pieces.
        CountrySet nodes = CountrySet.Empty;
        foreach (Faction link in SupplyLinkFactions(faction)) nodes |= context.HeldByFaction[(int)link];
        CountrySet reached = SupplySpacesFor(faction, map) & nodes, frontier = reached;
        while (!frontier.IsEmpty)
        {
            CountrySet next = CountrySet.Empty;
            foreach (int id in frontier) next |= linked[id];
            frontier = next & nodes & ~reached;
            reached |= frontier;
        }

        CountrySet supplied = CountrySet.Empty;
        if (FactionState.ForEnum(faction) is { } factionState)
            foreach (int unitId in factionState.AllUnits)
            {
                UnitState unit = UnitState.ForId(unitId);
                int at = CountryOf(unit);
                if (unit.IsAirForce || at < 0) continue;
                if (UnitGrantedSupply(unit) || Of(unit).SuppliedForTurn
                    || (reached.Has(at) && (!unit.IsNavy || context.Harbours[(int)team].Has(at))))
                    supplied = supplied.With(at);
            }

        CountrySet reach = CountrySet.Empty;
        foreach (int id in supplied) reach |= directed[id];

        CountrySet recruitable = context.Empty | context.HeldByTeam[(int)team];
        CountrySet home = HomeSpaceOf(faction) is { } homeSpace ? CountrySet.Of(homeSpace.Id) : CountrySet.Empty;
        CountrySet buildable = CountrySet.Empty;
        foreach (int id in recruitable & (map.Land | context.Harbours[(int)team]))
            if (home.Has(id) || directed[id].Overlaps(supplied)) buildable = buildable.With(id);
        foreach (ICountryTagModifier modifier in Modifiers<ICountryTagModifier>())
            if (modifier.Faction == faction)
            {
                buildable |= modifier.ExtraBuildable(this, faction);
                recruitable |= modifier.ExtraRecruitable(this, faction);
            }

        int slot = (int)faction;
        _masks.Supplied[slot] = supplied;
        _masks.Buildable[slot] = buildable;
        _masks.Recruitable[slot] = recruitable;
        _masks.AttackableCountries[slot] = reach & context.Empty;
        _masks.AttackableUnitSpaces[slot] = reach & context.HeldByTeam[(int)StaticGameData.OpponentFactionTeamForFaction(faction)];
    }

    private CountrySet SupplySpacesFor(Faction faction, MapTopology map)
    {
        if (!AnyRegistered<ISupplySpaceModifier>() && !AnyRegistered<ISupplyBlockModifier>()) return map.SupplyStars;
        CountrySet spaces = CountrySet.Empty;
        foreach (CountryState country in map.Source)
            if (IsSupplySpace(country, faction)) spaces = spaces.With(country.Id);
        return spaces;
    }

    private bool UnitGrantedSupply(UnitState unit)
    {
        foreach (IUnitSupplyModifier modifier in Modifiers<IUnitSupplyModifier>())
            if (modifier.GrantsSupply(this, unit)) return true;
        return false;
    }

    /// <summary>
    /// Throws where a faction's masks and the tags the same pass wrote disagree: <c>mask_check=true</c>. Supply
    /// first, as the rest is derived from it and would otherwise report the symptom.
    /// </summary>
    public void CheckMasks(Faction faction)
    {
        int slot = (int)faction;
        foreach (UnitState unit in GameSession.Current.GameState.UnitStates)
        {
            int at = CountryOf(unit);
            if (unit.Faction != faction || at < 0) continue;
            UnitRecord record = Of(unit);
            bool supplied = _masks.Supplied[slot].Has(at) || (unit.IsAirForce && record.SuppliedForTurn);
            Expect(record.Tags.Has(Tag.InSupply, faction), supplied, "InSupply", faction, $"{unit.Type} {unit.Id} in {at}");
        }
        foreach (CountryState country in Topology.Source)
        {
            TagContainer tags = Of(country).Tags;
            Expect(tags.Has(Tag.Buildable, faction), _masks.Buildable[slot].Has(country.Id), "Buildable", faction, country.Name);
            Expect(tags.Has(Tag.Recruitable, faction), _masks.Recruitable[slot].Has(country.Id), "Recruitable", faction, country.Name);
            Expect(tags.Has(Tag.Attackable, faction), _masks.AttackableCountries[slot].Has(country.Id), "Attackable country", faction, country.Name);
        }
        foreach (UnitState unit in GameSession.Current.GameState.UnitStates)
        {
            int at = CountryOf(unit);
            UnitRecord record = Of(unit);
            Expect(record.Tags.Has(Tag.Attackable, faction),
                   at >= 0 && !unit.IsAirForce && _masks.AttackableUnitSpaces[slot].Has(at) && !record.ImmuneForTurn,
                   "Attackable unit", faction, $"{unit.Faction} {unit.Type} {unit.Id} in {at}");
        }
    }

    private void Expect(bool tag, bool mask, string what, Faction faction, string where)
    {
        if (tag == mask) return;
        string straits = string.Join(" ", Topology.Straits.Select(s => $"{s.ControllingCountryId}:{StraitController(s)}"));
        throw new InvalidOperationException($"[MASK] {what} for {faction} at {where}: tag {tag}, mask {mask} " +
            $"({(IsLive ? "live" : "fork")}, turn {GameTurn}, supplied {_masks.Supplied[(int)faction]}, straits {straits})");
    }
}
