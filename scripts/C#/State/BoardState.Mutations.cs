using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The writes a ChangeEvent makes, as operations on a board. <see cref="ChangeEvent.Mutate"/> calls
/// these, so the live game and a fork change by the same code; everything a board does not hold —
/// signals, animations, notifications — is the event's live-only follow-up, not this file's business.
///
/// Rule refusals throw <see cref="GameAPI.GameAPIException"/> BEFORE anything is written, as they
/// always did: ErrorReporter grades a refusal recoverable on exactly that promise.
/// </summary>
public sealed partial class BoardState
{
    /// <summary>
    /// This fork as the game would be after <paramref name="changeEvent"/>: the event's Mutate, then
    /// the tags re-derived in <paramref name="situation"/> with the event in its pool. False, and the
    /// fork left part-way, when the event cannot happen here — a rule refusal, or an event a fork cannot
    /// model. Never the live board: that changes only through ChangeEvent.Apply().
    /// </summary>
    public bool Apply(ChangeEvent changeEvent, GameSituation situation, bool cardTags = true)
    {
        if (IsLive) throw new InvalidOperationException("The live board changes only through ChangeEvent.Apply().");
        long start = SearchProfile.Now();
        // A deploy the fork would refuse is answered before it throws: the AI's searches try thousands of them a turn.
        if (changeEvent is DeployUnitChangeEvent deploy
            && RefusesDeploy(deploy.TriggeringFaction, deploy.CountryId, deploy.UnitType, deploy.DeploymentType, out _))
        {
            if (SearchProfile.On) SearchProfile.Applied(start, SearchProfile.Now(), ok: false);
            return false;
        }
        try { changeEvent.Mutate(this); }
        catch (Exception)
        {
            if (SearchProfile.On) SearchProfile.Applied(start, SearchProfile.Now(), ok: false);
            return false;
        }
        long mutated = SearchProfile.Now();
        GameStateCalculator.CalculateAll(changeEvent.RecalcScope, situation.WithBoard(this).After(changeEvent), cardTags);
        if (SearchProfile.On) SearchProfile.Applied(start, mutated, ok: true);
        return true;
    }

    // ── Units ───────────────────────────────────────────────────────────────

    /// <summary>
    /// A client applying the host's restore log has no tag snapshots, so the checks that read derived
    /// tags (buildable, recruitable, in supply, attackable) would refuse legal moves. See ReplayContext.
    /// </summary>
    private bool TrustsRecordedOutcome => IsLive && ReplayContext.IsApplyingRestoreLog;

    /// <summary>
    /// Put a unit of <paramref name="unitType"/> into a country and return its id. "Build that army
    /// again": a faction already there redeploys the SAME piece, so no pool piece is consumed and the
    /// board does not change. Otherwise the first undeployed piece in creation order is used, which is
    /// what lets every peer agree without the id on the wire.
    /// </summary>
    public int DeployUnit(Faction faction, int countryId, UnitType unitType, DeployType deployType)
    {
        if (IsLive)
            DebugUtilities.PrintPeer($"Deploying unit of type {unitType} for faction {faction} to country {countryId} with deploy type {deployType}");
        CountryState countryState = CountryState.ForId(countryId);
        Dictionary<Faction, int> units = UnitsIn(countryState);
        if (RefusesDeploy(faction, countryId, unitType, deployType, out string reason, pool: false))
        {
            string exceptionMessage = $"Cannot {deployType} unit of type {unitType} for faction {faction} to country {countryState.StaticCountryData.Label}. {reason}.";
            if (IsLive) DebugUtilities.PrintPeer(exceptionMessage);
            throw new GameAPI.GameAPIException(exceptionMessage);
        }

        // Throws GameRuleException on an empty pool, also before any write.
        int unitId = units.ContainsKey(faction) ? units[faction] : UnitPool.GetAvailableUnitForFaction(faction, unitType, this);
        units[faction] = unitId;
        ForUnit(unitId).CountryId = countryId;
        return unitId;
    }

    /// <summary>
    /// Why <see cref="DeployUnit"/> would refuse this deploy, or false when it would not: the country is not buildable or
    /// recruitable for the faction, or full, and with <paramref name="pool"/> no piece of the type is left to place.
    /// </summary>
    private bool RefusesDeploy(Faction faction, int countryId, UnitType unitType, DeployType deployType, out string reason, bool pool = true)
    {
        Dictionary<Faction, int> units = UnitsIn(CountryState.ForId(countryId));
        bool rebuildInPlace = units.ContainsKey(faction);
        TagContainer tags = Of(CountryState.ForId(countryId)).Tags;
        bool deployable = TrustsRecordedOutcome
                          || (deployType == DeployType.BUILD ? tags.Has(Tag.Buildable, faction) : tags.Has(Tag.Recruitable, faction));

        // Fullness cannot block a rebuild in place: the slot being filled is the faction's own. The two
        // reasons stay distinct — a full country and a target that stopped being legal have different
        // causes, and conflating them sends a reader of the log looking in the wrong place.
        int capacity = StaticGameData.MaxFactionsPerSpace;
        reason = !deployable ? $"Country is not {(deployType == DeployType.BUILD ? "buildable" : "recruitable")} for {faction}"
            : units.Count >= capacity && !rebuildInPlace ? $"Country is full ({units.Count}/{capacity} factions: {string.Join(", ", units.Keys)})"
            : pool && !rebuildInPlace && NextAvailableUnit(faction, unitType) < 0 ? $"No {unitType} left in the pool"
            : null;
        return reason != null;
    }

    /// <summary>
    /// Take a unit off the board, back to its pool. The reasons that must not remove a unit — in supply
    /// for a SUPPLY removal, immune or out of reach for a BATTLE — are checked on this board first.
    /// </summary>
    public void RemoveUnit(int unitId, UnitRemovalReason reason, Faction removingFaction)
    {
        UnitState unitState = UnitState.ForId(unitId);

        if (!IsDeployed(unitState))
            throw new GameAPI.GameAPIException(
                $"Cannot remove {unitState.Faction} {unitState.Type} (unit {unitId}) for {reason}: it is not on the board.");

        CountryState countryState = CountryStateOf(unitState);

        switch (reason)
        {
            case UnitRemovalReason.SUPPLY when !TrustsRecordedOutcome && InSupply(unitState):
                throw new GameAPI.GameAPIException(
                    $"Cannot remove {unitState.Faction} {unitState.Type} in {countryState.Label} for SUPPLY: the unit is in supply.");

            // Immunity stops eliminations and supply losses too, but those are blocked before they get
            // here (CardPlayRound.DoChangeEvent); a battle never targets an immune unit, so one is a bug.
            case UnitRemovalReason.BATTLE when ImmuneForTurn(unitState):
                throw new GameAPI.GameAPIException(
                    $"Cannot remove {unitState.Faction} {unitState.Type} in {countryState.Label} for BATTLE: the unit is immune this turn.");

            // Tag.Attackable means removingFaction has a supplied unit that can reach this target.
            case UnitRemovalReason.BATTLE when !TrustsRecordedOutcome && !Of(unitState).Tags.Has(Tag.Attackable, removingFaction):
                throw new GameAPI.GameAPIException(
                    $"Cannot remove {unitState.Faction} {unitState.Type} in {countryState.Label} for BATTLE: {removingFaction} has no supplied unit able to attack it.");
        }

        Of(unitState).CountryId = -1;
        // An Air Force was never in the country's ground slot: removing it by faction would take the
        // Army or Navy it stood with off the board instead.
        if (!unitState.IsAirForce) UnitsIn(countryState).Remove(unitState.Faction);
    }

    /// <summary>
    /// Put one of the faction's Air Forces into a country, with its own supplied Army or Navy, and return
    /// its id. Like DeployUnit, the first undeployed one in creation order, so peers agree without the id.
    /// </summary>
    public int DeployAirForce(Faction faction, int countryId)
    {
        CountryState countryState = CountryState.ForId(countryId);
        if (!TrustsRecordedOutcome && !CanDeployAirForce(faction, countryState))
            throw new GameAPI.GameAPIException(
                $"Cannot deploy an Air Force for {faction} to {countryState.StaticCountryData.Label}: it needs {faction}'s supplied Army or Navy there, and no {faction} Air Force.");

        // Throws GameRuleException on an empty pool, also before any write.
        int unitId = UnitPool.GetAvailableUnitForFaction(faction, UnitType.AIR_FORCE, this);
        ForUnit(unitId).CountryId = countryId;
        return unitId;
    }

    /// <summary>
    /// Move an Air Force to another country, keeping the same piece: a marshal or a reposition. The
    /// destination must hold its faction's Army or Navy and none of its other Air Forces; whether that
    /// unit must also be supplied, and how far away it may be, is the caller's rule.
    /// </summary>
    public void MoveAirForce(int unitId, int toCountryId)
    {
        UnitState unitState = UnitState.ForId(unitId);
        CountryState destination = CountryState.ForId(toCountryId);

        if (!unitState.IsAirForce || !IsDeployed(unitState))
            throw new GameAPI.GameAPIException($"Cannot move unit {unitId}: only an Air Force on the board moves.");

        int alreadyThere = AirForceIn(unitState.Faction, destination);
        if (!TrustsRecordedOutcome && (!HasUnit(unitState.Faction, destination) || (alreadyThere >= 0 && alreadyThere != unitId)))
            throw new GameAPI.GameAPIException(
                $"Cannot move {unitState.Faction}'s Air Force to {destination.StaticCountryData.Label}: it needs {unitState.Faction}'s Army or Navy there, and no other {unitState.Faction} Air Force.");

        Of(unitState).CountryId = toCountryId;
    }

    public void AddScore(Faction faction, int points) => ForFaction(faction).Score += points;

    // ── Flow ────────────────────────────────────────────────────────────────

    /// <summary>Count one spent play for the faction this turn step.</summary>
    public void CountPlay(Faction faction)
    {
        Dictionary<Faction, int> played = CardsPlayedThisTurnStep;
        if (!played.ContainsKey(faction)) played[faction] = 1;
        else played[faction] += 1;
    }

    // ── Card piles ──────────────────────────────────────────────────────────
    // A card id must sit in exactly one of a faction's five piles; every move takes it out first.

    public int DrawTopCard(Faction faction)
    {
        FactionRecord piles = ForFaction(faction);
        if (piles.Deck.Count == 0)
        {
            if (IsLive) DebugUtilities.PrintPeerError($"Deck is empty for: {faction.Label()}");
            return -1;
        }

        int topCardId = piles.Deck[0];
        piles.Deck.RemoveAt(0);
        AddToHand(piles, topCardId);
        return topCardId;
    }

    /// <summary>Into the hand, stamped with the turn so the hand display can mark it as recently drawn.</summary>
    public void AddToHand(FactionRecord piles, int cardId)
    {
        piles.Hand.Add(cardId);
        ForCard(cardId).EnteredHandInTurn = GameTurn;
    }

    public List<int> DrawCards(Faction faction, int number)
    {
        var drawn = new List<int>();
        for (int i = 0; i < number; i++)
        {
            int cardId = DrawTopCard(faction);
            if (cardId > 0)
                drawn.Add(cardId);
        }
        return drawn;
    }

    /// <summary>The top cards of the deck to the discard pile; fewer when the deck runs short.</summary>
    public List<int> DiscardTopCards(Faction faction, int number)
    {
        FactionRecord piles = ForFaction(faction);
        int overdraw = Math.Max(number - piles.Deck.Count, 0);
        if (overdraw > 0 && IsLive)
            DebugUtilities.PrintPeerError($"Deck has only {piles.Deck.Count} of {number} cards to discard for: {faction.Label()}");

        List<int> discarded = new List<int>();
        for (int i = 0; i < number - overdraw; i++)
        {
            discarded.Add(piles.Deck[0]);
            piles.Deck.RemoveAt(0);
        }
        piles.Discarded.AddRange(discarded);
        return discarded;
    }

    /// <summary>
    /// A named card from the draw deck to hand, wherever it sits. Searched over the deck's ids, in
    /// deck order: CardState.ForIds would answer in id order, and the deck is shuffled.
    /// </summary>
    public int DrawCardByName(Faction faction, string cardName)
    {
        FactionRecord piles = ForFaction(faction);
        int index = piles.Deck.FindIndex(id => CardState.ForId(id)?.CardData.UniqueName == cardName);
        if (index == -1)
            return -1;

        int cardId = piles.Deck[index];
        piles.Deck.RemoveAt(index);
        AddToHand(piles, cardId);
        return cardId;
    }

    /// <summary>
    /// A copy of the named card the faction could still discard — any pile but the discard pile, so a
    /// repeated name finds the NEXT copy — or -1. Scoped to one faction: generic cards appear in
    /// several decks, and CardState.ForName answers with whichever copy it happens to hold.
    /// </summary>
    public int FindDiscardableCardByName(Faction faction, string cardName)
    {
        FactionRecord piles = ForFaction(faction);
        List<int> searchable = piles.Deck.Concat(piles.Hand).Concat(piles.Response).Concat(piles.Status).ToList();
        int index = searchable.FindIndex(id => CardState.ForId(id)?.CardData.UniqueName == cardName);
        return index == -1 ? -1 : searchable[index];
    }

    public int DiscardCardByName(Faction faction, string cardName)
    {
        int cardId = FindDiscardableCardByName(faction, cardName);
        if (cardId == -1)
            return -1;

        DiscardCard(faction, cardId);
        return cardId;
    }

    public void DiscardHandCards(Faction faction, List<int> cardIds)
    {
        foreach (int cardId in cardIds)
            DiscardCard(faction, cardId);
    }

    /// <summary>
    /// A card from hand or deck onto the table: a Status card registers its modifier on this board, a
    /// Response card goes face down, anything else is spent to the discard pile.
    /// </summary>
    public void PlayCard(Faction faction, int cardId)
    {
        FactionRecord piles = ForFaction(faction);
        if (!piles.Hand.Contains(cardId) && !piles.Deck.Contains(cardId))
        {
            if (IsLive) DebugUtilities.PrintPeerError($"Cannot play card that is not in hand or deck: {cardId}");
            return;
        }
        piles.Hand.Remove(cardId);
        piles.Deck.Remove(cardId);

        CardState cardState = CardState.ForId(cardId);
        if (cardState.CardData.CardType == CardType.STATUS)
        {
            piles.Status.Add(cardId);
            if (cardState.CardLogic is IModifier modifier)
                RegisterModifier(modifier);
        }
        else if (cardState.CardData.CardType == CardType.RESPONSE)
        {
            Of(cardState).IsRevealed = false;
            piles.Response.Add(cardId);
        }
        else
            DiscardCard(faction, cardId);
    }

    public void DiscardCard(Faction faction, int cardId)
    {
        RemoveCardFromAnyPile(faction, cardId);
        ForFaction(faction).Discarded.Add(cardId);
    }

    /// <summary>
    /// Take a card out of every pile it could be in, and say whether any held it. A Status card
    /// leaving the table takes its modifier with it, unless the modifier is meant to outlive it.
    /// </summary>
    public bool RemoveCardFromAnyPile(Faction faction, int cardId)
    {
        FactionRecord piles = ForFaction(faction);
        // Non-short-circuiting `|`: every pile gets cleared, not just the first one that matches.
        bool removed = piles.Hand.Remove(cardId)
                     | piles.Deck.Remove(cardId)
                     | piles.Discarded.Remove(cardId)
                     | piles.Response.Remove(cardId);

        if (piles.Status.Remove(cardId))
        {
            removed = true;
            if (CardState.ForId(cardId).CardLogic is IModifier modifier and not IPersistentModifier)
                UnregisterModifier(modifier);
        }
        return removed;
    }

    /// <summary>
    /// Shuffle the draw deck and return the order. With <paramref name="order"/> the deck takes that
    /// order verbatim — the host's shuffle on a client, or a recorded one on replay. A fork never
    /// draws from the game's RNG: without an order it keeps the deck as it is.
    /// </summary>
    public List<int> ShuffleDeck(Faction faction, List<int> order = null)
    {
        List<int> deck = ForFaction(faction).Deck;
        if (order != null)
        {
            // Mutated in place, never reassigned: pile lists are live objects other code holds.
            deck.Clear();
            deck.AddRange(order);
        }
        else if (IsLive)
        {
            GameRandom.Shuffle(deck);
        }
        return new List<int>(deck);
    }
}
