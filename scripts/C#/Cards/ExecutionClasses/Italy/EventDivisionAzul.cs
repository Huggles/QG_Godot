using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;

public partial class EventDivisionAzul : EventCardLogic
{
    // No Targets() override, deliberately: the discarded Response card is chosen at random from a face-down
    // pile, and Targets() goes on the wire in InputRequest.CardTargetPreviews, so naming it would leak hidden cards.

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep>
        {
            // Live: a random card, as the text says. On a fork: the first, so a search gives the same answer every run.
            new ResultStep(this, Choose.Fixed(c => {
                List<int> responses = c.Board.ForFaction(Faction.SOVIET).Response;
                if (responses.Count == 0) return null;
                int cardId = responses[c.Board.IsLive ? GameRandom.Next(responses.Count) : 0];
                return new DiscardHandCardsChangeEvent(Faction, Faction.SOVIET, new List<int> { cardId }).WithoutAnimations();
            }).BeforePrompt(async () => {
                await new ShowActionLabelPresentationEvent(Faction, $"{Faction.WithPlayer()} plays Division Azul: a random Soviet Response card is discarded").Apply();
                await Task.Delay(GameSettings.DurationMedium);
            }))
            .WithCondition(() => Condition.Build(new Condition.CustomCondition(s =>
                s.Board.ForFaction(Faction.SOVIET).Response.Count > 0), this))
            .WithGuidance("Discard a random Soviet Response card from the table")
        };
    }
}
