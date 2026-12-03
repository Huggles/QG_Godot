using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;

public partial class StatusSuperiorPlanning : StatusCardLogic
{
    // No Targets() override, deliberately. This examines the top 4 of the draw deck, which are
    // hidden until the card resolves. Targets() runs on the host and its result goes on the wire in
    // InputRequest.CardTargetPreviews, so naming those cards would leak them at hover time.
    // TargetSet.None is the correct answer, not a gap to be filled.

    /// <summary> A free look at the top of the deck: the play is untouched. </summary>
    public override bool IsFreePlayStepActivation => true;

    protected override List<Condition> CardTriggers()
    {
        return new List<Condition> {
            // "At the beginning of your turn" = the Play step with the play still unspent. See
            // StatusVolksturm for why this is not TurnStep.START. Activating it does not spend
            // the play.
            Condition.Build(new Condition.IsPlayCardStep(), this),
            Condition.Build(new Condition.IsFactionTurn(Faction), this),
            Condition.Build(new Condition.CustomCondition(s =>
                s.Board.ForFaction(Faction).Deck.Count > 0), this)
        };
    }

    private const int Peek = 4;

    /// <summary>For a projection: one of the top cards moved to the top, the others kept in order.</summary>
    private ChangeEvent Topped(int cardId, BoardState board)
    {
        List<int> deck = board.ForFaction(Faction).Deck;
        List<int> order = new List<int> { cardId };
        order.AddRange(deck.Where(id => id != cardId));
        return new ReorderDeckChangeEvent(Faction, order) { ReorderedFromTop = Math.Min(Peek, deck.Count) };
    }

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep> {
            // Live: the whole top 4 reordered. A projection tries each of them on top, the card drawn next.
            new ResultStep(this, Choose.Custom(
                c => c.Board.ForFaction(Faction).Deck.Take(Peek).Select(id => new TargetRef(TargetKind.Card, id)).ToList(),
                (card, c) => Topped(card.Id, c.Board),
                async (_, _) => {
                    DeckState deck = DeckState.ForFaction(Faction);
                    int peekCount = Math.Min(Peek, deck.DeckCardIds.Count);
                    List<int> topCards = deck.DeckCardIds.Take(peekCount).ToList();

                    var resp = await new InputRequest.ReorderCardsRequestHandler(Faction, topCards).BroadCast();
                    List<int> reorderedIds = resp.ResponseCardIds;

                    List<int> fullDeck = new List<int>(reorderedIds);
                    fullDeck.AddRange(deck.DeckCardIds.Skip(peekCount));

                    // fullDeck is the whole deck because Mutate replaces DeckCardIds outright, so the
                    // event has to be told how much of it the player actually rearranged — otherwise the
                    // history reports a four-card peek as a reorder of every card in the deck.
                    ReorderDeckChangeEvent reorderEvent = 
                        new ReorderDeckChangeEvent(Faction, fullDeck) { ReorderedFromTop = peekCount };
                    return reorderEvent;
            }))
            .WithGuidance("Examine and reorder the top 4 cards of its draw deck")
        };
    }
}
