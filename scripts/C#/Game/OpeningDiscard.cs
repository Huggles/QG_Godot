using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
/// A mulligan (RuleSet.OpeningMulligans) is applied at once, under a lock for the same reason, and the same faction is asked again.
/// </summary>
public static class OpeningDiscard
{
    public static async Task Run(int numberOfCards)
    {
        if (numberOfCards <= 0) return;

        ConcurrentDictionary<Faction, List<int>> picks = new();
        using SemaphoreSlim applying = new(1, 1);

        // Grouped by controlling peer: one player's factions are asked one after another, different players at once.
        await Task.WhenAll(StaticGameData.PlayableFactions.GroupBy(PlayerFactionRegistry.GetPeerIdForFaction).Select(async peerFactions =>
        {
            foreach (Faction faction in peerFactions)
                await AskFaction(faction, numberOfCards, picks, applying);
        }));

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

    /// <summary>Asks one faction for its discard until it gives one, applying each mulligan it takes in between.</summary>
    private static async Task AskFaction(Faction faction, int numberOfCards, ConcurrentDictionary<Faction, List<int>> picks, SemaphoreSlim applying)
    {
        // Never offered to an AI seat: its persona plans around the opening hand it was dealt.
        int mulligansLeft = PlayerFactionRegistry.IsFactionAi(faction) ? 0 : GameOptions.Rules.OpeningMulligans;
        while (true)
        {
            int handSize = DeckState.ForFaction(faction).HandCardIds.Count;
            if (handSize == 0) return;

            try
            {
                var request = new InputRequest.ForceDiscardHandCardsRequestHandler(faction, Math.Min(numberOfCards, handSize))
                    { AllowMulligan = mulligansLeft > 0 };
                InputRequest response = await request.BroadCast();
                if (!request.AllowMulligan || response is not InputRequest.ForceDiscardHandCardsRequestHandler { Mulligan: true })
                {
                    picks[faction] = response.ResponseCardIds;
                    return;
                }
            }
            catch (StepSkippedException)
            {
                // Only a host timeout / Skip decision gets here: that faction simply opens on a larger hand.
                DebugUtilities.PrintPeerErrorRaw($"Opening discard skipped for {faction}");
                return;
            }

            mulligansLeft--;
            await applying.WaitAsync();
            try { await ApplyMulligan(faction); }
            finally { applying.Release(); }
        }
    }

    /// <summary>The whole hand shuffled back into the deck, and as many cards drawn in its place.</summary>
    private static async Task ApplyMulligan(Faction faction)
    {
        int handSize = DeckState.ForFaction(faction).HandCardIds.Count;
        DebugUtilities.PrintPeer($"Opening mulligan: {faction} shuffles {handSize} cards back and draws again");

        await new ShuffleHandIntoDeckChangeEvent(faction) { IsTrigger = false }.Apply();
        await CardPlayPool.DoChangeEvent(new DrawCardsChangeEvent(Faction.NONE, faction, handSize, false) { IsTrigger = false });
    }
}
