using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;

public partial class EventOperationMagic : EventCardLogic
{
    // No Targets() override, deliberately; see EventDivisionAzul, which this mirrors for Japan.

    public override List<CardStep> OnActivate()
    {
        return new List<CardStep>
        {
            // Live: a random card, as the text says. On a fork: the first, so a search gives the same answer every run.
            new ResultStep(this, Choose.Fixed(c => {
                List<int> responses = c.Board.ForFaction(Faction.JAPAN).Response;
                if (responses.Count == 0) return null;
                int cardId = responses[c.Board.IsLive ? GameRandom.Next(responses.Count) : 0];
                return new DiscardHandCardsChangeEvent(Faction, Faction.JAPAN, new List<int> { cardId }).WithoutAnimations();
            }).BeforePrompt(async () => {
                await new ShowActionLabelPresentationEvent(Faction, $"{Faction.WithPlayer()} plays Operation Magic: a random Japanese Response card is discarded").Apply();
                await Task.Delay(GameSettings.DurationMedium);
            }))
            .WithCondition(() => Condition.Build(new Condition.CustomCondition(s =>
                s.Board.ForFaction(Faction.JAPAN).Response.Count > 0), this))
            .WithGuidance("Discard a random Japanese Response card from the table")
        };
    }
}
