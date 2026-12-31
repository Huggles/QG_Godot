using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Manages a single card-play session (one faction's play step or start-turn step).
/// Instantiated fresh each time a faction enters a play step; tracks the active card pool,
/// change-event history, and reaction-chain orchestration for that session.
/// </summary>
public partial class CardPlayRound : GodotObject
{
    // ── Static accessor ────────────────────────────────────────────────────────
    public static CardPlayRound Current { get; private set; }

    /// <summary>Create a fresh CardPlayRound, register it as Current, and return it.</summary>
    public static CardPlayRound StartNew()
    {
        Current = new CardPlayRound();
        return Current;
    }

    // ── Instance state ─────────────────────────────────────────────────────────
    public List<CardState> CardPool { get; private set; } = new();
    public List<ChangeEvent> ChangeEventsPool { get; private set; } = new();
    public ChangeEvent LastChangeEvent { get; set; }
    public int ReactionDepth { get; private set; } = 0;
    private HashSet<Faction> _afterReactionPassedFactions = new();

    /// <summary>
    /// True once the faction's own play prompt has come back from the player rather than from the host.
    /// The gate on <see cref="ApplyPassedOnPlayPenalty"/>, because a -1 out of <see cref="RequestPlay"/>
    /// is not always a pass:
    ///
    ///   - No PlayerScene controls the faction, so the prompt was never raised. A misconfiguration,
    ///     not a decision — charging a card for it would be wrong and hard to trace.
    ///   - The host RELEASED the prompt: input timeout answered with Skip, the answering peer
    ///     disconnected, or the recovery sweep cancelled it. NetworkApi returns WasSkipped with an
    ///     empty response on all three, which is indistinguishable from a pass at the card id alone.
    ///
    /// Round-scoped, like the round itself: a re-run of the step builds a fresh CardPlayRound and so
    /// re-earns the penalty from scratch.
    /// </summary>
    private bool ownPlayPromptAnswered;

    /// <summary>
    /// Game-loop epoch this round belongs to, captured at construction. Error recovery bumps the
    /// epoch, so a continuation that resumes from an await after a recovery can compare against this
    /// and unwind instead of mutating state alongside the resumed loop.
    /// </summary>
    private readonly int epoch = ErrorReporter.GameLoopEpoch;

    /// <summary>Throws <see cref="AbortedEpochException"/> if this round has been superseded by a recovery.</summary>
    private void ThrowIfAborted() => ErrorReporter.ThrowIfStaleEpoch(epoch);

    /// <summary>
    /// The change event that opened the currently-active reaction window.
    /// Set before each <see cref="RequestAfterReactions"/> call and restored afterwards,
    /// so card step logic can determine which specific event they are reacting to.
    /// </summary>
    public ChangeEvent CurrentReactionTrigger { get; private set; }

    /// <summary>
    /// The change event currently being evaluated for blocking.
    /// Set for the duration of <see cref="RequestBlockReactions"/> so the UI can
    /// show the faction what they are being asked to block.
    /// </summary>
    public ChangeEvent CurrentBlockTrigger { get; private set; }

    // ── Computed properties ────────────────────────────────────────────────────
    public Dictionary<int, CardState> CardPoolMap =>
        CardPool.ToDictionary(c => c.Id, c => c);

    public Dictionary<int, ChangeEvent> ChangeEventsPoolMap =>
        ChangeEventsPool.ToDictionary(c => c.Id, c => c);

    public ChangeEvent LastNoneNewCardChangeEvent => ChangeEventsPool.LastOrDefault(c => c is not PlayCardChangeEvent && c is not ActivateReactionChangeEvent);

    // A flat six-faction RequestOrder used to live here, derived from LastChangeEvent. It is gone:
    // the rules define no order between the factions of a team, only an order between the two TEAMS,
    // and deriving that from LastChangeEvent read a live pool value that every nested reaction moved.
    // Each reaction window now owns its own turn pointer — see RequestAfterReactions.

    // ── Entry point ────────────────────────────────────────────────────────────

    /// <summary>
    /// Start this round for the given faction. Assigns itself as Current, requests the faction's card
    /// play, and finishes when the play is spent or the faction passes.
    /// Returns the last step ID that was played, or -1 if the faction passed immediately.
    /// </summary>
    /// <remarks>
    /// The Play step is the only caller. TurnStep.START used to run a round of its own, looping so a
    /// faction could take several start-step activations; it no longer raises a prompt at all — see
    /// GameFlow.StartTurnStepBody.
    /// </remarks>
    public async Task<int> Start(Faction faction)
    {
        Current = this;
        int lastStepId = -1;

        while (true)
        {
            int stepId = await RequestCardPlay(faction);

            // Everything below reads GameFlow.Instance, and the await above is where a quit-to-menu
            // lands: SceneFlow.ChangeScene calls AbandonSession (which bumps the epoch) and then
            // CancelPendingAwaiters, so the request resolves into a session whose GameFlow has left
            // the tree and nulled its Instance. Unwinding here is what stops that surfacing as a
            // NullReferenceException out of HasPlayedCardThisTurnStep.
            ThrowIfAborted();

            if (stepId == -1)
            {
                break;
            }

            lastStepId = stepId;

            // Spending the play ends the round; anything else leaves the faction with an action still
            // to take and must ask again. Not every table card in the play prompt costs the play:
            // Volksturm and the other "at the beginning of your turn" cards are explicitly in ADDITION
            // to it, and ResponseTruk carries no play-step condition at all — before this, activating
            // any of them ended the step with the hand card unplayed.
            if (Condition.HasPlayedCardThisTurnStep.For(BoardState.Live, faction))
            {
                break;
            }
        }

        // The faction reached the end of its play step without spending its play: it passed the prompt
        // outright, or only took activations that are explicitly in ADDITION to the play. Either way the
        // action is still owed, and passing it costs something.
        if (!Condition.HasPlayedCardThisTurnStep.For(BoardState.Live, faction))
        {
            await ApplyPassedOnPlayPenalty(faction);
        }

        Finish();
        return lastStepId;
    }

    /// <summary>
    /// The price of ending the play step without playing a card or taking an instead-of-play action:
    /// discard one hand card, or lose 1 VP when the hand is empty and there is nothing to discard.
    ///
    /// A faction must always do one of the three, so the prompt that offers the choice now opens even
    /// with a dead hand (see <see cref="RequestPlay"/>) and this is what makes passing it mean something.
    ///
    /// Applied here rather than where RequestPlay returns -1 so that it covers every way the loop above
    /// can end — and so it cannot reach the one other place a HandCardPlayRequestHandler is raised:
    /// EventLendLease grants an ally an out-of-turn play by broadcasting that request directly, and an
    /// ally who declines a gift owes nobody a card.
    /// </summary>
    private async Task ApplyPassedOnPlayPenalty(Faction faction)
    {
        // A round the recovery has superseded penalises nobody. The throw must escape past Finish():
        // an aborted round never emitted CardPlayPoolFinished before this change either, and the
        // handler it would reach has already been detached.
        ThrowIfAborted();

        if (!ownPlayPromptAnswered)
        {
            DebugUtilities.PrintPeer($"{faction} owed a play action but was never asked (or the host released the prompt) — no penalty");
            return;
        }

        List<int> handCardIds = DeckState.ForFaction(faction).HandCardIds;

        // Belt and braces. AutoDiscardOnAbort below means a released discard prompt resolves itself
        // rather than throwing, so this catch should be unreachable — but the failure it prevents is
        // invisible: StepSkippedException escaping here would skip Finish(), so CardPlayPoolFinished
        // never fires and the turn loop stalls with no popup and no log line, because
        // ErrorReporter.IsBenign swallows it before ReportLoopStalled can report. Nothing broader is
        // caught: a real failure must still stall visibly, and AbortedEpochException must propagate.
        try
        {
            if (handCardIds.Count > 0)
            {
                await new ShowActionLabelPresentationEvent(faction,
                    $"{faction.WithPlayer()} took no play action — discard 1 card").Apply();

                ForceDiscardHandCardsChangeEvent discardEvent = new ForceDiscardHandCardsChangeEvent(faction, faction, 1);
                discardEvent.IsTrigger = false;
                discardEvent.AutoDiscardOnAbort = true;
                await discardEvent.Apply();
            }
            else
            {
                await new ShowActionLabelPresentationEvent(faction,
                    $"{faction.WithPlayer()} took no play action and holds no cards — loses 1 VP").Apply();

                ScorePointsChangeEvent penaltyEvent = new ScorePointsChangeEvent(
                    new VPEntry(-1, "took no play action with no cards in hand"), faction);
                penaltyEvent.IsTrigger = false;
                await penaltyEvent.Apply();
            }
        }
        catch (StepSkippedException)
        {
            DebugUtilities.PrintPeer($"Play-action penalty for {faction} was released before it resolved");
        }
    }

    // ── Core pipeline ──────────────────────────────────────────────────────────

    /// <summary>
    /// Execute a card by card ID.
    /// Resolves the card's next executable step internally, handles the introduction event
    /// (PlayCard / ActivateReaction), and processes the resulting change event.
    /// </summary>
    /// <param name="activationTrigger">
    /// The event this activation is reacting to — the event being offered for block, or the event
    /// that opened the after-reaction window. Bound onto the CardLogic for the duration of the
    /// activation so step logic has a stable handle on it (see CardLogic.ActivationTrigger).
    /// Passed explicitly rather than inferred from CurrentBlockTrigger/CurrentReactionTrigger:
    /// inside an after-reaction window nested in a block window both are set, and neither
    /// precedence rule is reliably correct. Null for a card played from hand outside a reaction.
    /// </param>
    public async Task DoCard(int cardId, ChangeEvent activationTrigger = null)
    {
        // If the loop was recovered while this call was queued behind an await, this continuation
        // belongs to an aborted pipeline. Unwind rather than run alongside the resumed loop.
        ThrowIfAborted();

        CardState cardState = CardState.ForId(cardId);
        if (cardState == null)
        {
            DebugUtilities.PrintPeerError($"DoCard: CardState {cardId} not found");
            return;
        }

        CardLogic cardLogic = cardState.CardLogic;

        ReactionDepth++;
        bool isInitialPlay = ReactionDepth == 1;

        // Captured BEFORE the introduction event: PlayCardChangeEvent -> DeckState.PlayCard moves
        // the card into the Status/Response pile, which flips IsPlayed.
        // Playing a Status/Response card onto the table IS the play — it has no immediate effect.
        // Its CardSteps are the activation effect and must wait for the card's trigger to fire.
        bool isTableCardPlay = cardLogic.IsTableCardInHand;

        // Bind the trigger BEFORE the introduction event: that event opens its own block and
        // after-reaction windows, and anything played in them registers change events onto the pool.
        // Skipped for a table-card play — putting a Status/Response card down is not an activation;
        // its steps run later, when its trigger actually fires, and must bind then.
        // Saved/restored rather than assigned so a nested activation of the same CardLogic instance
        // cannot clobber an outer binding.
        ChangeEvent previousActivationTrigger = cardLogic.ActivationTrigger;
        if (activationTrigger != null && !isTableCardPlay)
            cardLogic.ActivationTrigger = activationTrigger;

        try
        {
            // Step 1: Introduction event. A Bolster in hand is used, not played: UseBolsterChangeEvent
            // discards it and spends no play. Resumed from the discard pile, it falls to the activation branch.
            ChangeEvent introEvent = cardLogic.IsBolsterInHand
                ? new UseBolsterChangeEvent(cardState.Id)
                : !cardState.IsPlayed
                    ? new PlayCardChangeEvent(cardState.Id)
                    : new ActivateReactionChangeEvent(cardState.Faction, cardState.Id, activationTrigger);
            introEvent.IsTrigger = false;
            await introEvent.Apply();        

            // An introduction event opens NO reaction window of its own. It is not a trigger, so it
            // cannot be blocked, and it no longer opens an after-reaction window either: the
            // "activation window" that used to run here cost two GameStateCalculator.CalculateAll()
            // passes — each broadcasting a RecalculateTagsMessage to every peer — plus a blocking
            // prompt, on every single card play, to serve two cards.
            //
            // Those cards now reach the windows the card's own resolution already opens:
            //   - Reacting to the card being PLAYED (ResponseRationing, StatusWomenConscripts):
            //     Condition.FactionPlayedCard scans the round's event pool, so they are offered in the
            //     after-reaction window of any step of the played card.
            //   - Reacting to the card being ACTIVATED, before its effect lands
            //     (ResponseEnigmaCodeCracked): a real block reaction on the first blockable step, via
            //     Condition.IsBlockRequestFromCard.
            // Consequence, accepted: a play whose steps open no window at all — conditions unmet, the
            // player cancels the selection, or the step's only event is IsTrigger = false — offers no
            // reaction to it either. A card added with an IsTrigger = false first step silently takes
            // that away from these reactions.
            _afterReactionPassedFactions.Clear();

            // Step 2: Execute the card's steps, in list order, one at a time.
            //
            // Unfinished steps, not EXECUTABLE ones, so that Execute() can show the "Unable to"
            // label for a step whose conditions fail rather than passing over it silently.
            //
            // This loop is the sole owner of step advancement. CardStep.Execute used to cascade into
            // NextCardStep.Execute() from its skip branch as well, which was a second and weaker copy
            // of this: it did not consult cardLogic.IsBlocked, so a card blocked mid-resolution kept
            // running the rest of its steps.
            //
            // cardLogic.CardSteps is re-read on every iteration, and that is load-bearing rather than
            // incidental: EventBroadFront, EventTheAutobahn, EventTheaterShift and
            // EventTransSiberianRailroad all append steps to themselves from inside a running step,
            // and those appends have to be picked up here.

            // A Status/Response card just played from hand stops here: it sits on the table until
            // its trigger fires, at which point it re-enters DoCard on the activation branch.
            if (!isTableCardPlay)
            {
                while (!cardLogic.IsBlocked
                       && cardLogic.CardSteps.FirstOrDefault(s => !s.StepFinished) is { } nextStep)
                {
                    await nextStep.Execute();
                }
            }
        }
        finally
        {
            // Released only once every step is done: a card whose remaining steps are resumed later
            // by ContinueWithNextSteps must keep the event it originally reacted to.
            if (cardLogic.CardSteps.All(s => s.StepFinished))
            {
                cardLogic.ActivationTrigger = previousActivationTrigger;
                // An "every time" card is ready for its next event at once; CardLogic.HasAnswered keeps it
                // off this one, and ContinueWithNextSteps skips it while no trigger is pinned.
                if (!isTableCardPlay && cardLogic.RearmsAfterEachUse && cardLogic.ActivationTrigger == null)
                    cardLogic.RearmSteps();
            }
        }

        ReactionDepth--;
    }

    /// <summary>
    /// Process a standard (non-introduction) change event through the full pipeline:
    /// add to pool → request blocks → pay the step's price → apply if not blocked → request after reactions → continue multi-step cards.
    /// </summary>
    /// <param name="payPrice">
    /// The producing step's price (StepPrice), paid after the block window. Skipped only when that window
    /// cancelled the whole card; an ordinary block of the event still costs the price.
    /// </param>
    public async Task DoChangeEvent(ChangeEvent changeEvent, Func<Task> payPrice = null)
    {
        ThrowIfAborted();

        if (changeEvent is PlayCardChangeEvent || changeEvent is ActivateReactionChangeEvent)
        {
            throw new InvalidOperationException(
                "DoChangeEvent must not be called for introduction events. Use DoCard instead.");
        }

        // "Do not remove that Army this turn" holds against every removal, not only battles: an
        // elimination or supply loss of a protected unit is blocked here, before any window.
        if (changeEvent is RemoveUnitChangeEvent { Reason: UnitRemovalReason.BATTLE or UnitRemovalReason.ELIMINATE or UnitRemovalReason.SUPPLY } removal
            && BoardState.Live.ImmuneForTurn(removal.UnitState))
        {
            changeEvent.IsBlocked = true;
            await PayPriceUnlessCancelled(changeEvent, payPrice);
            await new ShowActionLabelPresentationEvent(removal.UnitState.Faction,
                $"{removal.UnitState.Faction.WithPlayer()}'s {removal.UnitState.Type.ToString().ToLower()} is protected this turn and is not removed").Apply();
            // The battle still took place: register it and open its after window, as a card block would.
            if (!BattleTookPlace(changeEvent)) return;
            RegisterChangeEvent(changeEvent);
            await RequestAfterReactionsToBlockedBattle(changeEvent);
            return;
        }

        RegisterChangeEvent(changeEvent);

        // Which team is offered the block is RequestBlockReactions' own business now — it is the
        // opponent team in every case, so there is nothing for the caller to decide.
        if (changeEvent.IsTrigger)
            await RequestBlockReactions(changeEvent);

        // Before air defense: an Air Force taking the hit is an ordinary block, which still costs the price.
        await PayPriceUnlessCancelled(changeEvent, payPrice);

        // After the card block window, so a card that saves the unit outright is offered first; an Air
        // Force taking the hit blocks the battle the same way. See AirForces.
        if (!changeEvent.IsBlocked)
            await AirForces.ResolveAirDefense(changeEvent);

        if (!changeEvent.IsBlocked)
        {
            // After the block window, before Apply(): a faction whose pool is empty must free a unit
            // first, but only once the deploy is actually going to happen. See UnitPoolShortfall.
            if (changeEvent is DeployUnitChangeEvent deployEvent)
                await UnitPoolShortfall.ResolveBeforeDeploy(deployEvent);
            if (changeEvent is DeployAirForceChangeEvent airDeployEvent)
                await UnitPoolShortfall.ResolveBeforeAirDeploy(airDeployEvent);

            LastChangeEvent = changeEvent;
            DebugUtilities.PrintPeer($"Applying change event {changeEvent.ScriptName} from {FactionState.ForEnum(changeEvent.TriggeringFaction).FactionLabel}");
            await changeEvent.Apply();
            DebugUtilities.PrintPeer($"Finished applying change event {changeEvent.ScriptName} from {FactionState.ForEnum(changeEvent.TriggeringFaction).FactionLabel}");
        }

        if (changeEvent.IsTrigger && !changeEvent.IsBlocked)
        {
            DebugUtilities.PrintPeer($"Requesting after-reactions for change event {changeEvent.ScriptName} from {FactionState.ForEnum(changeEvent.TriggeringFaction).FactionLabel}");
            bool anyReactionPlayed = await RequestAfterReactions(changeEvent);
            if (anyReactionPlayed)
                await ContinueWithNextSteps();
        }
        else if (BattleTookPlace(changeEvent))
        {
            await RequestAfterReactionsToBlockedBattle(changeEvent);
        }
        DebugUtilities.PrintPeer($"Finished processing change event {changeEvent.ScriptName} from {FactionState.ForEnum(changeEvent.TriggeringFaction).FactionLabel}");
    }

    /// <summary>
    /// A battle whose removal was blocked (a protecting card, an Air Force, an earlier protection) still
    /// happened, so "when you battle" cards answer it. Not when the block cancelled the battling card itself.
    /// </summary>
    private static bool BattleTookPlace(ChangeEvent changeEvent) =>
        changeEvent is BattleCountryChangeEvent { IsBattle: true, IsTrigger: true, IsBlocked: true }
        && !(changeEvent.HasSourceCard && changeEvent.IsCardBlocked);

    /// <summary>
    /// The after window of a blocked battle. Recalculates in full first: the event never reached Apply(), so
    /// its own recalculation never ran. Removal-keyed reactions read IsBlocked to stay out of it.
    /// </summary>
    private async Task RequestAfterReactionsToBlockedBattle(ChangeEvent battle)
    {
        GameStateCalculator.CalculateAll(RecalcScope.All);
        DebugUtilities.PrintPeer($"Requesting after-reactions for blocked battle {battle.ScriptName} from {FactionState.ForEnum(battle.TriggeringFaction).FactionLabel}");
        if (await RequestAfterReactions(battle))
            await ContinueWithNextSteps();
    }

    /// <summary>
    /// Pay the step's price unless the block window cancelled its whole card (Bletchley Park, Keep Calm and
    /// Carry On, ASW Tactics): that card's text is never resolved, its price included.
    /// </summary>
    private static async Task PayPriceUnlessCancelled(ChangeEvent changeEvent, Func<Task> payPrice)
    {
        if (payPrice == null || changeEvent.IsCardBlocked) return;
        await payPrice();
    }

    // ── Reaction chain helpers ─────────────────────────────────────────────────

    public void RegisterChangeEvent(ChangeEvent changeEvent)
    {
        int sourceCardId = changeEvent.SourceCardId;
        if (sourceCardId > -1 && !CardPoolMap.ContainsKey(sourceCardId))
        {
            CardPool.Add(changeEvent.SourceCardState);
        }
        ChangeEventsPool.Add(changeEvent);
        LastChangeEvent = changeEvent;
    }

    /// <summary>
    /// Take one team's turn in a reaction window: prompt everyone controlling a candidate faction at
    /// the same time and return the first card any of them chooses.
    ///
    /// A team uses only one reaction per turn (reaction-specifics), so the first card chosen ends the
    /// turn and every prompt still open is withdrawn. Which of its reactions a team uses, and in what
    /// order, is the team's own decision — the rules define no order between the factions of a team,
    /// so racing them IS the choice rather than an approximation of one. The flat six-faction
    /// RequestOrder this replaced invented one (UK always before Soviet before US).
    ///
    /// Grouped by <see cref="InputServices.PromptGroupKey"/> — the controlling seat by default — and
    /// each group is asked ONCE, with every reaction all of its factions can make. A player holding
    /// Germany, Japan and Italy used to answer three prompts in a row for one trigger, two of them
    /// usually empty always-ask windows; they now answer one. Groups still run concurrently, because
    /// they are different people.
    /// </summary>
    /// <param name="ask">
    /// Raises one group's prompt and returns the faction and card it chose, or <c>(NONE, -1)</c> for a
    /// pass. Given the turn's token so the prompt can be withdrawn. The card's faction is resolved by
    /// the ask itself, from the offers it built the prompt from — never from the answer.
    /// </param>
    /// <param name="passed">
    /// Factions that declined are added here — on a merged prompt, every faction the pass answered for.
    /// A group whose prompt was withdrawn, or one that chose a card, is deliberately NOT added: the
    /// factions that did not get to play made no decision, and must still be offered when this team's
    /// turn comes round again.
    ///
    /// That last part is a small, deliberate change in the BLOCK window, which is the one window that
    /// does not clear this set on a play: a faction that would have been asked first and passed, before
    /// a teammate on the same seat played, is no longer recorded as having passed. It gets one more
    /// offer than it did. Harmless and arguably more correct — today's outcome depends only on the
    /// arbitrary order the seat's factions happened to be asked in, and per reaction-specifics a team
    /// may use its reactions in whatever order it likes as long as the other side reacts in between.
    /// </param>
    /// <returns>The winning faction and card id, or <c>(Faction.NONE, -1)</c> if the whole team declined.</returns>
    private static async Task<(Faction faction, int cardId)> TakeTeamTurn(
        List<Faction> candidates,
        Func<List<Faction>, CancellationToken, Task<(Faction faction, int cardId)>> ask,
        HashSet<Faction> passed)
    {
        if (candidates.Count == 0) return (Faction.NONE, -1);

        using CancellationTokenSource turnDecided = new();
        object winnerLock = new();
        Faction winningFaction = Faction.NONE;
        int winningCardId = -1;

        IEnumerable<Task> groups = candidates
            .GroupBy(InputServices.PromptGroupKey)
            .Select(group => group.ToList())
            // A group cannot be empty coming out of GroupBy, but an empty one would send a prompt with
            // TargetFaction NONE — and GetPeerIdForFaction answers that with an error log and the host's
            // own peer id, so it would be routed at the host rather than refused.
            .Where(group => group.Count > 0)
            .Select(async group =>
            {
                try
                {
                    // Checked before the prompt is raised, not only inside the wait: once the turn is
                    // decided, a group that has not been reached must not reach the screen at all.
                    if (turnDecided.IsCancellationRequested) return;

                    (Faction faction, int cardId) = await ask(group, turnDecided.Token);

                    // Withdrawn rather than answered — no decision to record either way. Merged, this
                    // discards the player's whole team decision and not just one faction's, which is the
                    // cost of a race two players entered at the same time.
                    if (turnDecided.IsCancellationRequested)
                    {
                        if (cardId != -1)
                            DebugUtilities.PrintPeer(
                                $"{faction} chose card {cardId} just as the team turn was decided elsewhere — " +
                                "discarded; it is offered again on this team's next turn");
                        return;
                    }

                    if (cardId == -1)
                    {
                        lock (winnerLock)
                            foreach (Faction passer in group) passed.Add(passer);
                        return;
                    }

                    lock (winnerLock)
                    {
                        if (winningCardId != -1) return;
                        winningFaction = faction;
                        winningCardId = cardId;
                    }
                    turnDecided.Cancel();
                }
                catch
                {
                    // Withdraw the other groups before unwinding. Task.WhenAll below surfaces the first
                    // exception and abandons the rest, so without this a prompt raised on another peer
                    // would sit on NetworkApi's fifteen-minute backstop with nothing left to answer it.
                    turnDecided.Cancel();
                    throw;
                }
            });

        // Every prompt in this turn must be closed before the caller resolves the winning card.
        // Resolving while another peer is still deciding would let DoCard mutate state alongside a
        // live prompt, and the peers' GameMessage ids and state hashes would stop agreeing — the same
        // hazard OpeningDiscard gathers in parallel but applies serially to avoid.
        //
        // On a hot seat one device answers for everyone, so its factions are asked one after another: the sequence is lazy,
        // and a group is only asked once the loop reaches it.
        if (HotSeat.IsOn)
            foreach (Task group in groups) await group;
        else
            await Task.WhenAll(groups.ToList());

        return (winningFaction, winningCardId);
    }

    /// <summary>
    /// The team that reacts first to <paramref name="triggerEvent"/>: the one that did not cause it.
    ///
    /// A trigger with no faction behind it is a game mechanic rather than a country's action. Per
    /// reaction-specifics the team of the faction taking its turn goes SECOND there, so the causing
    /// team is read from GameFlow instead of from the event.
    /// </summary>
    internal static FactionTeam FirstTeamToReactTo(ChangeEvent triggerEvent)
    {
        FactionTeam causedBy = StaticGameData.FactionTeamForFaction(triggerEvent.TriggeringFaction);
        if (causedBy == FactionTeam.NONE)
            causedBy = StaticGameData.FactionTeamForFaction(GameFlow.Instance.CurrentFaction);
        return StaticGameData.OpponentTeam(causedBy);
    }

    private async Task RequestBlockReactions(ChangeEvent changeEvent)
    {
        // Saved and restored rather than nulled, mirroring CurrentReactionTrigger. A block card
        // played below opens a nested window via its own introduction event; when that returns,
        // this window's remaining factions must get their trigger identity back — block trigger
        // conditions, the self-block guard and the prompt's trigger label all read it.
        ChangeEvent previousBlockTrigger = CurrentBlockTrigger;
        CurrentBlockTrigger = changeEvent;
        try
        {
            // Only the team that did not cause the event is offered a block. Every block card in the
            // game reacts to an opponent's unit removal or forced discard, so a turn for the acting
            // team would be an empty window in every case that actually exists. A supply loss has no
            // cause: the unit's own team is asked, its owner included (Leningrad saves a Soviet Army).
            bool supplyLoss = IsSupplyLoss(changeEvent);
            FactionTeam team = supplyLoss
                ? ((RemoveUnitChangeEvent)changeEvent).UnitState.FactionTeam
                : StaticGameData.OpponentFactionTeamForFaction(changeEvent.TriggeringFaction);
            HashSet<Faction> passed = new();

            while (!changeEvent.IsBlocked)
            {
                // Once per turn rather than once per faction — a turn raises all of its prompts from
                // one tag snapshot, so the tagsDirty bookkeeping this replaced is no longer needed and
                // this is strictly fewer CalculateAll calls. Inside the loop, not before it: block
                // trigger conditions read CurrentBlockTrigger (set above), and a block card resolved
                // below runs nested windows that recalculate under a different trigger.
                // Flow only: what changed is CurrentBlockTrigger, not the board or the piles. Anything a
                // resolved block card goes on to move arrives as its own ChangeEvent with its own scope.
                GameStateCalculator.CalculateAll(RecalcScope.Flow);

                // Options computed once per faction and carried into the prompt, rather than re-derived
                // inside RequestBlock: a merged prompt's offer is the union over its group, so the
                // caller has to hold the per-faction sets anyway to know which faction a chosen card
                // belongs to. The self-block guard lives here too, for the same reason — a faction it
                // rejects must be absent from the group rather than merged in and then refused.
                List<Faction> candidates = new();
                Dictionary<Faction, List<int>> offers = new();
                foreach (Faction faction in StaticGameData.FactionsForTeam(team))
                {
                    if (!supplyLoss && faction == changeEvent.TriggeringFaction) continue;   // nobody blocks their own action
                    if (passed.Contains(faction)) continue;

                    List<int> options = GetBlockReactionOptions(faction);
                    if (!ShouldOpenReactionWindow(faction, options, coverHidden: !supplyLoss))
                    {
                        DebugUtilities.PrintPeer(
                            $"{faction} is not offered a block window (no block reactions, and nothing hidden to cover for)");
                        // Kept from where this check used to live, inside RequestBlock: a replay that
                        // fast-forwards through a window nobody is asked about still needs the beat.
                        await ReplayContext.Pace(10);
                        continue;
                    }

                    candidates.Add(faction);
                    offers[faction] = options;
                }

                (Faction blocker, int cardId) = await TakeTeamTurn(
                    candidates,
                    (group, ct) => RequestBlock(group, offers, ct),
                    passed);
                if (cardId == -1)
                    break; // The whole team declined — nothing further will block this event

                DebugUtilities.PrintPeer($"BLOCK REACTION from {FactionState.ForEnum(blocker).FactionLabel}");
                await DoCard(cardId, changeEvent);
            }
        }
        finally
        {
            CurrentBlockTrigger = previousBlockTrigger;
        }
    }

    /// <summary>
    /// The window at the start of <paramref name="faction"/>'s Air, Victory or Draw step, for "use at the beginning
    /// of your X step" cards (Condition.AtStepStart). Opened only when one of its cards can be used right now: the
    /// hand and table are scanned first, so a game without such cards pays no recalculation and sees no event.
    /// </summary>
    public async Task OpenStepStartWindow(TurnStep step, Faction faction)
    {
        BoardState board = BoardState.Live;
        FactionRecord piles = board.ForFaction(faction);
        if (!piles.Hand.Concat(piles.Status).Concat(piles.Response)
                .Any(cardId => CardState.ForId(cardId)?.CardLogic?.ListensForStepStart(board, step) == true))
            return;

        // A reaction window, so depth 1 as inside a card play: at 0, CanBeActivated would offer every Status
        // with only state triggers (the Victory-step VP cards), which have no steps to run.
        ReactionDepth++;
        try
        {
            // Usable, not just held: its cost may be unmet. Checked with the trigger in place, then the tags restored.
            StepStartChangeEvent start = new(step, faction);
            ChangeEvent previousTrigger = CurrentReactionTrigger;
            CurrentReactionTrigger = start;
            GameStateCalculator.CalculateAll(RecalcScope.Flow);
            bool usable = GetAfterReactionOptions(faction).Count > 0;
            CurrentReactionTrigger = previousTrigger;
            if (!usable)
            {
                GameStateCalculator.CalculateAll(RecalcScope.Flow);
                return;
            }

            await start.Apply();
            if (await RequestAfterReactions(start))
                await ContinueWithNextSteps();
        }
        finally
        {
            ReactionDepth--;
        }
    }

    private async Task<bool> RequestAfterReactions(ChangeEvent triggerEvent)
    {
        DebugUtilities.PrintPeer("RequestAfterReactions");
        var previousTrigger = CurrentReactionTrigger;
        CurrentReactionTrigger = triggerEvent;
        // Scope the pass-tracking set to this reaction window, mirroring CurrentReactionTrigger.
        // Each nested window gets its own set so a faction that passes on an inner trigger (e.g.
        // skipping Synthetic Fuel on a deploy) is not wrongly treated as having passed on the
        // outer trigger (e.g. still being owed a Dive Bombers offer on the original battle).
        var previousPassed = _afterReactionPassedFactions;
        _afterReactionPassedFactions = new HashSet<Faction>();
        bool anyEverPlayed = false;

        // Whose turn it is. Fixed once, from the event that opened THIS window, and then tracked here
        // rather than re-derived: the flat RequestOrder this replaced read LastChangeEvent, which every
        // nested reaction and every prerequisite Apply() moves out from under it.
        //
        // A LOCAL, deliberately, not a field. A reaction played below recurses into DoCard, which opens
        // its own windows with their own pointers; when that unwinds, this frame resumes on the team
        // whose turn it actually was. A field would be clobbered by the nested window.
        FactionTeam teamToAct = FirstTeamToReactTo(triggerEvent);

        try
        {
            // Two team turns in a row with nothing played closes the window.
            int consecutiveTeamPasses = 0;
            while (consecutiveTeamPasses < 2)
            {
                // Recalculate tags at the start of every turn so Immediate-scope
                // EventConditions always evaluate against the current (possibly restored)
                // CurrentReactionTrigger — including after a nested reaction card resolves
                // and the trigger is restored from the finally block.
                // Flow only: the reaction trigger moved, nothing else. See the block-window loop above.
                GameStateCalculator.CalculateAll(RecalcScope.Flow);

                List<Faction> candidates = new();
                Dictionary<Faction, List<int>> offers = new();
                foreach (Faction faction in StaticGameData.FactionsForTeam(teamToAct))
                {
                    if (_afterReactionPassedFactions.Contains(faction)) continue;

                    List<int> options = GetAfterReactionOptions(faction);
                    // A faction the gate declines is re-evaluated on this team's next turn rather than
                    // recorded as having passed, exactly as a faction with no options always has been —
                    // the gate is a local state read, so there is no round-trip to save by caching it.
                    if (!ShouldOpenReactionWindow(faction, options, coverHidden: !IsSupplyLoss(triggerEvent))) continue;

                    candidates.Add(faction);
                    offers[faction] = options;
                }

                (Faction winner, int cardId) = await TakeTeamTurn(
                    candidates,
                    (group, ct) => RequestPlay(group, offers, ct),
                    _afterReactionPassedFactions);

                if (cardId != -1)
                {
                    DebugUtilities.PrintPeer($"AFTER REACTION from {FactionState.ForEnum(winner).FactionLabel}");
                    _afterReactionPassedFactions.Clear(); // A reaction is about to happen — give everyone a fresh chance
                    await DoCard(cardId, triggerEvent);
                    anyEverPlayed = true;
                    consecutiveTeamPasses = 0;
                }
                else
                {
                    consecutiveTeamPasses++;
                }

                // Unconditionally, played or passed. This is the other half of the rule: a team that
                // has just used a reaction does not get to use a second one until the other side has
                // had a chance to react in between.
                teamToAct = StaticGameData.OpponentTeam(teamToAct);
            }
            DebugUtilities.PrintPeer("Both teams passed — no more after-reactions to this trigger");
        }
        finally
        {
            CurrentReactionTrigger = previousTrigger;
            _afterReactionPassedFactions = previousPassed;
        }
        return anyEverPlayed;
    }

    private async Task ContinueWithNextSteps()
    {
        DebugUtilities.PrintPeer("ContinueWithNextSteps");
        bool hasMoreSteps = true;
        while (hasMoreSteps)
        {
            hasMoreSteps = false;
            foreach (CardState cardState in CardPool.AsEnumerable().Reverse())
            {
                if (cardState.CardLogic == null) continue;
                // A re-armed "every time" card with no trigger pinned has finished, not paused: only a new event may run it.
                if (cardState.CardLogic.RearmsAfterEachUse && cardState.CardLogic.ActivationTrigger == null) continue;
                if (cardState.CardLogic.ExecutableCardSteps.Count > 0 && cardState.IsBlocked == false)
                {
                    DebugUtilities.PrintPeer($"Continuing with next step for {cardState.CardName}");
                    _afterReactionPassedFactions.Clear(); // New step = fresh reaction window for all factions
                    await DoCard(cardState.Id);
                    hasMoreSteps = true;
                    break; // Restart after processing one step
                }
            }
        }
        DebugUtilities.PrintPeer("No more executable steps available for any card in the pool");
    }

    // ── Player input requests ──────────────────────────────────────────────────

    /// <summary>Request the faction's initial card play, then execute the chosen card.</summary>
    public async Task<int> RequestCardPlay(Faction faction)
    {        
        // Recalculate at depth 0 so purely state-based cards (e.g. the "beginning of your turn"
        // status cards) are correctly reflected in ActivatableCardIds on every iteration of the
        // play-step loop — a free activation changes what is still available.
        // Flow only: a free activation changes activation counts and step state, not the board.
        GameStateCalculator.CalculateAll(RecalcScope.Flow);
        int cardId = await RequestPlay(faction);
        if (cardId > -1)
        {
            DebugUtilities.PrintPeer($"{FactionState.ForEnum(faction).FactionLabel} is playing a card");
            await DoCard(cardId);
            return cardId;
        }
        return -1;
    }

    /// <summary>
    /// Ask the faction to choose a card to play or activate on its own turn — reaction depth 0, its one
    /// play for the step. The reaction windows go through <see cref="RequestPlay(List{Faction},
    /// Dictionary{Faction, List{int}}, CancellationToken)"/> instead.
    /// </summary>
    public async Task<int> RequestPlay(Faction faction)
    {
        PlayerScene controllingPlayer = PlayerFactionRegistry.GetPlayerSceneForFaction(faction);
        if (controllingPlayer == null)
        {
            DebugUtilities.PrintPeerError($"RequestPlay: No player found controlling {faction}");
            return -1;
        }

        bool hasSpentPlay =
            GameFlow.Instance.CardsPlayedThisTurnStep.TryGetValue(faction, out int cardsPlayedByFaction)
            && cardsPlayedByFaction > 0;

        // Before the play is spent this prompt always opens, even with nothing on offer. A faction must
        // always play a card, take an instead-of-play action, or discard, so passing now costs something
        // (see ApplyPassedOnPlayPenalty) — the player has to be given the choice and told the price, and
        // the ABSENCE of the prompt must not prove the hand is dead. Once the play is spent, passing is
        // free again, so an empty prompt there is just a click with nothing behind it.
        bool hasOptions = !hasSpentPlay || DeckState.ForFaction(faction).ActivatableCardIds.Count > 0;
        if (!hasOptions) return -1;

        InputRequest request = hasSpentPlay
            ? new InputRequest.ActivateCardRequestHandler(faction)
            : new InputRequest.HandCardPlayRequestHandler(faction);

        // What passing this prompt will cost, so the Skip button can say so. Stamped host-side
        // from the authoritative hand rather than re-derived by the client, so a future modifier
        // on the cost stays knowable by the only peer that can know it.
        if (!hasSpentPlay)
        {
            request.PassCostText = DeckState.ForFaction(faction).HandCardIds.Count > 0
                ? "discard 1 card"
                : "lose 1 VP";
        }

        // An own play can carry a trigger too — it is not a reaction window, which is why it is never
        // labelled one, but the event that led here is still worth showing.
        StampTrigger(request, CurrentReactionTrigger);

        InputRequest responseDto = await NetworkApi.Instance.SendInputRequest(request);
        // A pass is only the player's own if they were the one who answered. WasSkipped here means
        // the HOST released the prompt — see the field's own note.
        if (!responseDto.WasSkipped)
            ownPlayPromptAnswered = true;
        return responseDto.ResponseCardIds.Count > 0 ? responseDto.ResponseCardIds[0] : -1;
    }

    /// <summary>
    /// Ask one seat for an after-reaction, in a single prompt covering every faction of its that this
    /// window is offering one to, and return the faction and card it chose.
    /// </summary>
    /// <param name="group">
    /// The factions to ask, in team order — one seat's share of the team taking its turn. The first is
    /// the request's representative <c>TargetFaction</c>; see <see cref="InputRequest.AnsweringFactions"/>.
    /// </param>
    /// <param name="offers">
    /// Each faction's own reaction options, as the caller computed them. Carried rather than re-derived
    /// because the prompt offers the union and the answer is a bare card id: this map is what says which
    /// faction a chosen card belongs to.
    /// </param>
    /// <param name="withdrawToken">
    /// Cancelled by <see cref="TakeTeamTurn"/> when another seat on this team has already used the
    /// team's one reaction for this turn. The prompt closes and this returns a pass — the caller
    /// distinguishes the two by the token, not by the return value.
    /// </param>
    private async Task<(Faction faction, int cardId)> RequestPlay(
        List<Faction> group, Dictionary<Faction, List<int>> offers, CancellationToken withdrawToken)
    {
        if (!TryResolveSeat(group, "RequestPlay", out Faction representative))
            return (Faction.NONE, -1);

        // Carried explicitly rather than re-derived on the client. The client never runs
        // GameStateCalculator (tags arrive over the wire) and has no CardPlayRound, so it
        // cannot reproduce the host's reaction-depth-aware filtering on its own.
        InputRequest request = new InputRequest.ActivateCardRequestHandler(representative)
        {
            AnsweringFactions = new List<Faction>(group),
            TargetCardIds = UnionOfOffers(group, offers),
            DisplayCardIds = MergedDisplayCardIds(group, offers),
            IsReactionWindow = true,
            TriggerReactionKind = TriggerKind.AFTER,
        };
        StampTrigger(request, CurrentReactionTrigger);

        return await AwaitReaction(request, group, offers, withdrawToken);
    }

    /// <summary>
    /// Ask one seat for a block reaction, in a single prompt covering every faction of its being
    /// offered one. The block counterpart of
    /// <see cref="RequestPlay(List{Faction}, Dictionary{Faction, List{int}}, CancellationToken)"/> —
    /// see there for the parameters.
    /// </summary>
    private async Task<(Faction faction, int cardId)> RequestBlock(
        List<Faction> group, Dictionary<Faction, List<int>> offers, CancellationToken withdrawToken)
    {
        if (!TryResolveSeat(group, "RequestBlock", out Faction representative))
            return (Faction.NONE, -1);

        DebugUtilities.PrintPeer(
            $"{string.Join(", ", group)} has block reaction options: {string.Join(",", UnionOfOffers(group, offers))}");

        // Route through the network seam (like RequestPlay) so the authoritative host — which may
        // be a faction-less headless server — awaits the controlling peer's response instead of a
        // local UI click. The client's Handle() runs the actual card-selection UI.
        InputRequest request = new InputRequest.BlockReactionRequestHandler(representative)
        {
            AnsweringFactions = new List<Faction>(group),
            // Sent explicitly so the client prompt offers only block-eligible cards rather than
            // everything tagged IsActivatable. Tag.IsBlockReaction itself stays server-internal.
            TargetCardIds = UnionOfOffers(group, offers),
            DisplayCardIds = MergedDisplayCardIds(group, offers),
        };
        StampTrigger(request, CurrentBlockTrigger);

        return await AwaitReaction(request, group, offers, withdrawToken);
    }

    /// <summary>
    /// Send a reaction prompt, record what it says about skipping, and resolve the card it came back
    /// with to the faction that owns it. Shared by the block and after-reaction windows, which differ
    /// only in the request they build.
    /// </summary>
    private static async Task<(Faction faction, int cardId)> AwaitReaction(
        InputRequest request, List<Faction> group, Dictionary<Faction, List<int>> offers,
        CancellationToken withdrawToken)
    {
        InputRequest responseDto = await NetworkApi.Instance.SendInputRequest(request, withdrawToken);

        // Not for a withdrawn prompt: the player never got to answer it, so there is no skip scope
        // of theirs to record — reading the untouched default would silence them for the rest of
        // the turn step on a decision somebody else made.
        //
        // One scope, recorded for every faction the prompt asked: the player pressed one button about
        // one prompt. See InputRequest.ReactionSkipScope.
        if (!withdrawToken.IsCancellationRequested)
            foreach (Faction faction in group)
                GameFlow.Instance.RecordReactionSkip(faction, responseDto.ReactionSkipScope);

        int cardId = responseDto.ResponseCardIds.Count > 0 ? responseDto.ResponseCardIds[0] : -1;
        if (cardId == -1) return (Faction.NONE, -1);

        // Resolved from what the host offered, never from the card itself. A merged prompt spans several
        // factions' cards, so an answer that named a card outside the offer would otherwise be played
        // for whichever faction happens to own it — a stale or malformed response becoming a free
        // reaction. The offer sets are disjoint by owner (CardState.AllForFaction filters on Faction),
        // so the first match is the only one.
        foreach (Faction faction in group)
        {
            if (offers.TryGetValue(faction, out List<int> options) && options.Contains(cardId))
                return (faction, cardId);
        }

        DebugUtilities.PrintPeerError(
            $"Reaction prompt for {string.Join(", ", group)} answered with card {cardId}, which none of " +
            "them was offered — treating it as a pass");
        return (Faction.NONE, -1);
    }

    /// <summary>
    /// The group's representative faction — the one the request routes by — or false when no
    /// PlayerScene controls it. Every faction in a group shares a seat, so one check covers the group.
    /// </summary>
    private static bool TryResolveSeat(List<Faction> group, string caller, out Faction representative)
    {
        representative = group.Count > 0 ? group[0] : Faction.NONE;
        if (representative != Faction.NONE
            && PlayerFactionRegistry.GetPlayerSceneForFaction(representative) != null)
            return true;

        DebugUtilities.PrintPeerError($"{caller}: No player found controlling {representative}");
        return false;
    }

    /// <summary>Every card the group may choose from, across all of its factions.</summary>
    private static List<int> UnionOfOffers(List<Faction> group, Dictionary<Faction, List<int>> offers) =>
        group.SelectMany(faction => offers.TryGetValue(faction, out List<int> options)
                ? options
                : Enumerable.Empty<int>())
            .Distinct()
            .ToList();

    /// <summary>
    /// Everything a merged reaction prompt draws: each asked faction's whole event-triggered table, so
    /// the player can see why nothing of a given country's applies rather than facing a prompt that
    /// silently omits cards they know they hold. See <see cref="ReactionWindowDisplayCardIds"/>.
    /// </summary>
    private static List<int> MergedDisplayCardIds(List<Faction> group, Dictionary<Faction, List<int>> offers) =>
        group.SelectMany(faction => ReactionWindowDisplayCardIds(
                faction,
                offers.TryGetValue(faction, out List<int> options) ? options : null))
            .Distinct()
            .ToList();

    /// <summary>
    /// Put the event being reacted to on the request, so the prompt can say what it is answering and
    /// show where on the board it landed. A null trigger leaves the request unstamped — RequestBlock's
    /// CurrentBlockTrigger is nullable, and an own play outside any reaction has nothing to show.
    /// </summary>
    private void StampTrigger(InputRequest request, ChangeEvent trigger)
    {
        if (trigger == null) return;
        request.StampTrigger(trigger, GetTriggerCardId(trigger));
    }

    /// <summary>Card IDs of hand cards the faction can play from hand.</summary>
    public List<int> PlayableCardIds(Faction faction) => ActivatableCardIds(faction).Where(id => CardState.ForId(id).IsPlayed == false).ToList();

    public List<int> PlayableHandCardIds(Faction faction) => PlayableCardIds(faction).Intersect(DeckState.ForFaction(faction).HandCardIds).ToList();

    /// <summary>Card IDs of status/response cards the faction can activate now.</summary>
    public List<int> ActivatableCardIds(Faction faction) => CardState.AllForFaction(faction).Values.Where(cs => cs.Tags.Has(Tag.IsActivatable, faction)).Select(cs => cs.Id).ToList();

    /// <summary>Card IDs of after-reactions (non-block) available to the faction.</summary>
    public List<int> GetAfterReactionOptions(Faction faction) => CardState.AllForFaction(faction).Values.Where(cs => cs.Tags.Has(Tag.IsAfterReaction, faction)).Select(cs => cs.Id).ToList();

    /// <summary>Card IDs of block reactions available to the faction.</summary>
    public List<int> GetBlockReactionOptions(Faction faction) => CardState.AllForFaction(faction).Values.Where(cs => cs.Tags.Has(Tag.IsBlockReaction, faction)).Select(cs => cs.Id).ToList();

    /// <summary>
    /// True if the faction holds at least one face-down Response card on the table, or a Bolster card in
    /// hand (Total War): either could answer the event unseen.
    ///
    /// Such a faction is offered a reaction window even with nothing activatable. Asking only when a
    /// reaction is actually available makes the mere appearance of the prompt proof that the hidden
    /// card reacts to exactly this event — and its absence proof that it does not. The empty prompt
    /// is the cover story; the player passes with Skip.
    ///
    /// A card cannot be its own window's cover, but that no longer needs handling here: introduction
    /// events open no reaction window at all, so the only window a freshly played Response card could
    /// have been asked about — its own — does not exist.
    /// </summary>
    public static bool HasHiddenResponseCards(Faction faction) =>
        DeckState.ForFaction(faction).ResponseCardIds.Any(id => CardState.ForId(id)?.IsRevealed == false)
        || DeckState.ForFaction(faction).HandCardIds.Any(id => CardState.ForId(id)?.CardData.CardType == CardType.BOLSTER);

    /// <summary>
    /// Every event-triggered card the faction has on the table: the full set a reaction prompt puts
    /// in front of the player, whether or not each one can be played right now. The prompt then
    /// greys out and un-clicks everything outside <see cref="GetAfterReactionOptions"/> /
    /// <see cref="GetBlockReactionOptions"/>.
    ///
    /// Showing only the playable cards left the player guessing why a card they knew they held was
    /// absent — and an always-ask window showed an empty table, which reads as a bug rather than as
    /// "nothing of yours triggers here". Both piles are on-table only: DeckState.DiscardCard removes
    /// a spent card from them.
    ///
    /// The two piles are filtered differently, deliberately:
    ///
    /// Status cards must have an event-based trigger. HasEventBasedTrigger is the same property
    /// CanBeActivated uses to keep them out of reaction chains, so a passive modifier — or a scoring
    /// card, or a Play-step activation — is not shown as a reaction that merely is not available.
    ///
    /// Response cards are shown unconditionally. A Response card is on the table precisely to be
    /// activated, and an unrevealed one is what opened this window in the first place
    /// (see <see cref="HasHiddenResponseCards"/>) — so filtering it out produced the exact empty
    /// prompt the display list exists to explain. Defense of the Motherland, Mobile Force and Truk
    /// have purely state-based triggers (play step / own turn) and so were never drawn in any
    /// reaction window, while causing one on every event.
    /// </summary>
    /// <param name="offeredCardIds">
    /// The window's TargetCardIds, folded in so the display list is always a superset of what the
    /// host is offering. FactionHandDisplay draws only the display list, so an offered card missing
    /// from it is unclickable. Reachable today: ReactionDepth is incremented only in DoCard, so a
    /// trigger event raised outside a card play (a step mutator, the draw step) opens an
    /// after-reaction window at depth 0, where CanBeActivated's reactionDepth == 0 branch admits a
    /// purely state-based Status card (StatusVolksturm, StatusSuperiorPlanning) that this method's
    /// Status filter excludes.
    /// </param>
    public static List<int> ReactionWindowDisplayCardIds(Faction faction, List<int> offeredCardIds = null)
    {
        DeckState deck = DeckState.ForFaction(faction);
        return deck.StatusCardIds
            .Where(id => CardState.ForId(id)?.CardLogic?.HasEventBasedTrigger == true)
            .Concat(deck.ResponseCardIds)
            .Union(offeredCardIds ?? Enumerable.Empty<int>())
            .ToList();
    }

    /// <summary>
    /// Every table card the faction can activate during its Play step — instead of playing from hand,
    /// or alongside it for the ones that do not spend the play (see Condition.IsPlayCardStep) — which
    /// is what the hand-play prompt draws beside the hand, whether or not each can be used right now.
    /// The prompt greys out and un-clicks everything outside <see cref="ActivatableCardIds"/>.
    ///
    /// The same reasoning as <see cref="ReactionWindowDisplayCardIds"/>: a card the player knows they
    /// have on the table, simply missing from the prompt, reads as a bug — and the hand it sits beside
    /// already shows its unplayable cards greyed rather than hiding them.
    ///
    /// Scanned over CardState rather than the DeckState piles, the same way <see cref="ActivatableCardIds"/>
    /// next to it does — a Bulletin is in NO pile (see BulletinCardState), so a pile scan dropped the
    /// always-available Reallocate Resources action from the fan on exactly the turns it was not usable,
    /// which is the opposite of the greying-out this method exists for.
    ///
    /// IsPlayed is what keeps a Status card still in HAND out of the side fan: CardTriggers() does not
    /// depend on it, so an unplayed one would otherwise appear in the hand fan and the side fan at once.
    /// It is also what BulletinCardState hardcodes to true, so a Bulletin passes. IsDiscarded is the
    /// other half: a discarded card keeps Tag.IsPlayed (see GameStateCalculator.CalculatePlayedCardsForFaction),
    /// so a Status card that has left the table would come back as a side-fan card without it.
    /// </summary>
    public static List<int> PlayStepActivationCardIds(Faction faction)
    {
        return CardState.AllForFaction(faction).Values
            .Where(cardState => cardState.IsPlayed
                             && !cardState.IsDiscarded
                             && cardState.CardLogic?.IsPlayStepActivation == true)
            .Select(cardState => cardState.Id)
            .ToList();
    }

    /// <summary>
    /// True when every player can already see what this table card is: a Status card sits face up,
    /// and a Response card stays face up once an earlier activation revealed it. A window opened by
    /// such a card leaks nothing whether it appears or not. A Bolster in hand is hidden like a face-down Response.
    /// </summary>
    private static bool IsPubliclyVisibleTableCard(int cardId)
    {
        CardState card = CardState.ForId(cardId);
        return card != null && (card.CardData.CardType is not (CardType.RESPONSE or CardType.BOLSTER) || card.IsRevealed);
    }

    /// <summary>
    /// Whether to open a reaction window for this faction, given the reactions it can actually play.
    /// The single gate for both the block and the after-reaction path. <paramref name="coverHidden"/>
    /// false opens it only when something can be played: a supply loss asks nobody else, accepting
    /// that the window shows the faction holds a card for it.
    /// </summary>
    private static bool ShouldOpenReactionWindow(Faction faction, List<int> options, bool coverHidden = true)
    {
        // A scoped skip only silences the windows that exist to hide information. A face-up Status
        // card (or an already-revealed Response) is public knowledge, so the player keeps that
        // window — only the ones that exist solely because of face-down cards go away.
        if (GameFlow.Instance.IsSkippingReactions(faction))
            return options.Any(IsPubliclyVisibleTableCard);

        return options.Count > 0 || (coverHidden && HasHiddenResponseCards(faction));
    }

    /// <summary>A unit lost to the Supply step: nobody caused it, and its windows open only for a card that can answer it.</summary>
    private static bool IsSupplyLoss(ChangeEvent changeEvent) =>
        changeEvent is RemoveUnitChangeEvent { Reason: UnitRemovalReason.SUPPLY };

    public List<T> GetChangeEvents<T>() where T : ChangeEvent
    {
        return ChangeEventsPool.OfType<T>().ToList();
    }

    // ── Lifecycle ──────────────────────────────────────────────────────────────

    private void Finish()
    {
        DebugUtilities.PrintPeer("CardPlayRound: finished");
        Current = null;
        EventBus.Emit(EventBus.SignalName.CardPlayPoolFinished);
    }

    public void ClearPool()
    {
        // The round's change events are about to go away, so no card may keep pointing at one.
        CardPool.ForEach(cardState => { if (cardState.CardLogic != null) cardState.CardLogic.ActivationTrigger = null; });
        CardPool.Clear();
        ChangeEventsPool.Clear();
        LastChangeEvent = null;
        ReactionDepth = 0;
        Current = null;
        _afterReactionPassedFactions.Clear();
    }

    // ── Private helpers ────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the card ID to display for a trigger event.
    /// Prefers the event's own source card; falls back to the last card in the pool.
    /// </summary>
    private int GetTriggerCardId(ChangeEvent trigger)
    {
        if (trigger?.SourceCardId > -1) return trigger.SourceCardId;
        return CardPool.LastOrDefault()?.Id ?? -1;
    }
}
