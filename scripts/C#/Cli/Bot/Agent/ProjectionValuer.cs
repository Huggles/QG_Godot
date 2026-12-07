using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

/// <summary>
/// Prices a forked board for one faction, in victory points relative to the live board — and through
/// that, a single step outcome or a whole card, including the after-reactions each event would open
/// (see <see cref="ReactionForecast"/>).
///
/// The value is the change in the team's lead: score gained now, plus per-turn income gained times the
/// rounds left (<see cref="Horizon"/>), minus the same for the enemy team, plus <see cref="CardValue"/>
/// for every card the enemy loses and minus it for every card this team loses (with <c>bot_scarcity</c>,
/// a deck card lost costs <see cref="DeckCardVp"/> plus the shortfall). Income is supply stars
/// plus Status-card VP; <c>bot_value_status=none|AXIS|ALLIES</c> drops the Status half for an A/B
/// (it measured +17pp Axis / +6pp Allies on 2026-10-04). Events are applied to the
/// fork by their own Mutate and the board's tags — supply included — are re-derived after each one.
///
/// Pure with respect to the game: it only reads live state and forks, frees every outcome it builds, and
/// draws nothing.
/// </summary>
public static class ProjectionValuer
{
    // A projected hand discard gives up the cards this valuer prices lowest, as the bot's live discard does.
    static ProjectionValuer() => ForceDiscardHandCardsChangeEvent.ForkChoice = CheapestHandCards;

    /// <summary>
    /// What one card in hand or deck is worth in VP. The one number here that is a guess rather than
    /// the scoring rule: without it every discard is free, and a card that pays two cards to battle
    /// looks better than one that pays nothing. Measure before trusting.
    /// </summary>
    public const double CardValue = 1.0;

    /// <summary>
    /// What one card is worth to <paramref name="faction"/> right now. <see cref="CardValue"/> unless
    /// <c>bot_card_value=all|none|AXIS|ALLIES</c> includes it; then a card is worth what an average play
    /// from its own hand is worth this turn — the mean of each hand card's single-play value
    /// (<see cref="ValueCard"/>, negatives and unvalued cards counting 0), never less than
    /// <see cref="CardValue"/>.
    ///
    /// A fixed price drifts away from everything else: once pieces and reach make a Build worth more,
    /// five cards for one Build (Reallocate Resources) look ever cheaper. Priced by the plays they could
    /// have been, cards cost what the same valuation says a play is worth.
    ///
    /// Measured once while the board stands still (the turn, the faction asking, its hand and its deck),
    /// at the flat price: the hand's own valuations must not ask what a card is worth while they run.
    /// </summary>
    public static double CardWorth(Faction faction)
    {
        if (_pricing || !BotSides.Includes("bot_card_value", "none", faction)) return CardValue;

        BoardState live = BoardState.Live;
        FactionRecord own = live.ForFaction(faction);
        var stamp = (live.GameTurn, string.Join(",", own.Hand) + "/" + BotPersonas.For(faction)?.Agenda?.Id, own.Deck.Count);
        if (Worth.TryGetValue(faction, out var known) && known.Stamp == stamp) return known.Worth;

        double worth;
        Dictionary<int, double> prices = new();
        _pricing = true;
        try
        {
            List<int> hand = own.Hand.ToList();
            Dictionary<int, double?> values = hand.Distinct().ToDictionary(id => id, id => ValueCard(id, faction));
            double total = hand.Sum(id => Math.Max(values[id] ?? 0, 0));
            worth = hand.Count == 0 ? CardValue : Math.Max(total / hand.Count, CardValue);
            // A card the persona's agenda names costs at least its floor to give up (BotPersonas.CardFloor).
            foreach ((int id, double? value) in values) prices[id] = Math.Max(Price(value, worth), BotPersonas.CardFloor(faction, id));
        }
        finally
        {
            _pricing = false;
        }
        Worth[faction] = (stamp, worth, prices);
        if (CliArgs.Verbose) DebugUtilities.PrintAi($"CARDWORTH {faction} = {worth:0.##} over {own.Hand.Count} hand card(s)");
        return worth;
    }

    /// <summary>
    /// What giving up one hand card costs: its play value now, never less than an average card's. What it could do on
    /// our next turn the tree search sees by playing that turn; past it, an average card is the estimate.
    /// </summary>
    private static double Price(double? value, double worth) => Math.Max(value ?? worth, worth);

    /// <summary>
    /// Each card in <paramref name="faction"/>'s live hand priced by <see cref="Price"/>, for <c>bot_card_prices</c>;
    /// null when cards are priced flat. Measured with <see cref="CardWorth"/>, so as cheap as it once that has run.
    /// </summary>
    public static IReadOnlyDictionary<int, double> HandPrices(Faction faction)
    {
        CardWorth(faction);
        return BotSides.Includes("bot_card_prices", "all", faction) && Worth.TryGetValue(faction, out var known) ? known.Prices : null;
    }

    /// <summary>The hand prices without the cards <paramref name="played"/>: a play spends one card, like the pass it is compared with.</summary>
    public static IReadOnlyDictionary<int, double> WithoutPlayed(IReadOnlyDictionary<int, double> prices, IReadOnlyCollection<int> played)
    {
        if (prices == null || played.Count == 0) return prices;
        return prices.Where(p => !played.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
    }

    /// <summary>
    /// The <paramref name="count"/> cards of <paramref name="faction"/>'s hand on a fork it would give up first, the
    /// cheapest by the last prices measured (a card with none at the average); null when its hand was never priced.
    /// The searching faction's live hand cards go by their keep value instead (<see cref="PimcSearch.KeepsFor"/>), as its live discard does.
    /// Reads the cache only: safe on the threads a search runs on.
    /// </summary>
    public static List<int> CheapestHandCards(BoardState board, Faction faction, int count)
    {
        if (!Worth.TryGetValue(faction, out var known)) return null;
        IReadOnlyDictionary<int, double> keeps = PimcSearch.KeepsFor(faction);
        return board.ForFaction(faction).Hand
            .OrderBy(id => keeps != null && keeps.TryGetValue(id, out double keep) ? keep
                : known.Prices.TryGetValue(id, out double price) ? price : known.Worth)
            .Take(count).ToList();
    }

    // Per thread: one thread pricing a hand must not make another's valuations fall back to the flat price.
    [ThreadStatic] private static bool _pricing;
    private static readonly ConcurrentDictionary<Faction, ((int, string, int) Stamp, double Worth, Dictionary<int, double> Prices)> Worth = new();

    /// <summary>Drop cached card worths, which depend on the valuation switches.</summary>
    public static void ForgetCaches()
    {
        Worth.Clear();
        DelayedCardValue.Forget();
    }

    /// <summary>Rounds still to score, floored at 1 so a last-round income change still counts.</summary>
    public static int Horizon
    {
        get
        {
            GameFlow flow = GameFlow.Instance;
            return flow == null ? 1 : Math.Max(flow.MaxRound - flow.Round, 1);
        }
    }

    /// <summary>The forked board's worth to <paramref name="faction"/>'s team, relative to the live board.</summary>
    public static double Value(BoardState board, Faction faction) => Value(board, faction, Horizon);

    /// <summary>
    /// <see cref="Value(BoardState, Faction)"/> with income counted over <paramref name="horizon"/>
    /// rounds — fewer for a board reached on a later turn (see <see cref="TurnLookahead"/>).
    /// </summary>
    public static double Value(BoardState board, Faction faction, int horizon) => Value(board, faction, horizon, null);

    /// <summary>
    /// With <paramref name="prices"/> (<see cref="HandPrices"/>), each of <paramref name="faction"/>'s own live hand
    /// cards no longer in its hand costs its own price rather than an average card's.
    /// </summary>
    public static double Value(BoardState board, Faction faction, int horizon, IReadOnlyDictionary<int, double> prices)
    {
        if (!SearchProfile.On) return ValueCore(board, faction, horizon, prices);
        long start = SearchProfile.EnterValue();
        try { return ValueCore(board, faction, horizon, prices); }
        finally { SearchProfile.ExitValue(start); }
    }

    /// <summary>
    /// A search leaf: a finished game is only won or lost (<see cref="Outcome"/>), else the board's value. As a board, an
    /// ending win scored below playing on (US Patton Advances, 2026-12-07). <c>bot_win_vp=0</c> restores the board value.
    /// </summary>
    internal static double Leaf(BoardState board, Faction faction, bool over, int horizon, IReadOnlyDictionary<int, double> prices) =>
        over && WinVp > 0 ? Outcome(board, faction) : Value(board, faction, horizon, prices);

    /// <summary>What a won game is worth to the search, and minus it a lost one (<c>bot_win_vp</c>, 100).</summary>
    public static double WinVp => CliArgs.GetDouble("bot_win_vp", 100);

    /// <summary>
    /// ±(<see cref="WinVp"/> + rounds left): won or lost by <paramref name="faction"/>'s team (Axis wins ties). The rounds left
    /// rank a sooner win above a later one; with all wins tied, a plan that waited a turn to win was as good as winning now.
    /// </summary>
    internal static double Outcome(BoardState board, Faction faction)
    {
        FactionTeam winner = StepRules.TeamScore(board, FactionTeam.ALLIES) > StepRules.TeamScore(board, FactionTeam.AXIS)
            ? FactionTeam.ALLIES : FactionTeam.AXIS;
        return (winner == StaticGameData.FactionTeamForFaction(faction) ? 1 : -1) * (WinVp + IsmctsSearch.Horizon(board, false));
    }

    private static double ValueCore(BoardState board, Faction faction, int horizon, IReadOnlyDictionary<int, double> prices)
    {
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        FactionTeam enemy = StaticGameData.OpponentFactionTeamForFaction(faction);
        Terms terms = new(CardWorth(faction), BotSides.Includes("bot_value_status", "all", faction),
                          BotSides.Includes("bot_material", "none", faction) ? MaterialVp : 0,
                          BotSides.Includes("bot_reach", "none", faction) ? ReachWeight : 0,
                          BotSides.Includes("bot_scarcity", "none", faction),
                          BotSides.Includes("bot_threat", "none", faction) ? ThreatRounds : 0,
                          faction, prices, SpaceMaps.Applies(faction), SpaceMaps.ForwardApplies(faction));
        return TeamDelta(board, team, horizon, terms) - TeamDelta(board, enemy, horizon, terms);
    }

    /// <summary>Which optional terms a valuation counts, and at what weight; 0 leaves a term out.</summary>
    private readonly record struct Terms(double Card, bool Status, double Material, double Reach, bool Scarcity, double Threat,
                                         Faction Own, IReadOnlyDictionary<int, double> Prices, bool Maps, bool Forward);

    /// <summary>
    /// Rounds of income a star an enemy can attack is expected to lose (<c>bot_threat_rounds</c>, 0.5; was 2): the attacker
    /// still needs a battle card and may be removed first, so a threat is a risk, not half a loss (user, 2026-11-30).
    /// </summary>
    public static double ThreatRounds => CliArgs.GetDouble("bot_threat_rounds", 0.5);

    /// <summary>
    /// How many of <paramref name="faction"/>'s remaining turns its cards cannot cover on
    /// <paramref name="board"/>: each turn spends at least the card it plays, and hand and deck are all
    /// it has left to play. For <c>bot_scarcity=all|none|AXIS|ALLIES</c>, each such turn costs what a play
    /// is worth (<see cref="CardWorth"/>) and the VP a turn with an empty hand forfeits — the price of
    /// burning cards (four for Reallocate Resources) once the deck can no longer last the game. While
    /// the deck can, cards above the need cost only their own worth.
    /// </summary>
    /// <summary>
    /// With <c>bot_scarcity</c>, what a deck card lost (Free France, Wartime Production, an enemy's EW card) costs
    /// on top of the shortfall: <c>bot_deck_card_vp</c>, 1 by default. Free, it made any extra piece worth a discard.
    /// </summary>
    public static double DeckCardVp => CliArgs.GetDouble("bot_deck_card_vp", 1.0);

    private static int Shortfall(BoardState board, Faction faction, int horizon)
    {
        FactionRecord piles = board.ForFaction(faction);
        return Math.Max(horizon - piles.Hand.Count - piles.Deck.Count, 0);
    }

    /// <summary>
    /// What one piece on the board is worth in VP for <c>bot_material=all|none|AXIS|ALLIES</c>, set by
    /// <c>bot_material_vp</c> (1 by default): the card and the turn it takes to build it again. Without
    /// it a piece that earns nothing this turn is worth nothing, so a Navy holding the sea lanes can be
    /// sunk for free and a card that saves one (Radar) can never be worth its cost.
    /// </summary>
    public static double MaterialVp => CliArgs.GetDouble("bot_material_vp", 1.0);

    /// <summary>
    /// <c>bot_material_mode</c>: <c>useful</c> (the default) counts only pieces that do something, see
    /// <see cref="UsefulPieces"/>; <c>flat</c> every piece; <c>front</c> a piece next to an enemy fully and any other
    /// half (measured bad for the Allies, who win by spreading out, on 2026-10-12).
    /// </summary>
    private static string MaterialMode => CliArgs.Get("bot_material_mode", "useful");

    /// <summary>What <paramref name="faction"/>'s pieces on <paramref name="board"/> are worth, in units of <see cref="MaterialVp"/>.</summary>
    private static double Material(BoardState board, Faction faction, bool maps, bool forward)
    {
        List<int> units = board.ActiveUnitIds(faction);
        string mode = MaterialMode;
        if (maps) return MappedPieces(board, faction, units, forward);
        if (mode == "useful") return UsefulPieces(board, faction, units);
        if (mode != "front") return units.Count;

        FactionTeam enemy = StaticGameData.OpponentFactionTeamForFaction(faction);
        double total = 0;
        foreach (int unitId in units)
        {
            CountryState at = board.CountryStateOf(UnitState.ForId(unitId));
            if (at == null) continue;
            bool front = board.AdjacentCountryIds(faction, at)
                .Any(id => CountryState.ForId(id) is { } neighbour
                           && board.UnitsIn(neighbour).Keys.Any(f => StaticGameData.FactionTeamForFaction(f) == enemy));
            total += front ? 1.0 : 0.5;
        }
        return total;
    }

    /// <summary>
    /// With <c>bot_space_maps</c>: each piece worth its space on <paramref name="faction"/>'s map (<see cref="SpaceMaps"/>), the
    /// faction's own value there less what enemy cards aim at it. A piece by the capital or on a star a card of its deck names
    /// counts most; one far off in a corner the faction can do little with, least. A space a teammate earlier in turn order
    /// also stands in is held by that teammate; this piece there counts as a footing for the faction's own builds and battles
    /// (<see cref="SpaceMaps.FootingWorth"/>, <c>bot_space_shared</c>), else nothing. With <c>bot_space_forward</c> the value
    /// is scaled by what the piece is for (<see cref="SpaceMaps.Use"/>): a dead end behind the team's own coast is worth
    /// little, however close to home.
    /// </summary>
    private static double MappedPieces(BoardState board, Faction faction, List<int> units, bool forward)
    {
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        bool[] held = forward ? SpaceMaps.HeldStars(team, board) : null;
        bool shared = forward && SpaceMaps.SharedApplies(faction);
        double total = 0;
        foreach (int unitId in units)
        {
            if (board.CountryStateOf(UnitState.ForId(unitId)) is not { } at) continue;
            if (FirstOfTeam(board.UnitsIn(at), team) == faction)
                total += forward ? SpaceMaps.Worth(faction, at.Id, held) : SpaceMaps.Value(faction, at.Id);
            else if (shared)
                total += SpaceMaps.FootingWorth(faction, at.Id, held);
        }
        return total;
    }

    /// <summary>
    /// The pieces that stand on a supply star, or are among their team's closest pieces to a star the team does not
    /// hold, one per space (a second team piece there adds nothing; the first faction in turn order owns it). Any
    /// other piece (Canada behind US East) brings the team nearer nothing worth having, and counts 0.
    /// </summary>
    private static int UsefulPieces(BoardState board, Faction faction, List<int> units)
    {
        List<CountryState> map = CountryState.AllCountryStates;
        FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
        HashSet<int> ours = new();
        foreach (Faction member in StaticGameData.FactionsForTeam(team))
        {
            if (FactionState.ForEnum(member) == null) continue;
            foreach (int unitId in board.ActiveUnitIds(member))
                if (board.CountryStateOf(UnitState.ForId(unitId)) is { } at) ours.Add(at.Id);
        }

        HashSet<int> closest = new();
        foreach (CountryState star in map)
        {
            if (star == null || !board.IsSupplySpace(star, faction) || ours.Contains(star.Id)) continue;
            int best = MapDistance.Far;
            foreach (int id in ours) best = Math.Min(best, MapDistance.Between(id, star.Id));
            if (best >= MapDistance.Far) continue;
            foreach (int id in ours) if (MapDistance.Between(id, star.Id) == best) closest.Add(id);
        }

        int count = 0;
        foreach (int unitId in units)
        {
            if (board.CountryStateOf(UnitState.ForId(unitId)) is not { } at || !(board.IsSupplySpace(at, faction) || closest.Contains(at.Id))) continue;
            if (FirstOfTeam(board.UnitsIn(at), team) == faction) count++;
        }
        return count;
    }

    /// <summary>The lowest faction of <paramref name="team"/> among <paramref name="units"/>' occupants: the one a space's piece counts for.</summary>
    private static Faction FirstOfTeam(Dictionary<Faction, int> units, FactionTeam team)
    {
        Faction first = Faction.NONE;
        bool found = false;
        foreach (Faction occupant in units.Keys)
            if (StaticGameData.FactionTeamForFaction(occupant) == team && (!found || occupant < first))
            {
                first = occupant;
                found = true;
            }
        return first;
    }

    /// <summary>
    /// How much of the income a faction's best next build would add counts as income already, for
    /// <c>bot_reach=all|none|AXIS|ALLIES</c>, set by <c>bot_reach_weight</c> (0.5 by default) — see
    /// <see cref="VpMath.TeamBuildReachVp"/>. Pieces near income they could take are worth that much more
    /// than the same pieces out of reach, for as long as no enemy piece could reach it first.
    /// </summary>
    public static double ReachWeight => CliArgs.GetDouble("bot_reach_weight", 0.5);

    private static double TeamDelta(BoardState board, FactionTeam team, int horizon, Terms terms)
    {
        BoardState live = BoardState.Live;
        double score = 0, cards = 0, units = 0, shortfall = 0, deck = 0;
        foreach (Faction member in StaticGameData.FactionsForTeam(team))
        {
            if (FactionState.ForEnum(member) == null) continue;
            FactionRecord mine = board.ForFaction(member), now = live.ForFaction(member);
            score += mine.Score - now.Score - (mine.ProjectedCharge - now.ProjectedCharge);
            // With scarcity on, a hand card lost costs a play and a deck card lost DeckCardVp (a draw moves one
            // to the other and costs nothing); Shortfall adds the rest once the cards cannot last the game.
            // A Draw step's refill only brings later cards forward: the hand cards lost before it still cost a play.
            if (terms.Scarcity)
            {
                int handLost = Math.Max(now.Hand.Count - (mine.Hand.Count - mine.StepDrawn), 0);
                int allLost = now.Hand.Count + now.Deck.Count - mine.Hand.Count - mine.Deck.Count;
                cards -= handLost;
                deck += Math.Max(allLost - handLost, 0);
                // Priced per card: each own card gone from the hand costs its price instead of the average already counted.
                if (terms.Prices != null && member == terms.Own)
                    foreach (int id in now.Hand)
                        if (!mine.Hand.Contains(id) && terms.Prices.TryGetValue(id, out double price)) score -= price - terms.Card;
            }
            else cards += mine.Hand.Count - now.Hand.Count + mine.Deck.Count - now.Deck.Count;
            if (terms.Material != 0) units += Material(board, member, terms.Maps, terms.Forward) - Material(live, member, terms.Maps, terms.Forward);
            if (terms.Scarcity) shortfall += Shortfall(board, member, horizon) - Shortfall(live, member, horizon);
        }

        // A Status card's VP a turn counts for a handful of turns at most (DelayedCardValue.StatusTurns), never to the end.
        int status = terms.Status ? VpMath.StatusCardVpRateOn(team, board) - VpMath.StatusCardVpRateOn(team, live) : 0;
        double statusVp = status * (double)Math.Min(horizon, DelayedCardValue.StatusTurns);
        // Each reachable build's income counts only for the rounds before an enemy piece could reach its space.
        double reach = terms.Reach != 0 ? VpMath.TeamBuildReachVp(team, board, horizon) - VpMath.TeamBuildReachVp(team, live, horizon) : 0;
        if (terms.Threat > 0)
            return score + VpMath.SupplyStarVpHeld(team, board, horizon, terms.Threat) - VpMath.SupplyStarVpHeld(team, live, horizon, terms.Threat)
                   + statusVp + reach * terms.Reach + cards * terms.Card + units * terms.Material - shortfall * (terms.Card + 1)
                   - deck * DeckCardVp;

        int rate = VpMath.SupplyStarVpRate(team, board) - VpMath.SupplyStarVpRate(team, live);
        return score + statusVp + rate * horizon + reach * terms.Reach + cards * terms.Card + units * terms.Material
               - shortfall * (terms.Card + 1) - deck * DeckCardVp;
    }

    /// <summary>The value of one event on its own, with the reactions it opens; null when it cannot happen.</summary>
    public static double? ValueOf(ChangeEvent changeEvent, Faction faction)
    {
        if (changeEvent == null) return 0;
        List<StepOption> built = new();
        try
        {
            GameSituation start = Start();
            BoardState board = ApplyFunded(changeEvent, start.WithBoard(start.Board.Fork()), start.Board, faction, 0, built);
            return board == null ? null : Value(board, faction);
        }
        finally
        {
            StepChoice.Release(built);
        }
    }

    /// <summary>
    /// The best a card could do if played now: its unfinished steps projected in order, each step taking
    /// its best option given the one before it, reactions included. Null when any step cannot say what it
    /// does — a free-form step, or an outcome no board can take.
    ///
    /// Steps are treated as all running: conditions are not checked, since a later step's conditions read
    /// a board the earlier steps have not changed yet. A step with no options does nothing and hands the
    /// next step no previous outcome. A step that plays another card (Reallocate Resources, Guards) is
    /// worth its best candidate, played out on the board as it stands at that step.
    /// </summary>
    public static double? ValueCard(int cardId, Faction faction)
    {
        CardState state = CardState.ForId(cardId);
        CardLogic card = state?.CardLogic;
        if (card == null) return null;

        List<StepOption> built = new();
        try
        {
            // The card a Status play spends is added back, as every play spends one.
            bool spends = card.IsStatus && BoardState.Live.ForFaction(state.Faction).Hand.Contains(cardId);
            GameSituation board = ProjectCard(cardId, Start(), faction, false, built);
            return board == null ? null : Value(board.Board, faction) + (spends ? CardWorth(faction) : 0);
        }
        finally
        {
            StepChoice.Release(built);
        }
    }

    /// <summary>
    /// <paramref name="start"/>, a fork, as it would be once <paramref name="cardId"/> is played or
    /// activated: null when the card cannot be valued (see <see cref="ValueCard"/>).
    ///
    /// A Status card from hand is only put on the table: its modifier is its standing effect (Scorched Earth
    /// cuts supply), and its steps are later turns' firings, priced by DelayedCardValue, never one imagined
    /// now (Frontal Assault paying two hand cards for a battle nobody fought). With <paramref name="spendFromHand"/>
    /// — a line of several turns, which must not play the same card twice — every card in hand leaves it and a
    /// Response is only put down too. Otherwise only the steps of a card in hand are projected.
    /// </summary>
    internal static GameSituation ProjectCard(int cardId, GameSituation start, Faction faction, bool spendFromHand,
                                              List<StepOption> built)
    {
        CardState state = CardState.ForId(cardId);
        CardLogic card = state?.CardLogic;
        if (card == null) return null;

        bool inHand = start.Board.ForFaction(state.Faction).Hand.Contains(cardId);
        if (inHand && spendFromHand)
            return PlayCard(cardId, start, faction, 0, built, steps: !(card.IsStatus || card.IsResponse));
        if (inHand && card.IsStatus)
            return PlayCard(cardId, start, faction, 0, built, steps: false);

        if (!inHand && start.Board.IsPlayed(state))
        {
            start = Activate(state, start, start.ReactionTrigger, faction, built);
            if (start == null) return null;
        }
        return PlaySteps(Unfinished(card, start), start, faction, 0, built);
    }

    /// <summary>
    /// A table card's activation on a fork, as CardPlayRound.DoCard applies it live before the steps: the turn
    /// recorded, the card revealed, a Response discarded. Without it a fork never learns the card was used,
    /// so a once-per-turn Status or a spent Response could fire again later in the same projection.
    /// <c>bot_record_activations=all|none|AXIS|ALLIES</c>, all by default. Null when it cannot be applied.
    /// </summary>
    internal static GameSituation Activate(CardState card, GameSituation situation, ChangeEvent reactedTo, Faction valuer,
                                           List<StepOption> built)
    {
        if (!BotSides.Includes("bot_record_activations", "all", valuer) || card.CardLogic.CardSteps.Count == 0)
            return situation;

        ActivateReactionChangeEvent activation = new(card.Faction, card.Id, reactedTo) { IsTrigger = false };
        built.Add(new StepOption(null, activation));
        return situation.Board.Apply(activation, situation, cardTags: false) ? situation.After(activation) : null;
    }

    /// <summary>A card's steps still to run: all of them on a re-armed later turn.</summary>
    internal static IEnumerable<CardStep> Unfinished(CardLogic card, GameSituation situation)
        => card.CardSteps.Where(s => situation.Rearmed || !s.StepFinished);

    /// <summary>
    /// What a play step would gain by playing <paramref name="cardId"/> now: the card is played onto the
    /// fork and all its steps are projected. For the prompt in which such a step asks which card to take; a card
    /// taken from the deck is charged its deck tempo, as in the play's own valuation.
    /// </summary>
    public static double? ValuePlay(int cardId, Faction faction)
    {
        if (CardState.ForId(cardId)?.CardLogic == null) return null;

        List<StepOption> built = new();
        try
        {
            GameSituation start = Start();
            BoardState before = start.Board.Fork();
            GameSituation board = PlayCard(cardId, start, faction, 1, built);
            if (board == null) return null;
            ChargeDeckTempo(cardId, before, board.Board, faction, Value(before, faction));
            return Value(board.Board, faction);
        }
        finally
        {
            StepChoice.Release(built);
        }
    }

    /// <summary>How deep one card playing another may nest before the valuer stops following it.</summary>
    /// <summary>
    /// How many of its owner's hand and deck cards playing or activating this card uses up (a hand card counts
    /// itself; Reallocate counts its discards and the card it takes), or null when it cannot be projected.
    /// </summary>
    public static int? CardsConsumed(int cardId)
    {
        CardState state = CardState.ForId(cardId);
        if (state?.CardLogic == null) return null;

        FactionRecord live = BoardState.Live.ForFaction(state.Faction);
        bool handPlay = live.Hand.Contains(cardId);
        List<StepOption> built = new();
        try
        {
            GameSituation after = ProjectCard(cardId, Start(), state.Faction, false, built);
            if (after == null) return null;
            FactionRecord piles = after.Board.ForFaction(state.Faction);
            int used = live.Hand.Count + live.Deck.Count - piles.Hand.Count - piles.Deck.Count;
            // A non-Status hand card is projected by its steps alone, without leaving the hand.
            return handPlay && !state.CardLogic.IsStatus ? used + 1 : used;
        }
        finally
        {
            StepChoice.Release(built);
        }
    }

    /// <summary>
    /// Apply an event to <paramref name="tried"/>, a fork of <paramref name="parent"/>. A build with an empty pool
    /// first recalls the unit whose loss costs the deployer least, as UnitPoolShortfall asks live; without it
    /// the projection throws and every new-country build reads as impossible.
    /// </summary>
    internal static BoardState ApplyFunded(ChangeEvent changeEvent, GameSituation tried, BoardState parent, Faction faction,
                                           int depth, List<StepOption> built)
    {
        if (changeEvent is not DeployUnitChangeEvent deploy || !NeedsRecall(deploy, parent)
            || !BotSides.Includes("bot_fund_builds", "none", faction))
            return ReactionForecast.Apply(changeEvent, tried, faction, depth, built);

        foreach (int unitId in RecallOrder(deploy.TriggeringFaction, deploy.UnitType, parent, tried))
        {
            GameSituation funded = tried.WithBoard(tried.Board.Fork());
            RemoveUnitChangeEvent recall = Recall(deploy.TriggeringFaction, unitId, funded.Board);
            built.Add(new StepOption(null, recall));
            if (!funded.Board.Apply(recall, funded, cardTags: false)) continue;
            BoardState board = ReactionForecast.Apply(changeEvent, funded, faction, depth, built);
            if (board != null) return board;
        }
        return null;
    }

    private static bool NeedsRecall(DeployUnitChangeEvent deploy, BoardState board)
    {
        CountryState country = CountryState.ForId(deploy.CountryId);
        return country != null && !board.UnitsIn(country).ContainsKey(deploy.TriggeringFaction)
               && board.AvailableUnitCount(deploy.TriggeringFaction, deploy.UnitType) == 0;
    }

    private static RemoveUnitChangeEvent Recall(Faction faction, int unitId, BoardState board)
        => new(faction, unitId, UnitRemovalReason.RECALL, board) { IsTrigger = false, RegisterInPool = false };

    /// <summary>The faction's units of this type, cheapest to lose first by its own valuation. Cached per board.</summary>
    internal static List<int> RecallOrder(Faction faction, UnitType unitType, BoardState parent, GameSituation situation)
    {
        ConcurrentDictionary<(Faction, UnitType), List<int>> known = RecallOrders.GetOrCreateValue(parent);
        if (known.TryGetValue((faction, unitType), out List<int> order)) return order;

        List<(int Id, double Value)> ranked = new();
        foreach (int unitId in parent.ActiveUnitIds(faction))
        {
            if (UnitState.ForId(unitId)?.Type != unitType) continue;
            // A ChangeEvent is a Godot object the GC never frees, and it holds the fork it was made on.
            GameSituation without = situation.WithBoard(parent.Fork());
            RemoveUnitChangeEvent recall = Recall(faction, unitId, without.Board);
            try
            {
                if (without.Board.Apply(recall, without, cardTags: false)) ranked.Add((unitId, Value(without.Board, faction)));
            }
            finally
            {
                recall.Free();
            }
        }
        order = ranked.OrderByDescending(r => r.Value).ThenBy(r => r.Id).Select(r => r.Id).ToList();
        known[(faction, unitType)] = order;
        return order;
    }

    private static readonly ConditionalWeakTable<BoardState, ConcurrentDictionary<(Faction, UnitType), List<int>>> RecallOrders = new();

    private const int MaxPlayDepth = 2;

    /// <summary>A fork of the live board, in the situation the game is in now.</summary>
    internal static GameSituation Start() => GameSituation.Live.WithBoard(BoardState.Live.Fork());

    /// <summary>
    /// Project <paramref name="steps"/> onto <paramref name="situation"/>'s board, best option each.
    /// Every option is tried on its own fork; null when a step cannot say what it does.
    /// </summary>
    internal static GameSituation PlaySteps(IEnumerable<CardStep> steps, GameSituation situation, Faction faction,
                                            int depth, List<StepOption> built)
    {
        StepOption? previous = null;
        foreach (CardStep step in steps)
        {
            // Paid first, whatever the kind: the board the step's own options are listed on has paid it.
            situation = PayPrices(step, situation, faction, depth, built);
            if (situation == null) return null;

            // No ChangeEvent to project: a registered modifier, or a block of someone else's event.
            if (step.Kind == StepKind.Effect || step.Kind == StepKind.Block) { previous = null; continue; }

            if (step.Kind == StepKind.PlayCard)
            {
                situation = PlayBestCandidate(step, previous, situation, faction, depth, built);
                if (situation == null) return null;
                previous = null;
                continue;
            }

            IReadOnlyList<StepOption> outcomes = step.PossibleOutcomes(new StepContext(situation, previous));
            if (outcomes == null) return null;
            built.AddRange(outcomes);
            if (outcomes.Count == 0) { previous = null; continue; }

            GameSituation best = null;
            StepOption bestOutcome = default;
            double bestValue = double.NegativeInfinity;
            StepOption? emptyBattle = null;
            foreach (StepOption outcome in outcomes)
            {
                // An empty-space battle changes nothing: tried only where it sets off one of the battler's table cards.
                if (IsIdleEmptyBattle(outcome.Event, situation.Board)) { emptyBattle ??= outcome; continue; }
                GameSituation tried = situation.WithBoard(situation.Board.Fork());
                BoardState board = ApplyFunded(outcome.Event, tried, situation.Board, faction, depth, built);
                if (board == null) continue;
                double value = Value(board, faction);
                if (value > bestValue) { bestValue = value; best = tried.WithBoard(board).After(outcome.Event); bestOutcome = outcome; }
            }

            // Nothing else to hit: the card is spent on one empty space, as the live floor does past avoid_empty_battle's veto.
            if (best == null && emptyBattle is { } only)
            {
                GameSituation tried = situation.WithBoard(situation.Board.Fork());
                BoardState board = ApplyFunded(only.Event, tried, situation.Board, faction, depth, built);
                if (board != null) { best = tried.WithBoard(board).After(only.Event); bestOutcome = only; }
            }
            if (best == null) return null;
            situation = best;
            previous = bestOutcome;
        }
        return situation;
    }

    /// <summary>A battle on an empty space that sets off none of the battling faction's table cards (<see cref="BotBattleFacts"/>).</summary>
    private static bool IsIdleEmptyBattle(ChangeEvent outcome, BoardState board) =>
        outcome?.GetType() == typeof(BattleCountryChangeEvent)
        && !BotBattleFacts.EmptyBattleTriggers(board, outcome.TriggeringFaction, ((BattleCountryChangeEvent)outcome).CountryId);

    /// <summary>
    /// <paramref name="step"/>'s prices applied in order on a fork, each by its one outcome. Null when one is
    /// free-form or cannot be paid, as a free-form step makes the whole projection unknown.
    /// </summary>
    private static GameSituation PayPrices(CardStep step, GameSituation situation, Faction faction, int depth, List<StepOption> built)
    {
        foreach (StepPrice price in step.StepPrices)
        {
            IReadOnlyList<StepOption> outcomes = step.PriceOutcomes(price, new StepContext(situation, null));
            if (outcomes == null) return null;
            built.AddRange(outcomes);
            if (outcomes.Count == 0 || outcomes[0].Event == null) continue;

            GameSituation tried = situation.WithBoard(situation.Board.Fork());
            BoardState board = ApplyFunded(outcomes[0].Event, tried, situation.Board, faction, depth, built);
            if (board == null) return null;
            situation = tried.WithBoard(board).After(outcomes[0].Event);
        }
        return situation;
    }

    /// <summary>
    /// A play step: each candidate card is played onto its own fork and its steps are projected — all of
    /// them, since a recycled card is re-armed before it is played. Candidates that cannot be valued are
    /// skipped; null only when none can.
    /// </summary>
    private static GameSituation PlayBestCandidate(CardStep step, StepOption? previous, GameSituation situation,
                                                   Faction faction, int depth, List<StepOption> built)
    {
        if (depth >= MaxPlayDepth) return null;

        IReadOnlyList<int> candidates;
        try { candidates = step.PossiblePlays(new StepContext(situation, previous)); }
        catch (Exception) { return null; }
        if (candidates == null) return null;
        if (candidates.Count == 0) return situation;

        GameSituation best = null;
        double bestValue = double.NegativeInfinity;
        double before = Value(situation.Board, faction);
        foreach (int candidate in candidates)
        {
            GameSituation tried = PlayCard(candidate, situation.WithBoard(situation.Board.Fork()), faction, depth + 1, built);
            if (tried == null) continue;
            ChargeDeckTempo(candidate, situation.Board, tried.Board, faction, before);

            double value = Value(tried.Board, faction);
            if (value > bestValue) { bestValue = value; best = tried; }
        }
        return best;
    }

    /// <summary>
    /// For <c>bot_deck_tempo=all|none|AXIS|ALLIES</c> (on for Hard seats): a card played straight out of its deck
    /// (Reallocate Resources) only brings forward a play a copy of it would make anyway: at once with a copy in hand, else
    /// when one is drawn, about (deck + 1) ÷ (copies + 1) turns away. The gain past that wait is charged on
    /// <paramref name="after"/>: <c>gain × max(0, 1 − wait ÷ rounds left)</c>, so the fetch is worth the turns it saves.
    /// </summary>
    private static void ChargeDeckTempo(int cardId, BoardState before, BoardState after, Faction faction, double valueBefore)
    {
        if (!BotSides.Includes("bot_deck_tempo", "none", faction)) return;
        CardState card = CardState.ForId(cardId);
        if (card == null) return;
        // The gain is the valuer's: only a play by its own team is a loan against its own deck.
        if (StaticGameData.FactionTeamForFaction(card.Faction) != StaticGameData.FactionTeamForFaction(faction)) return;
        FactionRecord owner = before.ForFaction(card.Faction);
        if (!owner.Deck.Contains(cardId)) return;

        double gain = Value(after, faction) - valueBefore;
        if (gain <= 0) return;
        bool inHand = owner.Hand.Any(id => CardState.ForId(id)?.CardName == card.CardName);
        int copies = owner.Deck.Count(id => CardState.ForId(id)?.CardName == card.CardName);
        double wait = inHand ? 0 : (owner.Deck.Count + 1.0) / (copies + 1);
        double share = Math.Max(0, 1 - wait / Horizon);
        double charge = gain * share;
        if (charge <= 0) return;

        after.ForFaction(card.Faction).ProjectedCharge += charge;
        if (CliArgs.Verbose)
            DebugUtilities.PrintAi($"DECKTEMPO {card.CardName} ({card.Faction}) gain={gain:0.##} deck={owner.Deck.Count} copies={copies} " +
                                     $"hand={inHand} wait={wait:0.#} share={share:0.##} charge={charge:0.##}");
    }

    /// <summary>
    /// What <paramref name="cardId"/> could do if played now, for <see cref="BotDanger"/>: each outcome of its first step that
    /// lists any is handed to <paramref name="each"/> (the events are freed afterwards); a step playing another card returns
    /// its candidates instead. Prices are paid first, as in <see cref="PlaySteps"/>.
    /// </summary>
    internal static List<int> FirstOutcomes(int cardId, Faction faction, Action<ChangeEvent> each)
    {
        CardState state = CardState.ForId(cardId);
        if (state?.CardLogic is not { } card) return new List<int>();
        List<StepOption> built = new();
        try
        {
            GameSituation situation = Start();
            if (card.IsStatus && situation.Board.ForFaction(state.Faction).Hand.Contains(cardId))
                situation = PlayCard(cardId, situation, faction, 0, built, steps: false);
            foreach (CardStep step in situation == null ? Enumerable.Empty<CardStep>() : Unfinished(card, situation).ToList())
            {
                situation = PayPrices(step, situation, faction, 0, built);
                if (situation == null) break;
                if (step.Kind == StepKind.Effect || step.Kind == StepKind.Block) continue;
                if (step.Kind == StepKind.PlayCard) return step.PossiblePlays(new StepContext(situation, null))?.ToList() ?? new List<int>();

                IReadOnlyList<StepOption> outcomes = step.PossibleOutcomes(new StepContext(situation, null));
                if (outcomes == null) break;
                built.AddRange(outcomes);
                if (outcomes.Count == 0) continue;
                foreach (StepOption outcome in outcomes)
                    if (outcome.Event != null) each(outcome.Event);
                break;
            }
        }
        catch (Exception) { /* a card whose steps cannot be listed has no purpose by its outcomes */ }
        finally { StepChoice.Release(built); }
        return new List<int>();
    }

    /// <summary>The card leaves its pile onto <paramref name="situation"/>'s board, then its steps are projected.</summary>
    private static GameSituation PlayCard(int cardId, GameSituation situation, Faction faction, int depth, List<StepOption> built,
                                          bool steps = true)
    {
        CardLogic logic = CardState.ForId(cardId)?.CardLogic;
        if (logic == null) return null;

        PlayCardChangeEvent play = new(cardId) { IsTrigger = false };
        built.Add(new StepOption(null, play));
        if (!situation.Board.Apply(play, situation, cardTags: false)) return null;

        return steps ? PlaySteps(logic.CardSteps, situation.After(play), faction, depth, built) : situation.After(play);
    }
}
