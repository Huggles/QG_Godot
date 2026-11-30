using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Godot;

/// <summary>
/// Each AI faction plays one of its personas (assets/data/QGData_Personas.json), rolled from the game seed. A persona moves
/// the faction's traits one step from neutral and follows one agenda at a time: a direction the faction moves into. An
/// agenda pulls space value toward its target spaces (<see cref="Pull"/>, read by <see cref="SpaceMaps"/>), keeps its
/// cards at a floor of VP when the faction weighs giving them up (<see cref="CardFloor"/>), may name the Focus enemy, and
/// switches to another agenda of the persona when one of its rules' conditions holds, checked at the faction's card play.
/// <c>bot_personas=all|none|AXIS|ALLIES</c>, all by default; <c>bot_persona_GERMANY=SeaLion</c> picks one.
/// </summary>
public static class BotPersonas
{
    private const string DataPath = "res://assets/data/QGData_Personas.json";

    /// <summary>Space value at an agenda target of weight 1 (<c>bot_agenda_weight</c>, 0.5), in units of a piece's map value.</summary>
    public static double Weight => CliArgs.GetDouble("bot_agenda_weight", 0.5);

    /// <summary>What the pull keeps per step from a target (<c>bot_agenda_decay</c>, 0.75).</summary>
    public static double Decay => CliArgs.GetDouble("bot_agenda_decay", 0.75);

    public static bool Applies(Faction faction) => BotSides.Includes("bot_personas", "all", faction) && BotTraits.Applies(faction);

    /// <summary>A faction's persona and the agenda it follows now, with that agenda's space pull.</summary>
    public sealed record State(PersonaData Persona, AgendaData Agenda, double[] Pull, int ReviewedTurn);

    private static readonly object Gate = new();
    private static Dictionary<string, List<PersonaData>> _data;
    private static object _builtFor;
    private static volatile Dictionary<Faction, State> _states = new();
    private static Dictionary<Faction, (string Persona, string Agenda)> _restored;

    /// <summary>The persona and agenda <paramref name="faction"/> plays now, or null without one.</summary>
    public static State For(Faction faction)
    {
        Ensure();
        return _states.GetValueOrDefault(faction);
    }

    /// <summary>The agenda's pull on <paramref name="countryId"/> for <paramref name="faction"/>; read from search threads, so lock-free.</summary>
    public static double Pull(Faction faction, int countryId)
    {
        if (!ReferenceEquals(_builtFor, GameSession.Current?.GameState) || !_states.TryGetValue(faction, out State state)) return 0;
        return state.Pull != null && countryId >= 0 && countryId < state.Pull.Length ? state.Pull[countryId] : 0;
    }

    /// <summary>The VP below which the faction's agenda never prices <paramref name="cardId"/> kept; 0 for a card it does not name.</summary>
    public static double CardFloor(Faction faction, int cardId)
    {
        if (!Applies(faction) || CardState.ForId(cardId)?.CardData?.UniqueName is not { } name) return 0;
        return For(faction)?.Agenda?.Cards?.GetValueOrDefault(name) ?? 0;
    }

    /// <summary>"Sea Lion: Battle of the Atlantic", for log lines and the traits view.</summary>
    public static string Describe(Faction faction) =>
        For(faction) is { } state ? $"{state.Persona.Name}: {state.Agenda?.Name ?? "-"}" : "";

    /// <summary>
    /// At <paramref name="faction"/>'s card play, once a game turn: the first switch rule of its agenda whose conditions all
    /// hold on the live board moves it to that agenda.
    /// </summary>
    public static void Review(Faction faction)
    {
        if (!Applies(faction) || For(faction) is not { Agenda: not null } state) return;
        int turn = BoardState.Live.GameTurn;
        if (state.ReviewedTurn == turn) return;

        State next = state with { ReviewedTurn = turn };
        foreach (AgendaSwitch rule in state.Agenda.Switch ?? new())
        {
            if (rule.When == null || !Holds(rule.When, faction, state.Agenda, out string why)) continue;
            AgendaData to = state.Persona.Agendas?.FirstOrDefault(a => a.Id == rule.To);
            if (to == null || to == state.Agenda) continue;
            next = Follow(faction, state.Persona, to, turn);
            DebugUtilities.PrintPeer($"AGENDA {faction} ({state.Persona.Name}): {state.Agenda.Name} -> {to.Name} ({why})");
            break;
        }
        Store(faction, next);
    }

    /// <summary>Each faction's persona and agenda ids, for a save file.</summary>
    public static Dictionary<Faction, string> Snapshot() =>
        _states.ToDictionary(p => p.Key, p => $"{p.Value.Persona.Id}/{p.Value.Agenda?.Id}");

    /// <summary>A save's personas and agendas, taken up when the loaded game first asks; its traits come from the save, not the persona.</summary>
    public static void Restore(Dictionary<Faction, string> saved)
    {
        if (saved == null) return;
        lock (Gate)
        {
            _restored = saved.ToDictionary(p => p.Key, p => (p.Value.Split('/')[0], p.Value.Split('/').ElementAtOrDefault(1)));
            _builtFor = null;
        }
    }

    // ── Building ────────────────────────────────────────────────────────────

    /// <summary>Rolls every faction's persona once a game (keyed by its game state), and sets its traits and Focus.</summary>
    private static void Ensure()
    {
        object game = GameSession.Current?.GameState;
        if (game == null || ReferenceEquals(game, _builtFor)) return;
        lock (Gate)
        {
            if (ReferenceEquals(game, _builtFor)) return;
            _data ??= Load();
            Dictionary<Faction, State> states = new();
            foreach (Faction faction in StaticGameData.PlayableFactions)
            {
                bool saved = _restored?.ContainsKey(faction) == true;
                // A faction without a persona plays at neutral, not with the last game's traits.
                if (!_data.TryGetValue(faction.ToString(), out List<PersonaData> personas) || personas.Count == 0)
                {
                    if (!saved) SetTraits(faction, null, null);
                    continue;
                }
                (string Persona, string Agenda) restored = default;
                bool fromSave = _restored?.TryGetValue(faction, out restored) == true;
                PersonaData persona = Pick(faction, personas, fromSave ? restored.Persona : null);
                AgendaData agenda = persona.Agendas?.FirstOrDefault(a => a.Id == (fromSave ? restored.Agenda : persona.Start))
                                    ?? persona.Agendas?.FirstOrDefault();
                states[faction] = new State(persona, agenda, Applies(faction) ? PullOf(agenda) : null, -1);
                if (!fromSave) SetTraits(faction, Applies(faction) ? persona : null, Applies(faction) ? agenda : null);
            }
            _states = states;
            _restored = null;
            _builtFor = game;
            if (states.Keys.Any(Applies))
                DebugUtilities.PrintPeer("AI personas: " + string.Join("; ", states.Where(p => Applies(p.Key)).Select(p => $"{p.Key} {p.Value.Persona.Name} ({p.Value.Agenda?.Name})")));
        }
    }

    /// <summary>The persona named by <c>bot_persona_FACTION</c> or a save, else one rolled from the game seed.</summary>
    private static PersonaData Pick(Faction faction, List<PersonaData> personas, string saved)
    {
        string wanted = saved ?? CliArgs.Get($"bot_persona_{faction}", "");
        if (personas.FirstOrDefault(p => p.Id == wanted) is { } named) return named;
        return personas[new Random(unchecked(GameRandom.Seed * 31 + (int)faction * 7919)).Next(personas.Count)];
    }

    /// <summary>Traits at neutral moved by the persona's steps (each -1 to +1), and the Focus enemy it or its agenda names.</summary>
    private static void SetTraits(Faction faction, PersonaData persona, AgendaData agenda)
    {
        foreach (BotTrait trait in Enum.GetValues<BotTrait>())
            BotTraits.Set(faction, trait, BotTraits.Neutral + Math.Clamp(persona?.Traits?.GetValueOrDefault(trait.ToString()) ?? 0, -1, 1));
        SetFocus(faction, agenda?.Focus ?? persona?.Focus);
    }

    private static void SetFocus(Faction faction, string focus)
    {
        if (Enum.TryParse(focus, out Faction enemy)) BotTraits.SetFocusEnemy(faction, enemy);
    }

    private static State Follow(Faction faction, PersonaData persona, AgendaData agenda, int turn)
    {
        SetFocus(faction, agenda.Focus ?? persona.Focus);
        return new State(persona, agenda, Applies(faction) ? PullOf(agenda) : null, turn);
    }

    private static void Store(Faction faction, State state)
    {
        lock (Gate) _states = new Dictionary<Faction, State>(_states) { [faction] = state };
    }

    /// <summary>Per space, the best of each target's weight × <see cref="Decay"/> per step from it, times <see cref="Weight"/>.</summary>
    private static double[] PullOf(AgendaData agenda)
    {
        if (agenda?.Targets is not { Count: > 0 } targets) return null;
        double[] pull = null;
        foreach ((string name, double weight) in targets)
        {
            if (CountryState.ForName(name) is not { } target) { GD.PushWarning($"Persona target {name} is not a space"); continue; }
            int[] steps = SpaceMaps.StepsFor(target.Id);
            pull ??= new double[steps.Length];
            for (int id = 0; id < steps.Length; id++)
                if (steps[id] < int.MaxValue) pull[id] = Math.Max(pull[id], Weight * weight * Math.Pow(Decay, steps[id]));
        }
        return pull;
    }

    private static Dictionary<string, List<PersonaData>> Load()
    {
        try
        {
            using var file = FileAccess.Open(DataPath, FileAccess.ModeFlags.Read);
            return JsonSerializer.Deserialize<Dictionary<string, List<PersonaData>>>(file.GetAsText()) ?? new();
        }
        catch (Exception e)
        {
            GD.PushError($"Could not read {DataPath}: {e.Message}");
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
            && (when.CapitalThreatened is not { } threat || Check(BotTraits.CapitalThreatened(faction) == threat, threat ? "capital threatened" : "capital safe"))
            && (when.TargetsHeld is not true || Check(agenda.Targets?.Where(t => t.Value >= 1).All(t => Ours(t.Key)) == true, "targets held"));
        why = string.Join(", ", met);
        return holds;
    }
}

/// <summary>One persona of a faction, as QGData_Personas.json writes it.</summary>
public sealed class PersonaData
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    /// <summary>Steps from neutral by trait name (BotTrait), each -1 to +1.</summary>
    public Dictionary<string, int> Traits { get; set; }
    /// <summary>The Focus enemy (a Faction name), unless the agenda names one.</summary>
    public string Focus { get; set; }
    /// <summary>The agenda id it starts on; the first when unset.</summary>
    public string Start { get; set; }
    public List<AgendaData> Agendas { get; set; }
}

/// <summary>One agenda: where the faction heads, which cards it keeps, and when it moves on.</summary>
public sealed class AgendaData
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    /// <summary>Target spaces (country UniqueName) by weight, 1 the main ones: space value is pulled toward them.</summary>
    public Dictionary<string, double> Targets { get; set; }
    /// <summary>Cards (card UniqueName) by the VP they are never priced below while held.</summary>
    public Dictionary<string, double> Cards { get; set; }
    public string Focus { get; set; }
    /// <summary>Rules tried in order at each own card play; the first whose conditions all hold switches agenda.</summary>
    public List<AgendaSwitch> Switch { get; set; }
}

public sealed class AgendaSwitch
{
    /// <summary>The agenda id of the same persona to switch to.</summary>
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
