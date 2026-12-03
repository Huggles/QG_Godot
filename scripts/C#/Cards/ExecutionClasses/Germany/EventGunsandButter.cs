using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;

public partial class EventGunsAndButter : EventCardLogic
{
    private const string OPT_BUILD_ARMY  = "Build Army";
    private const string OPT_BUILD_NAVY  = "Build Navy";
    private const string OPT_LAND_BATTLE = "Land Battle";
    private const string OPT_SEA_BATTLE  = "Sea Battle";

    /// <summary>
    /// The card offers a choice of four actions, so it reports the union of all four: every space it
    /// could build in and everything it could attack. The same six expressions the option list and the
    /// step's four branches are built from.
    /// </summary>
    public override TargetSet Targets() =>
        TargetSet.Countries(CountryState.BuildableLand(Faction))
            .Plus(TargetSet.Countries(CountryState.BuildableSea(Faction)))
            .Plus(TargetSet.EmptyBattleCountries(CountryState.AttackableLandIds(Faction)))
            .Plus(TargetSet.Units(UnitState.AttackableArmyIds(Faction)))
            .Plus(TargetSet.EmptyBattleCountries(CountryState.AttackableSeaIds(Faction)))
            .Plus(TargetSet.Units(UnitState.AttackableNavyIds(Faction)));

    /// <summary>
    /// Every action at once, for a projection: build spaces (land or sea, by the space), empty spaces to battle, and
    /// units to battle. An empty space to battle is its own kind, so it never reads as a build there.
    /// </summary>
    private List<TargetRef> AllActions(BoardState board) =>
        board.BuildableLandIds(Faction).Concat(board.BuildableSeaIds(Faction)).Select(id => new TargetRef(TargetKind.Country, id))
            .Concat(board.AttackableLandIds(Faction).Concat(board.AttackableSeaIds(Faction)).Select(id => new TargetRef(TargetKind.EmptyBattleCountry, id)))
            .Concat(board.AttackableArmies(Faction).Concat(board.AttackableNavies(Faction)).Select(u => new TargetRef(TargetKind.Unit, u.Id)))
            .ToList();

    private ChangeEvent ActionEvent(TargetRef action, BoardState board) => action.Kind switch
    {
        TargetKind.Country => new DeployUnitChangeEvent(Faction, action.Id, DeployType.BUILD),
        TargetKind.EmptyBattleCountry => new BattleTarget(action.Id, TargetType.COUNTRY).ToAttackChangeEvent(Faction, board),
        _ => new BattleTarget(action.Id, TargetType.UNIT).ToAttackChangeEvent(Faction, board),
    };

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep> {
            // Live: the action, then its target, two prompts; a projection picks from all of them at once.
            new ResultStep(this, Choose.Custom(c => AllActions(c.Board), (action, c) => ActionEvent(action, c.Board), async (_, _) => {
                // Each available action with the targets it leads to, which a bot values the option by.
                List<string> options = new();
                List<List<TargetRef>> optionTargets = new();
                void Offer(string option, IEnumerable<TargetRef> targets)
                {
                    List<TargetRef> list = targets.ToList();
                    if (list.Count == 0) return;
                    options.Add(option);
                    optionTargets.Add(list);
                }
                static IEnumerable<TargetRef> Refs(TargetKind kind, IEnumerable<int> ids) => ids.Select(id => new TargetRef(kind, id));
                Offer(OPT_BUILD_ARMY, Refs(TargetKind.Country, CountryState.BuildableLand(Faction).ToCountryIds()));
                Offer(OPT_BUILD_NAVY, Refs(TargetKind.Country, CountryState.BuildableSea(Faction).ToCountryIds()));
                Offer(OPT_LAND_BATTLE, Refs(TargetKind.EmptyBattleCountry, CountryState.AttackableLandIds(Faction)).Concat(Refs(TargetKind.Unit, UnitState.AttackableArmyIds(Faction))));
                Offer(OPT_SEA_BATTLE, Refs(TargetKind.EmptyBattleCountry, CountryState.AttackableSeaIds(Faction)).Concat(Refs(TargetKind.Unit, UnitState.AttackableNavyIds(Faction))));

                var actionResp = await new InputRequest.SelectOptionRequestHandler(
                    Faction, options, "Choose an action") { OptionTargets = optionTargets }.BroadCast();
                string selected = options[actionResp.ResponseCardIds[0]];

                // Execute the chosen action
                ChangeEvent result = null;
                if (selected == OPT_BUILD_ARMY)
                {
                    int armyCountryId = (await new InputRequest.SelectCountryRequestHandler(Faction, CountryState.BuildableLand(Faction).ToCountryIds()).BroadCast()).ResponseCountryIds[0];
                    result = new DeployUnitChangeEvent(Faction, armyCountryId, DeployType.BUILD);
                }
                else if (selected == OPT_BUILD_NAVY)
                {
                    int navyCountryId = (await new InputRequest.SelectCountryRequestHandler(Faction, CountryState.BuildableSea(Faction).ToCountryIds()).BroadCast()).ResponseCountryIds[0];
                    result = new DeployUnitChangeEvent(Faction, navyCountryId, DeployType.BUILD);
                }
                else if (selected == OPT_LAND_BATTLE)
                {
                    var landResp = await new InputRequest.SelectBattleTargetRequestHandler(Faction, CountryState.AttackableLandIds(Faction), UnitState.AttackableArmyIds(Faction)).BroadCast();
                    BattleTarget landTarget = landResp.ResponseCountryIds.Count > 0
                        ? new BattleTarget(landResp.ResponseCountryIds[0], TargetType.COUNTRY)
                        : new BattleTarget(landResp.ResponseUnitIds[0], TargetType.UNIT);
                    result = landTarget.ToAttackChangeEvent(Faction);
                }
                else if (selected == OPT_SEA_BATTLE)
                {
                    var seaResp = await new InputRequest.SelectBattleTargetRequestHandler(Faction, CountryState.AttackableSeaIds(Faction), UnitState.AttackableNavyIds(Faction)).BroadCast();
                    BattleTarget seaTarget = seaResp.ResponseCountryIds.Count > 0
                        ? new BattleTarget(seaResp.ResponseCountryIds[0], TargetType.COUNTRY)
                        : new BattleTarget(seaResp.ResponseUnitIds[0], TargetType.UNIT);
                    result = seaTarget.ToAttackChangeEvent(Faction);
                }
                // null degrades to CardStepResult.Nothing - see the implicit conversion.

                return result;
            }))
            .WithCondition(() => Condition.Build(new Condition.CustomCondition(s =>
                s.Board.BuildableLand(Faction).Any()
                || s.Board.BuildableSea(Faction).Any()
                || s.Board.AttackableArmies(Faction).Any() || s.Board.AttackableLand(Faction).Any()
                || s.Board.AttackableNavies(Faction).Any() || s.Board.AttackableSea(Faction).Any()
            ), this))
            .WithGuidance("Use this card to: build an army, build a navy, land battle, or sea battle")
        };
    }
}