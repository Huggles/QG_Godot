using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Settings fixed for one whole session and identical on every peer: which expansions and which ruleset
/// this game is played with.
///
/// Set by <see cref="MultiplayerSession.StartSession"/> on every peer, from the list the host resolved,
/// before the game mode builds any state. Unlike GameFlow.OpeningDiscardEnabled, which only the host
/// reads, this cannot be host-only: an expansion changes what every peer builds for itself (units, decks,
/// the step table), so a peer that disagreed would desync from the first event.
/// </summary>
public static class GameOptions
{
    /// <summary>This session's expansions, in <see cref="ExpansionIds"/> order. Empty for the base game.</summary>
    public static IReadOnlyList<string> EnabledExpansions { get; private set; } = Array.Empty<string>();

    public static bool IsExpansionEnabled(string id) => EnabledExpansions.Contains(id);

    /// <summary>What those expansions and the ruleset add to the rules, e.g. extra turn steps. Empty for the base game.</summary>
    public static RuleSet Rules { get; private set; } = new();

    /// <summary>This session's ruleset (see <see cref="RulesetDefinition"/>), or null for the standard game.</summary>
    public static RulesetDefinition Ruleset { get; private set; }

    /// <summary>The text <see cref="Ruleset"/> was parsed from, exactly as the host sent it: what a save embeds. Empty for the standard game.</summary>
    public static string RulesetJson { get; private set; } = string.Empty;

    /// <summary>
    /// Fixes this session's expansions and ruleset (its text; empty for the standard game). Throws when this install
    /// cannot play an expansion or the ruleset: stopping here beats a desync several turns in.
    /// </summary>
    public static void SetForSession(IEnumerable<string> expansionIds, string rulesetJson = null)
    {
        List<string> ids = ExpansionIds.Normalize(expansionIds);
        List<string> missing = ExpansionRegistry.Unavailable(ids);
        if (missing.Count > 0)
            throw new InvalidOperationException($"This game is played with {ExpansionIds.Describe(ids)}, which cannot be played here: {string.Join("; ", missing)}");

        RulesetDefinition ruleset = string.IsNullOrEmpty(rulesetJson) ? null : RulesetDefinition.Parse(rulesetJson, "sent by the host");
        RuleSet rules = RuleSet.For(ids);
        // After the expansions, so a ruleset has the last word on any setting both touch.
        ruleset?.Configure(rules);

        EnabledExpansions = ids;
        Ruleset = ruleset;
        RulesetJson = rulesetJson ?? string.Empty;
        Rules = rules;
        DebugUtilities.PrintPeer($"Session expansions: {ExpansionIds.Describe(ids)}; ruleset: {RulesetLibrary.Describe(ruleset)}");
    }
}
