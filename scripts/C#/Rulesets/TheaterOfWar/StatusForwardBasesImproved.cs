using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Improved Theater of War: "Hawaii is now a Supply space for Japan. Whenever you battle in or adjacent to Hawaii,
/// recruit an Army in Hawaii." Replaces the base card's Victory Points with a passive star and a battle trigger.
/// </summary>
public partial class StatusForwardBasesImproved : StatusCardLogic, ISupplySpaceModifier
{
    private static bool NearHawaii(CountryState country) =>
        country.Country == Country.Hawaii || CountryState.ForEnum(Country.Hawaii).ConnectedCountryStates.Contains(country);

    /// <summary>Any battle of this faction's, on land or at sea, in Hawaii or a space next to it.</summary>
    private class HasBattledNearHawaii : Condition.EventCondition
    {
        private readonly Faction _faction;
        public HasBattledNearHawaii(Faction faction) { _faction = faction; }
        public override bool IsMatch(ChangeEvent ce)
            => ce is BattleCountryChangeEvent bce && bce.IsBattle && bce.TriggeringFaction == _faction && NearHawaii(bce.CountryState);
    }

    public bool AddsSupplySpace(int countryId, Faction faction) => countryId == (int)Country.Hawaii && faction == Faction;

    private bool CanRecruitInHawaii(BoardState board) => board.RecruitableLand(Faction).Any(cs => cs.Country == Country.Hawaii);

    public override TargetSet Targets() => TargetSet.Countries(new List<Country> { Country.Hawaii });

    protected override List<Condition> CardTriggers()
    {
        return new List<Condition> {
            Condition.Build(new HasBattledNearHawaii(Faction), this).Immediately(),
            Condition.Build(new Condition.CustomCondition(s => CanRecruitInHawaii(s.Board)), this)
        };
    }

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep> {
            new ResultStep(this, Choose.Fixed(_ => new DeployUnitChangeEvent(Faction, (int)Country.Hawaii, DeployType.RECRUIT)))
            .WithCondition(() => Condition.Build(new Condition.CustomCondition(s => CanRecruitInHawaii(s.Board)), this))
            .WithGuidance("Recruit an Army in Hawaii")
        };
    }
}
