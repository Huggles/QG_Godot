using System.Collections.Generic;

/// <summary>Improved Theater of War: "Recruit an Army in North Africa and a Navy in the Bay of Bengal."</summary>
public partial class EventGeneralSmutsStrengthensTiestoUKImproved : EventCardLogic
{
    private static readonly List<int> armyCountryIds = [(int)Country.NorthAfrica];
    private static readonly List<int> navyCountryIds = [(int)Country.BayOfBengal];

    public override TargetSet Targets() => TargetSet.Countries(armyCountryIds).Plus(TargetSet.Countries(navyCountryIds));

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep> {
            new ResultStep(this, Choose.CountryFrom(_ => armyCountryIds,
                (countryId, _) => new DeployUnitChangeEvent(Faction, countryId, DeployType.RECRUIT)).InNamedSpace())
            .WithCondition(() => Condition.Build(new Condition.CountryIsRecruitable(armyCountryIds, Faction), this))
            .WithGuidance("Recruit an army in North Africa"),

            new ResultStep(this, Choose.CountryFrom(_ => navyCountryIds,
                (countryId, _) => new DeployUnitChangeEvent(Faction, countryId, DeployType.RECRUIT)).InNamedSpace())
            .WithCondition(() => Condition.Build(new Condition.CountryIsRecruitable(navyCountryIds, Faction), this))
            .WithGuidance("Recruit a navy in the Bay of Bengal"),
        };
    }
}
