/// <summary>The rulesClass of Debug_Ruleset.json, to exercise that path.</summary>
public sealed class DebugRulesetRules : IRulesetRules
{
    public void Configure(RuleSet rules)
    {
        rules.DiscardNothingPenaltyVP = 1;
    }
}
