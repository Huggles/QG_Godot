using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Godot;

/// <summary>
/// The persona editor's copy of QGData_Personas.json. The game's defaults stay in res:// untouched; edits are a whole
/// edited copy in user://, which the bots read instead while it exists. Debug mode only (<see cref="GameContext.IsDebugMode"/>), and a CLI run only with
/// <c>bot_persona_overrides=true</c>, so an edit left behind never skews a batch of headless sims.
/// </summary>
public static class PersonaOverrides
{
    public const string DefaultPath = "res://assets/data/QGData_Personas.json";
    public const string EditedPath = "user://persona_overrides.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Whether the bots may read the edited copy in this process.</summary>
    public static bool Applies => GameContext.IsDebugMode && (!GameContext.IsCli || CliArgs.GetBool("bot_persona_overrides"));

    public static bool Exists => FileAccess.FileExists(EditedPath);

    /// <summary>The file the bots read: the edited copy when it exists and applies, else the defaults.</summary>
    public static string ActivePath => Applies && Exists ? EditedPath : DefaultPath;

    public static Dictionary<string, FactionPersonas> Read(string path) =>
        JsonSerializer.Deserialize<Dictionary<string, FactionPersonas>>(FileAccess.GetFileAsString(path).TrimStart('﻿'), Options) ?? new();

    /// <summary>Writes <paramref name="data"/> as the edited copy, or removes the copy when it equals the defaults.</summary>
    public static void Save(Dictionary<string, FactionPersonas> data, Dictionary<string, FactionPersonas> defaults)
    {
        if (Json(data) == Json(defaults)) { Reset(); return; }
        using (FileAccess file = FileAccess.Open(EditedPath, FileAccess.ModeFlags.Write))
            file.StoreString(Json(data));
        BotPersonas.Reload();
    }

    /// <summary>Back to the game's defaults: the edited copy is removed.</summary>
    public static void Reset()
    {
        if (Exists) DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(EditedPath));
        BotPersonas.Reload();
    }

    public static string Json(object value) => JsonSerializer.Serialize(value, Options);

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(Json(value), Options);

    /// <summary>
    /// Empty collections and descriptions to null, in place, so an item emptied in the editor compares equal to one that
    /// never had them, and every faction has its lists. Returns <paramref name="data"/>.
    /// </summary>
    public static Dictionary<string, FactionPersonas> Normalize(Dictionary<string, FactionPersonas> data)
    {
        foreach (FactionPersonas own in data.Values)
        {
            own.Agendas ??= new();
            own.Personas ??= new();
            if (own.Spaces is { Count: 0 }) own.Spaces = null;
            if (own.StartCards is { Count: 0 }) own.StartCards = null;
            foreach (AgendaData agenda in own.Agendas) Normalize(agenda);
            foreach (PersonaData persona in own.Personas) Normalize(persona);
        }
        return data;
    }

    public static void Normalize(AgendaData agenda)
    {
        if (agenda.Targets is { Count: 0 }) agenda.Targets = null;
        if (agenda.Cards is { Count: 0 }) agenda.Cards = null;
        if (string.IsNullOrEmpty(agenda.Description)) agenda.Description = null;
    }

    public static void Normalize(PersonaData persona)
    {
        if (persona.StartCards is { Count: 0 }) persona.StartCards = null;
        if (persona.Switch is { Count: 0 }) persona.Switch = null;
        if (string.IsNullOrEmpty(persona.Description)) persona.Description = null;
        foreach (AgendaSwitch rule in persona.Switch ?? new())
        {
            if (rule.From is { Count: 0 }) rule.From = null;
            if (rule.When is not { } when) continue;
            List<string> Trim(List<string> list) => list is { Count: > 0 } ? list : null;
            when.Holds = Trim(when.Holds);
            when.HoldsAny = Trim(when.HoldsAny);
            when.EnemyHolds = Trim(when.EnemyHolds);
            when.EnemyNear = Trim(when.EnemyNear);
            when.NoEnemyNear = Trim(when.NoEnemyNear);
        }
    }

    /// <summary>Whether two items read the same once both are normalized; neither is changed.</summary>
    public static bool Same<T>(T a, T b, Action<T> normalize) where T : class
    {
        if (a == null || b == null) return a == b;
        T x = Clone(a), y = Clone(b);
        normalize(x);
        normalize(y);
        return Json(x) == Json(y);
    }

    /// <summary>A start card entry as its cards: one for a fixed card, several for a chance group.</summary>
    public static List<string> Cards(JsonElement entry) => entry.ValueKind switch
    {
        JsonValueKind.String => new List<string> { entry.GetString() },
        JsonValueKind.Array => entry.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).ToList(),
        _ => new List<string>(),
    };

    /// <summary>The start card entry for <paramref name="cards"/>: the name itself for one, a chance group for several.</summary>
    public static JsonElement Entry(List<string> cards) =>
        cards.Count == 1 ? JsonSerializer.SerializeToElement(cards[0]) : JsonSerializer.SerializeToElement(cards);
}
