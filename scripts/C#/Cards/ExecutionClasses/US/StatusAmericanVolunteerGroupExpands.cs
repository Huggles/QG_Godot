using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

public partial class StatusAmericanVolunteerGroupExpands : StatusCardLogic, ICountryTagModifier, IUnitSupplyModifier
{
    public bool GrantsSupply(BoardState board, UnitState unit)
    {
        return StaticGameData.FactionTeamForFaction(unit.Faction) == FactionTeam.ALLIES
            && unit.Type == UnitType.ARMY
            && board.CountryOf(unit) == (int)Country.Szechuan;
    }

    public void ApplyTagModifiers(BoardState board, Faction faction)
    {
        if (StaticGameData.FactionTeamForFaction(faction) != FactionTeam.ALLIES) return;
        board.Of(CountryState.ForEnum(Country.Szechuan)).Tags.Add(Tag.Recruitable, faction);
    }

    public CountrySet ExtraRecruitable(BoardState board, Faction faction) =>
        StaticGameData.FactionTeamForFaction(faction) == FactionTeam.ALLIES ? CountrySet.Of((int)Country.Szechuan) : CountrySet.Empty;

    /// <summary>Szechuan — the space this recruits into, and the space whose Allied Armies it keeps
    /// in supply. Both halves of the card point at the same place.</summary>
    public override TargetSet Targets() =>
        TargetSet.Countries(new List<Country> { Country.Szechuan })
            .Plus(TargetSet.Units(CountryState.ForEnum(Country.Szechuan).Units.Values
                .Select(UnitState.ForId).Where(unit => GrantsSupply(BoardState.Live, unit)).ToList()));

    protected override List<Condition> CardTriggers()
    {
        return new List<Condition> {
            Condition.Build(new Condition.IsPlayCardStep(), this),
            Condition.Build(new Condition.IsFactionTurn(Faction), this),
            Condition.Build(new Condition.Not(new Condition.HasPlayedCardThisTurnStep(Faction)), this),
            Condition.Build(new Condition.CountryIsRecruitable([(int)Country.Szechuan], Faction), this)
        };
    }

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep> {
            new ResultStep(this, Choose.CountryFrom(_ => [(int)Country.Szechuan],
                (countryId, _) => new DeployUnitChangeEvent(Faction, countryId, DeployType.RECRUIT)).InNamedSpace())
            .WithPrice(StepPrice.SpendPlay(this))
            .WithPrice(StepPrice.DeckDiscard(this, 2))
            .WithCondition(() => Condition.Build(new Condition.CountryIsRecruitable([(int)Country.Szechuan], Faction), this))
            .WithGuidance("Discard top 2 deck cards to recruit an Army in Szechuan")
        };
    }
}