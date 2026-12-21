using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>One ruleset file found by <see cref="RulesetLibrary"/>.</summary>
public sealed class RulesetInfo
{
    /// <summary>The file name without ".json": what <c>ruleset=</c> and the menus use.</summary>
    public string Id { get; init; }

    public string Path { get; init; }

    /// <summary>The file's text, exactly as it travels to the peers and into a save.</summary>
    public string Json { get; init; }

    public RulesetDefinition Definition { get; init; }

    /// <summary>Key <c>RULESET_&lt;ID&gt;_TITLE</c>, falling back to the file's English.</summary>
    public string DisplayTitle => Localization.TranslateOr(KeyPrefix + "_TITLE", Definition.Title ?? Id.Replace('_', ' '));

    public string DisplayDescription => Localization.TranslateOr(KeyPrefix + "_DESCRIPTION", Definition.Description ?? string.Empty);

    private string KeyPrefix => "RULESET_" + Id.ToUpperInvariant();
}

/// <summary>
/// The rulesets this install ships, base game only, so a choice never decides who may join. The standard game is
/// no ruleset: a null id in the menus, empty text on the wire and in a save.
/// </summary>
public static class RulesetLibrary
{
    public const string Folder = "res://assets/data/rulesets/";

    private static List<RulesetInfo> _all;

    public static IReadOnlyList<RulesetInfo> All => _all ??= Discover();

    public static List<RulesetInfo> Offered() => All.Where(r => GameContext.IsDebugMode || !r.Definition.IsDebug).ToList();

    public static RulesetInfo Find(string id)
        => string.IsNullOrEmpty(id) ? null : All.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The session text for <paramref name="id"/>: empty for the standard game (null, none, standard); throws on an unknown id.</summary>
    public static string JsonFor(string id)
    {
        if (string.IsNullOrEmpty(id) || string.Equals(id, "none", StringComparison.OrdinalIgnoreCase)
            || string.Equals(id, "standard", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        return Find(id)?.Json
               ?? throw new Exception($"Unknown ruleset '{id}'. Available: {(All.Count > 0 ? string.Join(", ", All.Select(r => r.Id)) : "none")}");
    }

    public static string Describe(RulesetDefinition ruleset)
        => ruleset == null ? TranslationServer.Translate("RULESET_STANDARD") : ruleset.Title ?? "Unnamed ruleset";

    private static List<RulesetInfo> Discover()
    {
        List<RulesetInfo> found = new();
        using DirAccess dir = DirAccess.Open(Folder);
        if (dir == null) return found;

        foreach (string fileName in dir.GetFiles().Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f, StringComparer.Ordinal))
        {
            string path = Folder + fileName;
            try
            {
                string json = FileAccess.GetFileAsString(path);
                found.Add(new RulesetInfo
                {
                    Id = System.IO.Path.GetFileNameWithoutExtension(fileName),
                    Path = path,
                    Json = json,
                    Definition = RulesetDefinition.Parse(json, path),
                });
            }
            catch (Exception e)
            {
                // A broken ruleset is left out rather than taking the menus down.
                ErrorReporter.ReportLocalOnly(e, $"Loading ruleset file {path}");
            }
        }

        DebugUtilities.PrintPeer($"Rulesets: {(found.Count > 0 ? string.Join(", ", found.Select(r => r.Id)) : "none")}");
        return found;
    }
}
