using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// The mutable data of one game: who stands where, the card piles, score, card and flow runtime, and
/// every tag. Conditions check it and ChangeEvents change it; neither owns it.
///
/// <see cref="Live"/> is the board the game is played on. Its records belong to the state objects
/// (CountryState, UnitState, ...), which forward to them, so existing code reads live data unchanged.
/// <see cref="Fork"/> deep-copies every record into a board of its own — "the game as it would look" —
/// that nothing live can see. Static data (topology, names, types) is not here: it never changes.
/// </summary>
public sealed partial class BoardState
{
    /// <summary>The board the game is being played on.</summary>
    public static BoardState Live => GameSession.Current.GameState.Board;

    // Non-null only for the live board: records are resolved through the state objects that own them.
    private readonly MultiplayerGameState _source;

    private readonly Dictionary<int, CountryRecord> _countries;
    private readonly Dictionary<int, UnitRecord> _units;
    // Concurrent: cards and steps can be created after a fork (a Bulletin, steps a card appends to
    // itself), and the fork then copies them in on first use, from the calculator's parallel passes.
    private readonly ConcurrentDictionary<int, CardRecord> _cards;
    private readonly Dictionary<int, StraitRecord> _straits;
    // Copy-on-write: only the steps this fork has written. A read of any other falls through to the live
    // step, which is what a copy taken at the fork would hold while the live board stands still.
    private readonly ConcurrentDictionary<int, StepRecord> _steps;
    private readonly Dictionary<Faction, FactionRecord> _factions;
    private readonly FlowRecord _flow;
    private readonly List<IModifier> _modifiers;
    /// <summary>A fork's IStatusIgnoreModifier count, the counterpart of ModifierRegistry.HasStatusIgnoreModifiers.</summary>
    private int _statusIgnoreCount;

    public bool IsLive => _source != null;

    public BoardState(MultiplayerGameState source) => _source = source;

    private BoardState(Dictionary<int, CountryRecord> countries, Dictionary<int, UnitRecord> units,
                       ConcurrentDictionary<int, CardRecord> cards, Dictionary<int, StraitRecord> straits,
                       ConcurrentDictionary<int, StepRecord> steps, Dictionary<Faction, FactionRecord> factions, FlowRecord flow,
                       List<IModifier> modifiers, BoardMasks masks)
    {
        _countries = countries; _units = units; _cards = cards; _straits = straits;
        _steps = steps; _factions = factions; _flow = flow; _modifiers = modifiers; _masks = masks;
        _statusIgnoreCount = modifiers.OfType<IStatusIgnoreModifier>().Count();
    }

    // ── Records ─────────────────────────────────────────────────────────────

    public CountryRecord ForCountry(int id) => _source != null ? _source.CountryStateById[id].Record : _countries[id];
    public UnitRecord ForUnit(int id) => _source != null ? _source.UnitStatesById[id].Record : _units[id];
    public CardRecord ForCard(int id) => _source != null ? _source.CardStatesById[id].Record : Of(CardState.ForId(id));
    public FactionRecord ForFaction(Faction faction) =>
        _source != null ? _source.FactionStatesByFaction[faction].Record : _factions[faction];

    public IEnumerable<CountryRecord> CountryRecords =>
        _source != null ? _source.CountryStateById.Values.Select(s => s.Record) : _countries.Values;
    public IEnumerable<UnitRecord> UnitRecords =>
        _source != null ? _source.UnitStatesById.Values.Select(s => s.Record) : _units.Values;
    public IEnumerable<CardRecord> CardRecords =>
        _source != null ? _source.CardStatesById.Values.Select(s => s.Record) : CardState.All.Values.Select(Of);

    // ── Flow ────────────────────────────────────────────────────────────────
    // The live values stay on GameFlow, whose [Export]s the multiplayer synchronizer addresses by name.

    public int GameTurn
    {
        get => _source != null ? GameFlow.Instance.GameTurn : _flow.GameTurn;
        set { if (_source != null) GameFlow.Instance.GameTurn = value; else _flow.GameTurn = value; }
    }

    public TurnStep TurnStep
    {
        get => _source != null ? GameFlow.Instance.TurnStep : _flow.TurnStep;
        set { if (_source != null) GameFlow.Instance.TurnStep = value; else _flow.TurnStep = value; }
    }
    public Faction CurrentFaction => _source != null ? GameFlow.Instance.CurrentFaction : StaticGameData.FactionForTurn(_flow.GameTurn);
    public Dictionary<Faction, int> CardsPlayedThisTurnStep =>
        _source != null ? GameFlow.Instance.CardsPlayedThisTurnStep : _flow.CardsPlayedThisTurnStep;

    // ── Modifiers ───────────────────────────────────────────────────────────
    // Registration order is kept: discard modifiers clamp at zero between steps, so order can matter.

    /// <summary>The modifiers in effect: every registered one, less a card's that an IStatusIgnoreModifier card ignores right now.</summary>
    public IEnumerable<T> Modifiers<T>() where T : IModifier
    {
        // Usually none of a kind is in play: the empty array's enumerator is shared, where a query allocated per call.
        if (!AnyRegistered<T>()) return Array.Empty<T>();
        IEnumerable<T> registered = RegisteredModifiers<T>();
        if (!HasStatusIgnoreModifiers) return registered;
        return registered.Where(modifier => !(modifier is CardLogic card && IsIgnored(card)));
    }

    /// <summary>Every registered modifier, ignored or not: for the ignore check itself, and for cleanup.</summary>
    public IEnumerable<T> RegisteredModifiers<T>() where T : IModifier =>
        _source != null ? ModifierRegistry.GetAll<T>() : _modifiers.OfType<T>();

    private bool HasStatusIgnoreModifiers => _source != null ? ModifierRegistry.HasStatusIgnoreModifiers : _statusIgnoreCount > 0;

    /// <summary>Whether a card in play counts for nothing right now (Hobart's Funnies: Axis Status cards during the UK turn).</summary>
    public bool IsIgnored(CardLogic card) => IgnoredBy(card) != null;

    /// <summary>The card that ignores <paramref name="card"/> right now, or null: what the table shows as the reason.</summary>
    public CardLogic IgnoredBy(CardLogic card) => !HasStatusIgnoreModifiers ? null :
        RegisteredModifiers<IStatusIgnoreModifier>().FirstOrDefault(m => !ReferenceEquals(m, card) && m.Ignores(this, card)) as CardLogic;

    public void RegisterModifier(IModifier modifier)
    {
        if (_source != null) { ModifierRegistry.Register(modifier); return; }
        if (_modifiers.Contains(modifier)) return;
        _modifiers.Add(modifier);
        if (modifier is IStatusIgnoreModifier) _statusIgnoreCount++;
    }

    public void UnregisterModifier(IModifier modifier)
    {
        if (_source != null) ModifierRegistry.Unregister(modifier);
        else if (_modifiers.Remove(modifier) && modifier is IStatusIgnoreModifier) _statusIgnoreCount--;
    }

    // ── Fork ────────────────────────────────────────────────────────────────

    /// <summary>
    /// An independent copy. Writes to it are invisible to this board and vice versa. Step records are
    /// copy-on-write, which holds only while the live board stands still (as it does while the bot decides);
    /// <paramref name="copyAllSteps"/> copies them up front for a fork compared after the live board moves on.
    /// </summary>
    public BoardState Fork(bool copyAllSteps = false)
    {
        if (!SearchProfile.On) return ForkCore(copyAllSteps);
        long start = SearchProfile.Now();
        BoardState fork = ForkCore(copyAllSteps);
        SearchProfile.Forked(start);
        return fork;
    }

    private BoardState ForkCore(bool copyAllSteps)
    {
        if (_source == null)
            return new BoardState(
                _countries.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
                _units.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
                Copy(_cards, _cards.Count, kv => kv.Key, kv => kv.Value.Clone()),
                _straits.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
                Copy(_steps, _steps.Count, kv => kv.Key, kv => kv.Value.Clone()),
                _factions.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
                _flow.Clone(),
                new List<IModifier>(_modifiers), _masks?.Clone());

        GameFlow flow = GameFlow.Instance;
        return new BoardState(
            _source.CountryStates.ToDictionary(s => s.Id, s => s.Record.Clone()),
            _source.UnitStates.ToDictionary(s => s.Id, s => s.Record.Clone()),
            Copy(_source.CardStates, _source.CardStates.Count, s => s.Id, s => s.Record.Clone()),
            // Keyed by controlling country: a strait's Id is never assigned, so every one is 0.
            _source.StraightStates.ToDictionary(s => s.ControllingCountryId, s => s.Record.Clone()),
            copyAllSteps
                ? Copy(_source.CardSteps, _source.CardSteps.Count, s => s.Id, s => s.Record.Clone())
                : new ConcurrentDictionary<int, StepRecord>(1, 31),
            _source.FactionStates.ToDictionary(s => s.Faction, s => s.Record.Clone()),
            new FlowRecord
            {
                GameTurn = flow?.GameTurn ?? 0,
                TurnStep = flow?.TurnStep ?? 0,
                CardsPlayedThisTurnStep = new Dictionary<Faction, int>(flow?.CardsPlayedThisTurnStep ?? new()),
            },
            ModifierRegistry.Snapshot(), _masks?.Clone());
    }

    /// <summary>A concurrent copy sized up front with one lock: grown from the default it reallocated its buckets five times per fork.</summary>
    private static ConcurrentDictionary<int, T> Copy<TSource, T>(IEnumerable<TSource> source, int count,
                                                                 Func<TSource, int> key, Func<TSource, T> value)
    {
        ConcurrentDictionary<int, T> copy = new(1, Math.Max(count, 31));
        foreach (TSource each in source) copy[key(each)] = value(each);
        return copy;
    }

    // ── Hash ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The sync hash peers compare. Same fields, same order as it always had, so a fork can be hashed
    /// against the live board it is meant to predict.
    /// </summary>
    public string Hash()
    {
        MultiplayerGameState live = _source ?? GameSession.Current.GameState;
        var sb = new StringBuilder();

        foreach (CountryState cs in live.CountryStates.OrderBy(c => c.Id))
            sb.Append($"C{cs.Id}:{string.Join(",", ForCountry(cs.Id).Units.OrderBy(kv => (int)kv.Key).Select(kv => $"{(int)kv.Key}={kv.Value}"))}|");

        foreach (UnitState us in live.UnitStates.OrderBy(u => u.Id))
        {
            UnitRecord unit = ForUnit(us.Id);
            sb.Append($"U{us.Id}:{unit.CountryId},{unit.ImmuneForTurn},{unit.SuppliedForTurn}|");
        }

        // Which country controls a strait is map topology, so the live object answers for every board.
        foreach (StraightState ss in live.StraightStates.OrderBy(s => s.Id))
            sb.Append($"S{ss.Id}:{ss.ControllingCountryId}|");

        // Board factions: a minor faction scores too. The base game has none, so its hash is unchanged.
        foreach (Faction faction in StaticGameData.BoardFactions.OrderBy(f => (int)f))
        {
            FactionRecord fr = ForFaction(faction);
            sb.Append($"F{(int)faction}:{fr.Score}," +
                      $"d{fr.Deck.Count}," +
                      $"h{string.Join("-", fr.Hand.OrderBy(id => id))}," +
                      $"st{string.Join("-", fr.Status.OrderBy(id => id))}," +
                      $"r{string.Join("-", fr.Response.OrderBy(id => id))}|");
        }
        return Fnv1a32(sb.ToString()).ToString("X8");
    }

    // Raised and cleared by local input and preview code, never by a ChangeEvent or the calculator.
    private static readonly HashSet<Tag> LocalTags = new() { Tag.Clickable, Tag.RebuildTarget, Tag.PreviewTarget, Tag.FocusTarget, Tag.EmptyBattleTarget, Tag.HoldsUnitTarget };

    // A fork keeps these as masks only (BoardMasks): the digest compares the masks instead.
    private static readonly HashSet<Tag> MaskedTags = new() { Tag.Buildable, Tag.Recruitable, Tag.Attackable, Tag.InSupply, Tag.OutOfSupply };

    /// <summary>
    /// Everything this board holds, one line per object, for checking that a fork changed exactly as
    /// the live board did. Unlike <see cref="Hash"/> it covers card runtime, step tags, deck order,
    /// flow and modifiers — and every derived tag (supply, build, recruit, attack as masks), so it also checks the fork's tag pass.
    /// </summary>
    public List<string> Digest()
    {
        MultiplayerGameState live = _source ?? GameSession.Current.GameState;
        string Tags(BoardRecord record) => record.Tags.Digest(tag => !LocalTags.Contains(tag) && !MaskedTags.Contains(tag));
        string Ids(IEnumerable<int> ids) => string.Join("-", ids);
        List<string> lines = new();

        foreach (CountryState cs in live.CountryStates.OrderBy(c => c.Id))
            lines.Add($"C{cs.Id} {string.Join(",", Of(cs).Units.OrderBy(kv => (int)kv.Key).Select(kv => $"{(int)kv.Key}={kv.Value}"))} [{Tags(Of(cs))}]");
        foreach (UnitState us in live.UnitStates.OrderBy(u => u.Id))
            lines.Add($"U{us.Id} {Of(us).CountryId} [{Tags(Of(us))}]");
        foreach (CardState card in live.CardStates.OrderBy(c => c.Id))
        {
            CardRecord r = Of(card);
            lines.Add($"K{card.Id} p{Ids(r.PlayedInTurn)} a{Ids(r.ActivatedInTurns)} h{r.EnteredHandInTurn} {r.IsRevealed} {r.IsBlocked} [{Tags(r)}]");
        }
        foreach (CardStep step in live.CardSteps)
            lines.Add($"S{step.Id} [{Tags(ReadStep(step))}]");
        foreach (StraightState ss in live.StraightStates.OrderBy(s => s.ControllingCountryId))
            lines.Add($"T{ss.ControllingCountryId} [{Tags(Of(ss))}]");
        foreach (FactionState fs in live.FactionStates.OrderBy(f => (int)f.Faction))
        {
            FactionRecord r = ForFaction(fs.Faction);
            lines.Add($"F{(int)fs.Faction} {r.Score} d{Ids(r.Deck)} h{Ids(r.Hand)} x{Ids(r.Discarded)} r{Ids(r.Response)} s{Ids(r.Status)} [{Tags(r)}]");
        }
        lines.Add($"flow {GameTurn} {TurnStep} {string.Join(",", CardsPlayedThisTurnStep.OrderBy(kv => (int)kv.Key).Select(kv => $"{kv.Key}={kv.Value}"))}");
        if (_masks != null)
            foreach (Faction faction in StaticGameData.BoardFactions)
                lines.Add($"M{(int)faction} s{_masks.Supplied[(int)faction]} b{_masks.Buildable[(int)faction]} r{_masks.Recruitable[(int)faction]} " +
                          $"a{_masks.AttackableCountries[(int)faction]} u{_masks.AttackableUnitSpaces[(int)faction]}");
        lines.Add($"mods {string.Join(",", Modifiers<IModifier>().Select(m => m is CardLogic c ? $"card{c.CardState.Id}" : m.GetType().Name))}");
        return lines;
    }

    private static uint Fnv1a32(string s)
    {
        uint hash = 2166136261u;
        foreach (char c in s) { hash ^= c; hash *= 16777619u; }
        return hash;
    }

    private sealed class FlowRecord
    {
        public int GameTurn;
        public TurnStep TurnStep;
        public Dictionary<Faction, int> CardsPlayedThisTurnStep = new();

        public FlowRecord Clone() => new()
        {
            GameTurn = GameTurn,
            TurnStep = TurnStep,
            CardsPlayedThisTurnStep = new Dictionary<Faction, int>(CardsPlayedThisTurnStep),
        };
    }
}

/// <summary>
/// The mutable part of one board object: its tags, plus whatever its subclass adds. A copy is made by the
/// copy constructors, which share the tags until either side writes and build nothing to throw away:
/// field initializers would run for a copy too, and a fork copies some four hundred records.
/// </summary>
public abstract class BoardRecord
{
    public TagContainer Tags { get; }

    protected BoardRecord() => Tags = new TagContainer();

    protected BoardRecord(BoardRecord source) => Tags = source.Tags.CloneBits();
}

public sealed class CountryRecord : BoardRecord
{
    public Dictionary<Faction, int> Units;

    public CountryRecord() => Units = new();

    private CountryRecord(CountryRecord source) : base(source) => Units = new Dictionary<Faction, int>(source.Units);

    public CountryRecord Clone() => new(this);
}

public sealed class UnitRecord : BoardRecord
{
    /// <summary>The country the unit stands in, or -1 while it is in the pool.</summary>
    public int CountryId = -1;

    public UnitRecord() { }

    private UnitRecord(UnitRecord source) : base(source) => CountryId = source.CountryId;

    public bool ImmuneForTurn
    {
        get => Tags.Has(Tag.Immune, Faction.ALL);
        set { if (value) Tags.Add(Tag.Immune, Faction.ALL); else Tags.Remove(Tag.Immune, Faction.ALL); }
    }

    public bool SuppliedForTurn
    {
        get => Tags.Has(Tag.SuppliedForTurn, Faction.ALL);
        set { if (value) Tags.Add(Tag.SuppliedForTurn, Faction.ALL); else Tags.Remove(Tag.SuppliedForTurn, Faction.ALL); }
    }

    public UnitRecord Clone() => new(this);
}

public sealed class CardRecord : BoardRecord
{
    public List<int> PlayedInTurn;
    public List<int> ActivatedInTurns;
    /// <summary>The turn this card last entered a hand; 0 for a starting hand.</summary>
    public int EnteredHandInTurn;
    public bool IsRevealed;
    public bool IsBlocked;

    public CardRecord()
    {
        PlayedInTurn = new();
        ActivatedInTurns = new();
    }

    private CardRecord(CardRecord source) : base(source)
    {
        PlayedInTurn = new List<int>(source.PlayedInTurn);
        ActivatedInTurns = new List<int>(source.ActivatedInTurns);
        EnteredHandInTurn = source.EnteredHandInTurn;
        IsRevealed = source.IsRevealed;
        IsBlocked = source.IsBlocked;
    }

    public CardRecord Clone() => new(this);
}

/// <summary>One faction's score and its five card piles.</summary>
public sealed class FactionRecord : BoardRecord
{
    public int Score;
    public List<int> Deck;
    public List<int> Hand;
    public List<int> Discarded;
    public List<int> Response;
    public List<int> Status;

    /// <summary>
    /// VP a bot's projection has charged this faction on a fork for something no pile shows — see
    /// ProjectionValuer.PlayBestCandidate. Never set on the live board, so always 0 there, and not
    /// part of any digest.
    /// </summary>
    public double ProjectedCharge;

    /// <summary>
    /// Cards a bot's simulated Draw steps moved from deck to hand on a fork: a refill, which must not hide the hand
    /// cards lost before it (PimcSearch). Never set on the live board, and not part of any digest.
    /// </summary>
    public int StepDrawn;

    public FactionRecord()
    {
        Deck = new(); Hand = new(); Discarded = new(); Response = new(); Status = new();
    }

    private FactionRecord(FactionRecord source) : base(source)
    {
        Score = source.Score;
        ProjectedCharge = source.ProjectedCharge;
        StepDrawn = source.StepDrawn;
        Deck = new List<int>(source.Deck);
        Hand = new List<int>(source.Hand);
        Discarded = new List<int>(source.Discarded);
        Response = new List<int>(source.Response);
        Status = new List<int>(source.Status);
    }

    public FactionRecord Clone() => new(this);
}

public sealed class StraitRecord : BoardRecord
{
    public StraitRecord() { }

    private StraitRecord(StraitRecord source) : base(source) { }

    public StraitRecord Clone() => new(this);
}

public sealed class StepRecord : BoardRecord
{
    public StepRecord() { }

    private StepRecord(StepRecord source) : base(source) { }

    public StepRecord Clone() => new(this);
}
