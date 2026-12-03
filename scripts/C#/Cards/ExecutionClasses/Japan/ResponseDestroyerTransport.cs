using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;

public partial class ResponseDestroyerTransport : ResponseCardLogic
{
    /// <summary>
    /// The sea space that was battled: the trigger. Live, ActivationTrigger keeps it pinned until both steps are
    /// done; on a fork, the projected situation carries it.
    /// </summary>
    private CountryState TriggerSeaLocation(GameSituation situation) =>
        TriggerContextAs<BattleCountryChangeEvent>(situation)?.CountryState;

    /// <summary>The land spaces beside that sea space that can actually take an Army. Both steps
    /// offer this same list, and so does <see cref="Targets"/>.</summary>
    private List<int> AdjacentBuildable(GameSituation situation)
    {
        CountryState sea = TriggerSeaLocation(situation);
        return sea == null ? new List<int>()
            : situation.Board.BuildableLand(Faction).Where(cs => sea.ConnectedCountryStates.Contains(cs)).ToList().ToCountryIds();
    }

    public override TargetSet Targets() => TargetSet.Countries(AdjacentBuildable(GameSituation.Live));

    protected override List<Condition> CardTriggers()
    {
        return new List<Condition> {
            Condition.Build(new Condition.HasBattledAtSea(Faction).Immediately(), this)
        };
    }

    public override List<CardStep> OnActivate()
    {
        // Two builds beside the battled sea space; each offers the spaces still open.
        CardStep Build(string guidance) =>
            new ResultStep(this, Choose.CountryFrom(c => AdjacentBuildable(c.Situation),
                (countryId, _) => new DeployUnitChangeEvent(Faction, countryId, DeployType.BUILD)))
            .WithCondition(() => Condition.Build(new Condition.CustomCondition(s => AdjacentBuildable(s).Count > 0), this))
            .WithGuidance(guidance);

        return new List<CardStep> {
            Build("Build an army adjacent to a battled sea space"),
            Build("Build another army adjacent to the same sea space"),
        };
    }
}
