using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// The mandatory discard every faction makes once, before the first turn starts. Hands are dealt at
/// <see cref="StaticGameData.OpeningHandSize"/> and cut down to <see cref="StaticGameData.HandSize"/>
/// here, so the opening decision is which cards to keep rather than which cards you were given.
///
/// Host-only: called from <c>GameFlow.StartGame</c>, which itself runs behind the IsServer guard in
/// MultiplayerSession. The resulting discards reach clients over the replicated ChangeEvent stream.
///
/// Gather in parallel, apply serially. Every *player* is asked at the same time — the discard has no
/// turn order — but the ChangeEvents are applied one at a time in <see cref="StaticGameData.PlayableFactions"/>
/// order. Applying them concurrently would interleave their broadcasts, GameMessage ids, state hashes
/// and animations, and no two peers would agree on the result.
/// A mulligan (RuleSet.OpeningMulligans) is applied the same way, then only those factions are asked again.
/// </summary>
public static class OpeningDiscard
{
    public static async Task Run(int numberOfCards)
    {
        if (numberOfCards <= 0) return;

        Dictionary<Faction, int> mulligansLeft = StaticGameData.PlayableFactions
            .ToDictionary(faction => faction, _ => GameOptions.Rules.OpeningMulligans);
        ConcurrentDictionary<Faction, List<int>> picks = new();
        List<Faction> asking = StaticGameData.PlayableFactions.ToList();

        while (asking.Count > 0)
        {
            ConcurrentDictionary<Faction, bool> mulligans = new();
            await Ask(asking, numberOfCards, mulligansLeft, picks, mulligans);

            asking = StaticGameData.PlayableFactions.Where(mulligans.ContainsKey).ToList();
            foreach (Faction faction in asking)
            {
                mulligansLeft[faction]--;
                await ApplyMulligan(faction);
            }
        }

        foreach (Faction faction in StaticGameData.PlayableFactions)
        {
            if (!picks.TryGetValue(faction, out List<int> cardIds) || cardIds.Count == 0) continue;

            // Silent, unlike every other discard: this fires once per faction back to back before the
            // first turn, so narrating it to the table would be five modals in a row on the way in.
            ForceDiscardHandCardsChangeEvent discardEvent =
                new ForceDiscardHandCardsChangeEvent(Faction.NONE, faction, cardIds.Count) { IsTrigger = false }
                    .WithoutAnimations();
            // Already chosen above, so Mutate must not raise a second request for it.
            discardEvent.PreselectDiscards(cardIds);
            await discardEvent.Apply();
        }
    }

    /// <summary>Asks <paramref name="factions"/> for their discard, one player's factions in turn, different players at once.</summary>
    private static async Task Ask(List<Faction> factions, int numberOfCards, Dictionary<Faction, int> mulligansLeft,
        ConcurrentDictionary<Faction, List<int>> picks, ConcurrentDictionary<Faction, bool> mulligans)
    {
        await Task.WhenAll(factions.GroupBy(PlayerFactionRegistry.GetPeerIdForFaction).Select(async peerFactions =>
        {
            foreach (Faction faction in peerFactions)
            {
                int handSize = DeckState.ForFaction(faction).HandCardIds.Count;
                if (handSize == 0) continue;

                try
                {
                    var request = new InputRequest.ForceDiscardHandCardsRequestHandler(faction, Math.Min(numberOfCards, handSize))
                        { AllowMulligan = mulligansLeft[faction] > 0 };
                    InputRequest response = await request.BroadCast();
                    if (request.AllowMulligan && response is InputRequest.ForceDiscardHandCardsRequestHandler { Mulligan: true })
                        mulligans[faction] = true;
                    else
                        picks[faction] = response.ResponseCardIds;
                }
                catch (StepSkippedException)
                {
                    // Only a host timeout / Skip decision gets here: that faction simply opens on a larger hand.
                    DebugUtilities.PrintPeerErrorRaw($"Opening discard skipped for {faction}");
                }
            }
        }));
    }

    /// <summary>The whole hand to the discard pile, and as many cards drawn in its place.</summary>
    private static async Task ApplyMulligan(Faction faction)
    {
        List<int> hand = new(DeckState.ForFaction(faction).HandCardIds);
        DebugUtilities.PrintPeer($"Opening mulligan: {faction} discards {hand.Count} and draws again");

        ForceDiscardHandCardsChangeEvent discardEvent =
            new ForceDiscardHandCardsChangeEvent(Faction.NONE, faction, hand.Count) { IsTrigger = false }.WithoutAnimations();
        discardEvent.PreselectDiscards(hand);
        await discardEvent.Apply();

        await CardPlayPool.DoChangeEvent(new DrawCardsChangeEvent(Faction.NONE, faction, hand.Count, false) { IsTrigger = false });
    }
}
