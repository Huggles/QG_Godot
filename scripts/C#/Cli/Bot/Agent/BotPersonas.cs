using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Godot;

/// <summary>
/// Each AI faction plays one of its personas (assets/data/QGData_Personas.json), rolled from the game seed. A persona
/// follows one agenda at a time: a direction the faction moves into, from a list the faction's personas share. An agenda
/// pulls space value toward its target spaces (<see cref="Pull"/>, read by <see cref="SpaceMaps"/>) and keeps its cards at a
/// floor of VP when the faction weighs giving them up (<see cref="CardFloor"/>). The persona's switch rules move it to another agenda when their conditions hold, checked
/// at the faction's card play, once it has followed the current one for <see cref="MinTurns"/> own turns.
/// <c>bot_personas=all|none|AXIS|ALLIES</c>, all by default; <c>bot_persona_GERMANY=SeaLion</c> picks one.
/// The persona editor's edited copy replaces the file while it exists (<see cref="PersonaOverrides"/>).
/// </summary>
public static class BotPersonas
{

    /// <summary>Space value at an agenda target of weight 1 (<c>bot_agenda_weight</c>, 1), in units of a piece's map value.</summary>
    public static double Weight => CliArgs.GetDouble("bot_agenda_weight", 1.0);

    /// <summary>What the pull keeps per step from a target (<c>bot_agenda_decay</c>, 0.75).</summary>
    public static double Decay => CliArgs.GetDouble("bot_agenda_decay", 0.75);

    /// <summary>
    /// VP a piece costs in a space the agenda avoids, per unit of negative weight (<c>bot_agenda_avoid_vp</c>, 5): enough to
    /// outweigh a supply star or two its builds there could win, since a persona off its front loses pieces (user, 2026-12-03).
    /// </summary>
    public static double AvoidVp => CliArgs.GetDouble("bot_agenda_avoid_vp", 5.0);

    /// <summary>Own turns an agenda is followed before the persona may switch away from it (<c>bot_agenda_min_turns</c>, 5).</summary>
    public static int MinTurns => Math.Max(CliArgs.GetInt("bot_agenda_min_turns", 5), 0);

    public static bool Applies(Faction faction) => BotSides.Includes("bot_personas", "all", faction);

    /// <summary>A faction's persona and the agenda it follows now, its space pull, and the own turns it has followed it.</summary>
    public sealed record State(FactionPersonas Faction, PersonaData Persona, AgendaData Agenda, double[] Pull, bool[] Targets, int ReviewedTurn, int Turns);

    private static readonly object Gate = new();
    private static Dictionary<string, FactionPersonas> _data;
    private static object _builtFor;
    private static volatile Dictionary<Faction, State> _states = new();
    private static Dictionary<Faction, (string Persona, string Agenda, int Turns)> _restored;

    /// <summary>The persona and agenda <paramref name="faction"/> plays now, or null without one.</summary>
    public static State For(Faction faction)
    {
        Ensure();
        return _states.GetValueOrDefault(faction);
    }

    private static object _playedFor;
    private static volatile Dictionary<Faction, bool> _played = new();

    /// <summary>
    /// Whether a bot plays <paramref name="faction"/> now: every faction in a CLI run, else as AI seats were last installed,
    /// taken over or released (<see cref="SetBotPlays"/>). A person's faction keeps its persona for a bot that takes it over,
    /// but no agenda pull meanwhile: the bots do not guess a person's plans. Read from search threads, so lock-free.
    /// </summary>
    public static bool BotPlays(Faction faction) =>
        GameContext.HasScriptedInput || (ReferenceEquals(_playedFor, GameSession.Current?.GameState) && _played.GetValueOrDefault(faction));

    /// <summary>Marks <paramref name="factions"/> as played by a bot or by a person in this game (AiSeatRuntime, main thread).</summary>
    public static void SetBotPlays(IEnumerable<Faction> factions, bool bot)
    {
        lock (Gate)
        {
            object game = GameSession.Current?.GameState;
            Dictionary<Faction, bool> next = ReferenceEquals(game, _playedFor) ? new(_played) : new();
            foreach (Faction faction in factions) next[faction] = bot;
            _playedFor = game;
            _played = next;
        }
    }

    /// <summary>The agenda's pull on <paramref name="countryId"/> for <paramref name="faction"/>, while a bot plays it; read from search threads, so lock-free.</summary>
    public static double Pull(Faction faction, int countryId)
    {
        if (!ReferenceEquals(_builtFor, GameSession.Current?.GameState) || !BotPlays(faction) || !_states.TryGetValue(faction, out State state)) return 0;
        return state.Pull != null && countryId >= 0 && countryId < state.Pull.Length ? state.Pull[countryId] : 0;
    }

    /// <summary>The VP below which the faction's agenda never prices <paramref name="cardId"/> kept; 0 for a card it does not name.</summary>
    public static double CardFloor(Faction faction, int cardId)
    {
        if (!Applies(faction) || CardState.ForId(cardId)?.CardData?.UniqueName is not { } name) return 0;
        return For(faction)?.Agenda?.Cards?.GetValueOrDefault(name) ?? 0;
    }

    /// <summary>Share of an agenda card's floor added to its value when played (<c>bot_agenda_play_share</c>, 0.5).</summary>
    public static double PlayShare => CliArgs.GetDouble("bot_agenda_play_share", 0.5);

    /// <summary>
    /// What putting <paramref name="cardId"/> down is worth on top of its own outcome, because the agenda names it: <see cref="PlayShare"/>
    /// of its floor, for a Status or Response only. Those work once down (Enigma Code Cracked), which their projection rarely
    /// sees; any other card's play is seen whole, a recruit the supply step removes included (Singapore Fortified).
    /// </summary>
    public static double PlayBonus(Faction faction, int cardId) =>
        CardState.ForId(cardId)?.CardLogic is { } logic && (logic.IsStatus || logic.IsResponse) ? PlayShare * CardFloor(faction, cardId) : 0;

    /// <summary>"Sea Lion: Battle of the Atlantic", for log lines and the persona view.</summary>
    public static string Describe(Faction faction) =>
        For(faction) is { } state ? $"{state.Persona.Name}: {state.Agenda?.Name ?? "-"}" : "";

    /// <summary>
    /// At <paramref name="faction"/>'s card play, once a game turn: one more own turn on the agenda, and once it has had
    /// <see cref="MinTurns"/>, the first of the persona's switch rules that applies to it and whose conditions all hold on
    /// the live board moves it to that rule's agenda.
    /// </summary>
    public static void Review(Faction faction)
    {
        // Start cards are protected through the opening discard only: from the first card play on, they are ordinary cards.
        lock (Gate) _startIds.Remove(faction);
        if (!Applies(faction) || For(faction) is not { Agenda: not null } state) return;
        int turn = BoardState.Live.GameTurn;
        if (state.ReviewedTurn == turn) return;

        State next = state with { ReviewedTurn = turn, Turns = state.Turns + 1 };
        if (state.Turns >= MinTurns)
            foreach (AgendaSwitch rule in state.Persona.Switch ?? new())
            {
                if (rule.From is { Count: > 0 } on && !on.Contains(state.Agenda.Id)) continue;
                if (rule.When == null || !Holds(rule.When, faction, state.Agenda, out string why)) continue;
                AgendaData to = state.Faction.Agendas?.FirstOrDefault(a => a.Id == rule.To);
                if (to == null || to == state.Agenda) continue;
                next = Follow(faction, state, to, turn);
                DebugUtilities.PrintAi($"AGENDA {faction} ({state.Persona.Name}): {state.Agenda.Name} -> {to.Name} after {state.Turns} turns ({why}). {to.Description}".TrimEnd());
                break;
            }
        Store(faction, next);
    }

    /// <summary>Each faction's persona, agenda and own turns on it, as "PersonaId/AgendaId/Turns", for a save file.</summary>
    public static Dictionary<Faction, string> Snapshot() =>
        _states.ToDictionary(p => p.Key, p => $"{p.Value.Persona.Id}/{p.Value.Agenda?.Id}/{p.Value.Turns}");

    /// <summary>A save's personas and agendas, taken up when the loaded game first asks.</summary>
    public static void Restore(Dictionary<Faction, string> saved)
    {
        if (saved == null) return;
        lock (Gate)
        {
            _restored = saved.ToDictionary(p => p.Key, p =>
            {
                string[] parts = p.Value.Split('/');
                return (parts[0], parts.ElementAtOrDefault(1), int.TryParse(parts.ElementAtOrDefault(2), out int turns) ? turns : 0);
            });
            _builtFor = null;
        }
    }

    // ── Building ────────────────────────────────────────────────────────────

    /// <summary>Rolls every faction's persona once a game (keyed by its game state), or takes it from a save or the skirmish screen.</summary>
    private static void Ensure()
    {
        object game = GameSession.Current?.GameState;
        if (game == null || ReferenceEquals(game, _builtFor)) return;
        lock (Gate)
        {
            if (ReferenceEquals(game, _builtFor)) return;
            _data ??= Load();
            // Taken once, so a skirmish's picks never carry into a later lobby game.
            Dictionary<Faction, string> chosen = Chosen;
            Chosen = null;
            Dictionary<Faction, State> states = new();
            foreach (Faction faction in StaticGameData.PlayableFactions)
            {
                if (!_data.TryGetValue(faction.ToString(), out FactionPersonas own) || own.Personas is not { Count: > 0 } personas) continue;
                (string Persona, string Agenda, int Turns) restored = default;
                bool fromSave = _restored?.TryGetValue(faction, out restored) == true;
                PersonaData persona = Pick(faction, personas, fromSave ? restored.Persona : chosen?.GetValueOrDefault(faction));
                AgendaData agenda = own.Agendas?.FirstOrDefault(a => a.Id == (fromSave ? restored.Agenda : persona.Start))
                                    ?? own.Agendas?.FirstOrDefault(a => a.Id == persona.Start) ?? own.Agendas?.FirstOrDefault();
                (double[] pull, bool[] targets) = Applies(faction) ? PullOf(agenda, own.Spaces) : default;
                states[faction] = new State(own, persona, agenda, pull, targets, -1, fromSave ? restored.Turns : 0);
            }
            _states = states;
            _restored = null;
            _builtFor = game;
            foreach ((Faction faction, State state) in states.Where(p => Applies(p.Key)))
                DebugUtilities.PrintAi(Announce(faction, state));
        }
    }

    /// <summary>"AI persona GERMANY: Sea Lion. Starves ... Agenda now Battle of the Atlantic: Hold the Channel coast ..."</summary>
    private static string Announce(Faction faction, State state)
    {
        string text = $"AI persona {faction}: {state.Persona.Name}. {state.Persona.Description}".TrimEnd();
        return state.Agenda == null ? text : $"{text} Agenda now {state.Agenda.Name}: {state.Agenda.Description}".TrimEnd();
    }

    /// <summary>
    /// The cards <paramref name="faction"/>'s persona starts with in its opening hand, while a bot plays it: a person's
    /// faction gets none, nor does a Normal AI. <c>bot_persona_cards=all|none|AXIS|ALLIES</c>, all by default.
    /// </summary>
    public static IReadOnlyList<string> StartCards(Faction faction)
    {
        if (AiSeatRuntime.DifficultyOf(faction) == AiDifficulty.Normal) return Array.Empty<string>();
        if (!Applies(faction) || !BotPlays(faction) || !BotSides.Includes("bot_persona_cards", "all", faction)) return Array.Empty<string>();
        if (For(faction) is not { } state) return Array.Empty<string>();
        // The faction's own (a Build Navy for every UK persona), then the persona's; a chance group deals one of its cards.
        List<JsonElement> entries = (state.Faction.StartCards ?? new()).Concat(state.Persona.StartCards ?? new()).ToList();
        List<string> cards = new();
        for (int i = 0; i < entries.Count; i++)
            if (Resolve(entries[i], faction, i) is { } card) cards.Add(card);
        return cards;
    }

    /// <summary>
    /// A start card entry's card: the name itself, or one of a chance group's, each as likely. Rolled from the game seed with
    /// its own stream (as the persona is), so the game's draws are untouched and a seed deals the same cards again.
    /// </summary>
    private static string Resolve(JsonElement entry, Faction faction, int index)
    {
        if (entry.ValueKind == JsonValueKind.String) return entry.GetString();
        if (entry.ValueKind != JsonValueKind.Array) return null;
        List<string> group = entry.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).ToList();
        if (group.Count == 0) return null;
        return group[new Random(Mix(GameRandom.Seed, (int)faction, index)).Next(group.Count)];
    }

    /// <summary>
    /// A well-spread seed from <paramref name="parts"/> (SplitMix64 steps). System.Random seeded with near values draws near
    /// values first: seeded off the persona roll's seed, the chance group followed the persona every time.
    /// </summary>
    private static int Mix(params int[] parts)
    {
        ulong z = 0x9E3779B97F4A7C15;
        foreach (int part in parts)
        {
            z = unchecked((z ^ (uint)part) + 0x9E3779B97F4A7C15);
            z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9);
            z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EB);
            z ^= z >> 31;
        }
        return (int)(z & 0x7FFFFFFF);
    }

    private static object _startFor;
    private static Dictionary<Faction, HashSet<int>> _startIds = new();

    /// <summary>Remembers the cards dealt as <paramref name="faction"/>'s start cards, kept through the opening discard (setup, host).</summary>
    public static void MarkStartCards(Faction faction, IEnumerable<int> cardIds)
    {
        lock (Gate)
        {
            object game = GameSession.Current?.GameState;
            if (!ReferenceEquals(game, _startFor)) { _startIds = new(); _startFor = game; }
            _startIds[faction] = cardIds.ToHashSet();
        }
    }

    /// <summary>Whether <paramref name="cardId"/> is one of <paramref name="faction"/>'s start cards and its first card play has not come yet.</summary>
    public static bool IsStartCard(Faction faction, int cardId)
    {
        lock (Gate)
            return ReferenceEquals(GameSession.Current?.GameState, _startFor) && _startIds.TryGetValue(faction, out var ids) && ids.Contains(cardId);
    }

    /// <summary>A persona id per faction for the next game, picked on the skirmish screen; taken once, when that game's personas are rolled.</summary>
    public static Dictionary<Faction, string> Chosen { get; set; }

    /// <summary>The personas <paramref name="faction"/> can play, in the data's order; empty without any. For the skirmish screen.</summary>
    public static IReadOnlyList<PersonaData> PersonasOf(Faction faction)
    {
        lock (Gate) _data ??= Load();
        return _data.GetValueOrDefault(faction.ToString())?.Personas ?? new List<PersonaData>();
    }

    /// <summary>The persona named by a save, the skirmish screen or <c>bot_persona_FACTION</c>, else one rolled from the game seed.</summary>
    private static PersonaData Pick(Faction faction, List<PersonaData> personas, string saved)
    {
        string wanted = saved ?? CliArgs.Get($"bot_persona_{faction}", "");
        if (personas.FirstOrDefault(p => p.Id == wanted) is { } named) return named;
        return personas[new Random(unchecked(GameRandom.Seed * 31 + (int)faction * 7919)).Next(personas.Count)];
    }

    /// <summary>The faction on <paramref name="agenda"/> from this turn, which counts as its first.</summary>
    private static State Follow(Faction faction, State current, AgendaData agenda, int turn)
    {
        (double[] pull, bool[] targets) = Applies(faction) ? PullOf(agenda, current.Faction.Spaces) : default;
        return current with { Agenda = agenda, Pull = pull, Targets = targets, ReviewedTurn = turn, Turns = 1 };
    }

    private static void Store(Faction faction, State state)
    {
        lock (Gate) _states = new Dictionary<Faction, State>(_states) { [faction] = state };
    }

    /// <summary>Every agenda of <paramref name="faction"/> with its pull, whichever its persona follows: for the space map dump.</summary>
    internal static List<(AgendaData Agenda, double[] Pull, bool[] Targets)> AllPulls(Faction faction)
    {
        lock (Gate) _data ??= Load();
        FactionPersonas own = _data.GetValueOrDefault(faction.ToString());
        return own?.Agendas?.Select(a => { (double[] pull, bool[] targets) = PullOf(a, own.Spaces); return (a, pull, targets); }).ToList() ?? new();
    }

    /// <summary>Whether <paramref name="countryId"/> is a space <paramref name="faction"/>'s agenda names, to go to or to avoid.</summary>
    public static bool IsTarget(Faction faction, int countryId)
    {
        if (!ReferenceEquals(_builtFor, GameSession.Current?.GameState) || !BotPlays(faction) || !_states.TryGetValue(faction, out State state)) return false;
        return state.Targets != null && countryId >= 0 && countryId < state.Targets.Length && state.Targets[countryId];
    }

    /// <summary>
    /// Per space, the best of each target's weight × <see cref="Decay"/> per step from it (on the target alone for a holding
    /// agenda), times <see cref="Weight"/>; a negative
    /// weight is a space to avoid, <see cref="AvoidVp"/> times it on that space alone. Then the faction's own <paramref name="spaces"/>, whatever the
    /// agenda, each added flat to its space. <c>Targets</c> marks every space either names.
    /// </summary>
    private static (double[] Pull, bool[] Targets) PullOf(AgendaData agenda, Dictionary<string, double> spaces)
    {
        Dictionary<string, double> targets = agenda?.Targets ?? new();
        if (targets.Count == 0 && spaces is not { Count: > 0 }) return default;
        int size = CountryState.AllCountryStates.Max(c => c.Id) + 1;
        double[] pull = new double[size];
        bool[] named = new bool[size];
        foreach ((string name, double weight) in targets.Where(t => t.Value > 0))
        {
            if (CountryState.ForName(name) is not { } target) { GD.PushWarning($"Persona target {name} is not a space"); continue; }
            int[] steps = SpaceMaps.StepsFor(target.Id);
            named[target.Id] = true;
            // A holding agenda (Defend Italy) wants its spaces themselves, not the way beyond them: no spread.
            for (int id = 0; id < steps.Length; id++)
                if (steps[id] < int.MaxValue && (!agenda.Hold || steps[id] == 0))
                    pull[id] = Math.Max(pull[id], Weight * weight * Math.Pow(Decay, steps[id]));
        }
        foreach ((string name, double weight) in targets.Where(t => t.Value < 0))
        {
            if (CountryState.ForName(name) is not { } avoid) { GD.PushWarning($"Persona target {name} is not a space"); continue; }
            pull[avoid.Id] = AvoidVp * weight;
            named[avoid.Id] = true;
        }
        foreach ((string name, double value) in spaces ?? new())
        {
            if (CountryState.ForName(name) is not { } space) { GD.PushWarning($"Persona space {name} is not a space"); continue; }
            pull[space.Id] += value;
            named[space.Id] = true;
        }
        return (pull, named);
    }

    /// <summary>Drops the loaded personas, so the next game or skirmish screen reads the persona editor's latest.</summary>
    public static void Reload()
    {
        lock (Gate) _data = null;
    }

    private static Dictionary<string, FactionPersonas> Load()
    {
        string path = PersonaOverrides.ActivePath;
        try
        {
            Dictionary<string, FactionPersonas> data = PersonaOverrides.Read(path);
            if (path != PersonaOverrides.DefaultPath) GD.Print($"AI personas read from the persona editor's copy, {path}");
            // A persona naming an agenda its faction does not have would silently never start on it or switch to it.
            foreach ((string faction, FactionPersonas own) in data)
            {
                HashSet<string> ids = own.Agendas?.Select(a => a.Id).ToHashSet() ?? new();
                foreach (PersonaData persona in own.Personas ?? new())
                foreach (string id in (persona.Switch ?? new()).SelectMany(s => (s.From ?? new()).Append(s.To)).Append(persona.Start))
                    if (id != null && !ids.Contains(id)) GD.PushWarning($"Persona {faction} {persona.Id} names agenda {id}, which {faction} does not have");
            }
            return data;
        }
        catch (Exception e)
        {
            GD.PushError($"Could not read {path}: {e.Message}");
            return new();
        }
    }

    // ── Conditions ──────────────────────────────────────────────────────────

    /// <summary>Whether every condition <paramref name="when"/> sets holds now; <paramref name="why"/> names them for the log.</summary>
    private static bool Holds(AgendaWhen when, Faction faction, AgendaData agenda, out string why)
    {
        BoardState live = BoardState.Live;
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        bool Ours(string name) => CountryState.ForName(name) is { } c && live.UnitsIn(c).Keys.Any(f => StaticGameData.FactionTeamForFaction(f) == team);
        bool Theirs(CountryState c) => live.UnitsIn(c).Keys.Any(f => StaticGameData.FactionTeamForFaction(f) != team);
        bool Near(string name) => CountryState.ForName(name) is { } c
                                  && (Theirs(c) || c.ConnectedCountryIds.Any(id => CountryState.ForId(id) is { } n && Theirs(n)));
        List<string> met = new();
        bool Check(bool ok, string text) { if (ok) met.Add(text); return ok; }

        int round = GameFlow.Instance?.Round ?? 0;
        bool holds = (when.RoundAtLeast is not { } r || Check(round >= r, $"round {round}"))
            && (when.Holds is not { Count: > 0 } all || Check(all.All(Ours), "holds " + string.Join(", ", all)))
            && (when.HoldsAny is not { Count: > 0 } any || Check(any.Any(Ours), "holds one of " + string.Join(", ", any)))
            && (when.EnemyHolds is not { Count: > 0 } lost || Check(lost.Any(n => CountryState.ForName(n) is { } c && Theirs(c)), "enemy in " + string.Join("/", lost)))
            && (when.EnemyNear is not { Count: > 0 } near || Check(near.Any(Near), "enemy near " + string.Join("/", near)))
            && (when.NoEnemyNear is not { Count: > 0 } clear || Check(!clear.Any(Near), "no enemy near " + string.Join("/", clear)))
            && (when.CapitalThreatened is not { } threat || Check(BotThreats.CapitalThreatened(faction) == threat, threat ? "capital threatened" : "capital safe"))
            && (when.TargetsHeld is not true || Check(agenda.Targets?.Where(t => t.Value >= 1).All(t => Ours(t.Key)) == true, "targets held"));
        why = string.Join(", ", met);
        return holds;
    }
}

/// <summary>A faction's entry in QGData_Personas.json: the agendas its personas share, and the personas.</summary>
public sealed class FactionPersonas
{
    /// <summary>Space (country UniqueName) to a value added to its worth for this faction under every agenda, not spread: North Sea +1.</summary>
    public Dictionary<string, double> Spaces { get; set; }
    public List<AgendaData> Agendas { get; set; }
    public List<PersonaData> Personas { get; set; }
    /// <summary>Cards every persona of this faction is dealt in its opening hand, before its own; entries as in <see cref="PersonaData.StartCards"/>.</summary>
    public List<JsonElement> StartCards { get; set; }
}

/// <summary>One persona of a faction: the agenda it starts on, and when it moves to another.</summary>
public sealed class PersonaData
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    /// <summary>The agenda id it starts on; the faction's first when unset.</summary>
    public string Start { get; set; }
    /// <summary>Rules tried in order at each own card play, once the agenda has had its minimum turns; the first that holds switches.</summary>
    public List<AgendaSwitch> Switch { get; set; }
    /// <summary>
    /// Cards an AI seat playing this persona is dealt in its opening hand, first listed first. Each entry is a card UniqueName,
    /// or a chance group, a list of them of which one is dealt, each as likely: <c>[ "EventForcedConscription", "BuildArmy" ]</c>.
    /// </summary>
    public List<JsonElement> StartCards { get; set; }
}

/// <summary>One agenda: where the faction heads, and which cards it keeps.</summary>
public sealed class AgendaData
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    /// <summary>Target spaces (country UniqueName) by weight, 1 the main ones: space value is pulled toward them. A negative weight is a space to avoid.</summary>
    public Dictionary<string, double> Targets { get; set; }
    /// <summary>Cards (card UniqueName) by the VP they are never priced below while held.</summary>
    public Dictionary<string, double> Cards { get; set; }
    /// <summary>True for an agenda that holds its targets: their pull counts on them alone, not spread to the spaces around.</summary>
    public bool Hold { get; set; }
}

public sealed class AgendaSwitch
{
    /// <summary>The agenda ids the rule applies on; any agenda when unset.</summary>
    public List<string> From { get; set; }
    /// <summary>The agenda id to switch to.</summary>
    public string To { get; set; }
    public AgendaWhen When { get; set; }
}

/// <summary>Conditions on the live board, all of those set must hold. Space names are country UniqueNames.</summary>
public sealed class AgendaWhen
{
    public int? RoundAtLeast { get; set; }
    /// <summary>The team has a piece in each.</summary>
    public List<string> Holds { get; set; }
    /// <summary>The team has a piece in at least one.</summary>
    public List<string> HoldsAny { get; set; }
    /// <summary>An enemy piece stands in at least one.</summary>
    public List<string> EnemyHolds { get; set; }
    /// <summary>An enemy piece stands in or next to at least one.</summary>
    public List<string> EnemyNear { get; set; }
    /// <summary>No enemy piece stands in or next to any.</summary>
    public List<string> NoEnemyNear { get; set; }
    /// <summary>An enemy piece is (true) or is not (false) in or next to the capital.</summary>
    public bool? CapitalThreatened { get; set; }
    /// <summary>The team holds every target of weight 1 or more.</summary>
    public bool? TargetsHeld { get; set; }
}
