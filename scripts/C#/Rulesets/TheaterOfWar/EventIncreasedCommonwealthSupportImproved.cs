using System.Collections.Generic;
using System.Linq;

/// <summary>Improved Theater of War: "Discard 3 cards from your hand to recruit a United Kingdom Army in India, Australia, or Canada."</summary>
public partial class EventIncreasedCommonwealthSupportImproved : EventCardLogic
{
    private const int DiscardCost = 3;
    private static readonly List<Country> targetCountries = [Country.India, Country.Australia, Country.Canada];

    private List<CountryState> RecruitTargets(BoardState board) =>
        board.RecruitableLand(Faction).Where(cs => targetCountries.Contains(cs.Country)).ToList();

    // This card itself may still be counted in hand while it resolves; it cannot pay for itself.
    private bool CanPay(GameSituation s) => s.Board.ForFaction(Faction).Hand.Count(id => id != CardState.Id) >= DiscardCost;

    public override TargetSet Targets() => TargetSet.Countries(RecruitTargets(BoardState.Live));

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep> {
            new ResultStep(this, Choose.CountryFrom(c => RecruitTargets(c.Board).ToCountryIds(),
                (countryId, _) => new DeployUnitChangeEvent(Faction, countryId, DeployType.RECRUIT)))
            .WithPrice(StepPrice.HandDiscard(this, DiscardCost, CanPay))
            .WithCondition(() => Condition.Build(new Condition.CustomCondition(s => RecruitTargets(s.Board).Count > 0), this))
            .WithGuidance("Discard 3 cards from hand to recruit an army in India, Australia, or Canada"),
        };
    }
}
