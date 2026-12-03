using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

public partial class EventFlexibleResources : EventCardLogic
{
    /// <summary>
    /// The cards this may play out of the discard pile: everything in it EXCEPT this card.
    ///
    /// The exclusion is not a special case, it is the whole reason this helper exists. An Event is
    /// discarded by DeckState.PlayCard the moment it is played — before its steps run — so by the
    /// time the step below asks for the pile, this card is already sitting in it and would offer
    /// itself. Choosing it recycles the card to hand and re-plays it, which re-discards it and offers
    /// it again: a card that plays itself forever.
    ///
    /// Used by the step condition as well as the offer, so a pile holding nothing but this card
    /// leaves the step unexecutable rather than raising a prompt with no valid choice.
    /// </summary>
    private List<int> PlayableDiscardedCardIds(BoardState board) =>
        board.ForFaction(Faction).Discarded.Where(id => id != CardState.Id).ToList();

    /// <summary>
    /// The discard pile this may reach into. Card targets name no board space, so this lights nothing
    /// on the map today — it is declared because the offer is genuinely a target set, and the CLI and
    /// any future card-strip preview read the same field.
    /// </summary>
    public override TargetSet Targets() => TargetSet.Cards(PlayableDiscardedCardIds(BoardState.Live));

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep>
        {
            // A single-card pick under this card's own wording, mandatory (the text has no "may"): an empty
            // answer skips the step. Recycled to hand, then played from there, so the play is a real one.
            new RequirementStep(this, Choose.CardFrom(c => PlayableDiscardedCardIds(c.Board),
                (cardId, _) => new RecycleCardChangeEvent(Faction, Faction, cardId, RecycleDestination.Hand),
                "Choose a card from your discard pile to play"))
            .WithCondition(() => Condition.Build(new Condition.CustomCondition(s =>
                PlayableDiscardedCardIds(s.Board).Count > 0), this))
            .WithGuidance("Play a card of its choice from its discard pile"),

            // Plays exactly the card the recycle step moved to hand, read off that step's outcome.
            new PlayCardStep(this, PlayChoice.Fixed(c => ((RecycleCardChangeEvent)c.Previous.Value.Event).CardId))
            .RequiringPreviousStep()
        };
    }
}
