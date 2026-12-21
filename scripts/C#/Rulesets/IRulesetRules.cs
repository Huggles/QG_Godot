/// <summary>The code half of a ruleset, named by its "rulesClass": one instance per session, on every peer, before any state is built.</summary>
public interface IRulesetRules
{
    /// <summary>Runs after the expansions' Configure and the ruleset's own "rules" settings.</summary>
    void Configure(RuleSet rules);
}
