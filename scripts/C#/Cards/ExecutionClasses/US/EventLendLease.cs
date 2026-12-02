using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;

public partial class EventLendLease : EventCardLogic
{
    // No Targets() override: what this card offers is a CHOICE OF FACTION, and the board preview
    // draws only Country and Unit targets (InputRequest.PopulateCardTargetPreviews drops the rest).
    // Where the chosen ally then plays is not knowable at hover time — it depends on the card they
    // pick from a hand this card cannot see. TargetSet.Factions would be inert noise.

    private static readonly Faction[] Allies = { Faction.UNITED_KINGDOM, Faction.SOVIET };

    /// <summary>
    /// The ally chosen by the first step, read by the draw step. Captured rather than re-prompted:
    /// the play and the draw are separate steps now and the US must not be asked twice.
    /// </summary>
    private Faction _selectedFaction;

    /// <summary>The cards <paramref name="ally"/> may play from hand. Set explicitly: a granted out-of-turn play's
    /// default offer is empty, as its play conditions include IsFactionTurn, which fails on the US turn.</summary>
    private static List<int> PlayableFromHand(BoardState board, Faction ally) =>
        board.ForFaction(ally).Hand.Where(id => CardState.ForId(id).CardData.CardType.IsPlayedFromHand()).ToList();

    /// <summary>Live: the US picks the ally, the ally its card; -1 when it declines.</summary>
    private async Task<int> AskAllies()
    {
        var factionResp = await new InputRequest.SelectFactionRequestHandler(Faction, Allies.ToList()).BroadCast();
        _selectedFaction = (Faction)factionResp.ResponseCardIds[0];
        var cardResp = await new InputRequest.HandCardPlayRequestHandler(_selectedFaction)
        {
            TargetCardIds = PlayableFromHand(BoardState.Live, _selectedFaction)
        }.BroadCast();
        return cardResp.ResponseCardIds.Count > 0 ? cardResp.ResponseCardIds[0] : -1;
    }

    /// <summary>Who draws: live, the ally chosen; on a fork, the ally whose card the projection played.</summary>
    private Faction Drawer(GameSituation situation) => situation.Board.IsLive ? _selectedFaction
        : situation.Pool.OfType<PlayCardChangeEvent>().LastOrDefault(p => Allies.Contains(p.TriggeringFaction))?.TriggeringFaction ?? Faction.NONE;

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep>
        {
            // A projection tries every card either ally could play. An ally who declines still gets the draw below.
            new PlayCardStep(this, PlayChoice.Custom(c => Allies.SelectMany(ally => PlayableFromHand(c.Board, ally)).ToList(),
                async (_, _) => await AskAllies()))
            .WithCondition(() => Condition.Build(new Condition.CustomCondition(s =>
                s.Board.ForFaction(Faction.UNITED_KINGDOM).Hand.Count > 0 ||
                s.Board.ForFaction(Faction.SOVIET).Hand.Count > 0), this))
            .WithGuidance("Select an Allied faction to play a card and draw a card"),

            // Gated, and the gate is doing real work rather than tidiness: while the ally's card is
            // resolving, step one's StepSucceeded is still false, so a ContinueWithNextSteps fired
            // from inside THAT card's reaction windows cannot hoist this draw into the middle of it.
            new ResultStep(this, Choose.Fixed(c => Drawer(c.Situation) is var ally && ally != Faction.NONE
                ? new DrawCardsChangeEvent(Faction, ally, 1, true) : null))
            .RequiringPreviousStep()
        };
    }
}
