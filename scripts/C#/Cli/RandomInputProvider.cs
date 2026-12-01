using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Answers every <see cref="InputRequest"/> by picking uniformly at random from the options the
/// request itself offers. The driver behind <c>sim=true</c>: it plays a whole game with nobody
/// watching, so a run can be repeated thousands of times to gather balance statistics.
///
/// What is LEGAL lives entirely in <see cref="InputRequestSpec"/> — what may be chosen, how many, and
/// how this particular request expresses "I decline". That table already serves the CLI and the
/// tutorial, so a bot built on it cannot drift out of the rules or answer into the wrong Response*
/// bucket, and a 15th request subclass costs nothing here.
///
/// What is WISE lives in <see cref="BotRuleEngine"/> and its rules, and must never move into that
/// table. The CLI is a scripted human and has to be offered exactly what the game offers; the moment
/// a preference of this bot's is folded into InputRequestSpec, a .qgc script and the game disagree
/// about what is answerable.
///
/// This class keeps only the two decisions the rules are not allowed to make: how MANY options to
/// take, and whether the end-of-turn discard is worth taking at all (<see cref="IsOptionalCost"/> —
/// a statement about what the prompt is, not about which option is better). Everything else is a
/// rule, and every random draw is <see cref="Draw"/>.
///
/// Two properties are load-bearing and worth stating outright:
///
///  1. It NEVER touches <see cref="GameRandom"/>. The decision stream is a private Random seeded
///     from <c>decision_seed</c>, so <c>seed=42 decision_seed=1</c> and <c>seed=42 decision_seed=2</c>
///     deal the identical opening board and then diverge purely on choices. Drawing decisions from
///     GameRandom would advance the shared stream and silently change the deck order the run was
///     supposed to hold fixed — which would make the whole "one seed, many runs" premise false.
///     Keep this file free of any GameRandom reference.
///
///  2. <see cref="Resolve"/> returns a COMPLETED task by default. Headless durations are already 0
///     (GameSettings.GetDuration), so answering inline keeps the turn loop running inside the
///     current frame instead of parking it on a continuation. See <see cref="_yieldEvery"/> for the
///     one reason that is not unconditional.
/// </summary>
public sealed class RandomInputProvider : IInputProvider
{
    private readonly Random _rng;
    private readonly double _passChance;

    /// <summary>
    /// Probability of taking up an OPTIONAL discard (<see cref="IsOptionalCost"/>) rather than
    /// declining it. Default 0 — see that method for why declining is the right default.
    /// </summary>
    private readonly double _discardChance;

    /// <summary>
    /// The rules that veto and rank options; see <see cref="BotRuleEngine"/>. Never null — an empty
    /// rule set is an engine that abstains on every prompt, which is uniform random play.
    ///
    /// Built HERE rather than passed in fully formed because the engine needs this provider's
    /// <see cref="Draw"/> for its suppression rolls, and routing them through the same counted stream
    /// is what keeps <see cref="Draws"/> the whole truth about the decision RNG.
    /// </summary>
    private readonly BotRuleEngine _engine;

    /// <inheritdoc cref="_engine"/>
    public BotRuleEngine Engine => _engine;

    /// <summary>
    /// The engine for factions <see cref="_usesRules"/> excludes, running the registry defaults — or null
    /// when every faction plays <see cref="_engine"/>. Shares the same counted draw stream.
    /// </summary>
    private readonly BotRuleEngine _defaultEngine;

    /// <summary>Which factions play the configured rules; null means all of them. See <c>bot_rules_for</c>.</summary>
    private readonly Func<Faction, bool> _usesRules;

    private BotRuleEngine EngineFor(Faction faction)
        => _defaultEngine != null && _usesRules != null && !_usesRules(faction) ? _defaultEngine : _engine;

    /// <summary>
    /// Where a per-prompt trace goes under <c>verbose=true</c>, and null otherwise.
    ///
    /// Worth the field: the failure this catches is a bot that looks busy but is quietly passing on
    /// everything, which the result line alone cannot distinguish from a game in which there was
    /// nothing available to do. Silent by default — a full game is hundreds of prompts.
    /// </summary>
    private readonly CliRenderer _trace;

    /// <summary>
    /// Yield to the Godot synchronisation context every N prompts, unwinding the call stack.
    ///
    /// Needed because answering inline means a long stretch of the turn loop — step handler, card
    /// steps, ChangeEvent applies, the next prompt — runs as one synchronous chain with nothing to
    /// break it up, and a 120-turn game has no natural bottom. Yielding costs a frame and buys back
    /// stack depth. 0 disables it.
    /// </summary>
    private readonly int _yieldEvery;

    /// <summary>Prompts answered this run. Reported alongside the result as a sanity figure.</summary>
    public int Answered { get; private set; }

    /// <summary>
    /// Prompts that were passed — by the roll, for want of any legal option, or because every legal
    /// option was hollow and passing was free.
    /// </summary>
    public int Passed { get; private set; }

    /// <summary>
    /// Draws taken from <see cref="_rng"/> this run, reported on <c>game_result</c> beside
    /// <see cref="Answered"/>.
    ///
    /// Worth carrying because the decision stream is the one thing about a sim run that is supposed to
    /// be a pure function of <c>decision_seed</c>, and when a refactor breaks that the symptom is a
    /// whole game diverging with no clue where. Two runs of the same seed pair that disagree on this
    /// number disagree about how many CHOICES were made, which localises the change to a prompt count
    /// instead of a 400-line transcript diff.
    ///
    /// Every draw goes through <see cref="Draw()"/> / <see cref="Draw(int,int)"/> rather than being
    /// counted at its call site, so an _rng use added later cannot forget to count itself.
    /// </summary>
    public int Draws { get; private set; }

    /// <inheritdoc cref="Draws"/>
    private double Draw()
    {
        Draws++;
        return _rng.NextDouble();
    }

    /// <inheritdoc cref="Draws"/>
    private int Draw(int minInclusive, int maxExclusive)
    {
        Draws++;
        return _rng.Next(minInclusive, maxExclusive);
    }

    /// <summary>
    /// Supplies the profile for a faction, or null to run with no agent at all.
    ///
    /// A function rather than a single profile because the two surfaces instance this class differently:
    /// CliSimRunner installs ONE provider that answers for all six factions, while AiSeatRuntime builds
    /// one per seat. Keying on the asking faction is correct under both, and it lets a single sim run one
    /// faction on a different profile from the rest.
    /// </summary>
    private readonly Func<Faction, BotProfile> _profileFor;

    /// <summary>
    /// Profiles are immutable and a prompt asks for one every time, so they are resolved once per faction
    /// rather than rebuilt 500-1000 times a game.
    /// </summary>
    private readonly Dictionary<Faction, BotProfile> _profiles = new();

    /// <summary>Per-kind goal counters, or null when no agent is configured. See <see cref="BotGoalStats"/>.</summary>
    public BotGoalStats GoalStats { get; }

    /// <summary>Whether an agent is configured at all. False restores the pre-agent code path exactly.</summary>
    public bool HasAgent => _profileFor != null;

    /// <summary>Switches named by <c>bot_compare</c>: each decision is also scored with them off, and a changed pick is traced.</summary>
    private readonly string[] _compare = CliArgs.Get("bot_compare", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public RandomInputProvider(int decisionSeed, double passChance, double discardChance,
                               List<IBotRule> rules, Dictionary<string, BotRuleConfig> ruleConfig,
                               double tierWidth, int yieldEvery, CliRenderer trace,
                               Func<Faction, BotProfile> profileFor = null,
                               Dictionary<string, BotRuleConfig> defaultRuleConfig = null,
                               Func<Faction, bool> usesRules = null)
    {
        _rng = new Random(decisionSeed);
        _passChance = passChance;
        _discardChance = discardChance;
        _yieldEvery = yieldEvery;
        _trace = trace;
        _engine = new BotRuleEngine(rules, ruleConfig, Draw, tierWidth);
        _usesRules = usesRules;
        _defaultEngine = usesRules == null || defaultRuleConfig == null ? null : new BotRuleEngine(rules, defaultRuleConfig, Draw, tierWidth);
        _profileFor = profileFor;
        GoalStats = profileFor == null ? null : new BotGoalStats();
    }

    /// <summary>
    /// Build this faction's agenda for the prompt about to be answered, or null when no agent is
    /// configured.
    ///
    /// Rebuilt per prompt rather than cached across a turn: a card step can change the board in the
    /// middle of its own resolution, and an agenda held over would then describe a board that no longer
    /// exists. It is an O(countries + units) read against a GameStateCalculator sweep that is already far
    /// more expensive, so the freshness is close to free — see BoardAssessment.
    ///
    /// Cannot draw from <see cref="_rng"/>, directly or transitively. That is what keeps
    /// <see cref="Draws"/> identical to a run with no agent, which is the detector for exactly this
    /// mistake.
    /// </summary>
    private BotAgenda BuildAgenda(Faction faction)
    {
        if (_profileFor == null) return null;

        if (!_profiles.TryGetValue(faction, out BotProfile profile))
        {
            profile = _profileFor(faction) ?? BotProfile.Generic();
            _profiles[faction] = profile;
        }

        BotAgenda agenda = BotAgenda.Build(faction, profile);
        GoalStats.Record(agenda);
        return agenda;
    }


    public async Task Resolve(InputRequest request)
    {
        // card_audit_out: price every table card, then stop (CardAudit). The prompt is still answered: an unanswered play prompt spins.
        if (CardAudit.Wanted)
        {
            CardAudit.Run();
            CliSession.Instance.Quit(0);
        }
        Decision decision = OffThread ? await DecideAsync(request, preferInline: request.IsEmptyReactionWindow) : Decide(request);
        if (decision != null) Apply(request, decision);

        if (_yieldEvery > 0 && Answered % _yieldEvery == 0)
        await Task.Yield();
    }

    /// <summary>
    /// <c>bot_off_thread=true</c>: the sim decides every non-trivial prompt on a worker thread, the way
    /// an AI seat does (<see cref="AiSeatInputProvider"/>). Off by default, because it costs a frame
    /// per prompt; it exists so the threaded path can be checked against the inline one — the same
    /// seed pair must play the same game either way.
    /// </summary>
    private static readonly bool OffThread = CliArgs.GetBool("bot_off_thread");

    /// <summary>
    /// What the bot chose for one prompt, decided by <see cref="Decide"/> and not yet written into the
    /// request. Opaque outside this class: the only thing to do with one is hand it to
    /// <see cref="Apply"/>.
    /// </summary>
    public sealed class Decision
    {
        internal InputRequestSpec Spec;
        internal BotAgenda Agenda;
        internal BotAdvice Advice;
        internal BotRuleEngine Engine;
        internal List<ScoredOption> Without;

        /// <summary>The options to take, or null to pass.</summary>
        internal List<CliOption> Chosen;
    }

    /// <summary>
    /// Admits one decision at a time, process-wide. Deciding reads the live board and writes the
    /// valuer's static caches (<see cref="ProjectionValuer"/>, <see cref="DelayedCardValue"/>), none of
    /// which is thread-safe; on the main thread that was free, because nothing else runs while a
    /// synchronous decision does. Off it, two seats prompted at once (CardPlayRound asks every group in
    /// parallel) would otherwise share those caches from two threads.
    ///
    /// Released by whoever ran the decision — the worker itself when off-thread, never a continuation —
    /// so nothing waiting on the gate depends on the main thread being free.
    /// </summary>
    private static readonly SemaphoreSlim ThinkGate = new(1, 1);

    /// <summary>Whether a decision is running (or holds the gate) right now, on any thread.</summary>
    public static bool IsThinking => ThinkGate.CurrentCount == 0;

    /// <summary>
    /// <see cref="Decide"/> on a thread-pool thread, so a slow valuation (about a second on a big board)
    /// does not freeze the frame. The returned task resumes on the caller's context — the main thread
    /// under Godot — so <see cref="Apply"/>, which writes the request, never runs on the worker.
    ///
    /// <paramref name="preferInline"/>: decide on the calling thread when no other decision is running.
    /// For prompts with one obvious answer (an empty reaction window, dozens a turn) a hop to the pool
    /// and back would cost a frame each and buy nothing.
    ///
    /// The live board must not change until the task completes. While the host is waiting on this
    /// answer it does not; when the host stops waiting without it (a parallel prompt withdrawn because a
    /// team member played first), NetworkApi calls <see cref="Settle"/> before carrying on.
    ///
    /// Null when the host stopped waiting for this answer before the decision could start (see
    /// <see cref="Settle"/>); there is then nothing to apply.
    /// </summary>
    public async Task<Decision> DecideAsync(InputRequest request, bool preferInline)
    {
        if (preferInline && ThinkGate.Wait(0))
        {
            try { return Decide(request); }
            finally { ThinkGate.Release(); }
        }

        // Resumes on the main thread, which is what makes the check below and Settle's lookup agree:
        // both run there, so a decision either starts before the host clears the request (and is
        // found in InFlight) or sees it cleared and does not start.
        await ThinkGate.WaitAsync();
        if (NetworkApi.Instance is { } network && !network.IsAwaitingInput(request.Id))
        {
            ThinkGate.Release();
            return null;
        }

        Task<Decision> running = Task.Run(() =>
        {
            try { return Decide(request); }
            finally { ThinkGate.Release(); }
        });

        string id = request.Id;
        if (id != null) InFlight[id] = running;
        try { return await running; }
        finally { if (id != null) InFlight.TryRemove(id, out _); }
    }

    /// <summary>Off-thread decisions running now, by the <see cref="InputRequest.Id"/> they answer.</summary>
    private static readonly ConcurrentDictionary<string, Task> InFlight = new();

    /// <summary>
    /// Wait for the off-thread decision answering <paramref name="requestId"/>, if one is running. Called
    /// by the host when it stops waiting for that answer without receiving it: a parallel prompt
    /// withdrawn because another team member played first, a seat changing hands, a timeout. The game
    /// is about to move the board on, and must not while a worker is still reading it.
    ///
    /// Waits at most one decision (about a second on a big board); its answer is then sent and dropped
    /// as stale, exactly as a withdrawn human prompt's is. A decision that has not started yet never
    /// will: <see cref="DecideAsync"/> checks the request is still awaited first.
    /// </summary>
    public static async Task Settle(string requestId)
    {
        if (requestId == null || !InFlight.TryGetValue(requestId, out Task running)) return;
        try { await running; }
        catch { /* reported by the decision's own caller */ }
    }

    /// <summary>
    /// Choose an answer to <paramref name="request"/> without answering it. Reads the game and forks of
    /// it; writes nothing the game can see, and touches no node — which is what lets
    /// <see cref="DecideAsync"/> run it off the main thread.
    /// </summary>
    public Decision Decide(InputRequest request)
    {
        if (!SearchProfile.On) return DecideCore(request);
        SearchProfile.Mark mark = SearchProfile.BeginDecision();
        Decision decision = DecideCore(request);
        SearchProfile.EndDecision(decision.Spec.Kind, mark);
        return decision;
    }

    private Decision DecideCore(InputRequest request)
    {
        InputRequestSpec spec = InputRequestSpec.For(request);
        Answered++;

        // The persona's agenda may move on, once a turn, before its card play is weighed (BotPersonas).
        if (spec.Kind == "HandCardPlay") BotPersonas.Review(spec.Faction);
        BotAgenda agenda = BuildAgenda(spec.Faction);
        BotDecision decision = BotDecision.Build(spec, request, agenda);
        BotRuleEngine engine = EngineFor(spec.Faction);
        List<ScoredOption> without = _compare.Length > 0 && _trace != null ? ScoreWithoutCompared(spec, request, engine) : null;
        BotAdvice advice = engine.Consult(decision);

        // Narrowing happens BEFORE the pass decision, not after: whether anything worth doing is on
        // offer is an INPUT to that decision. An option set the rules emptied is how "everything I
        // could play here is pointless" reaches ShouldPass as the empty set it already knows to pass
        // on — and the engine has already refused to empty it where that would leave the prompt
        // unanswerable.
        List<ScoredOption> scored = engine.Survivors(decision, advice);
        if (advice.AnyVetoes)
        {
            spec.Options = new List<CliOption>(scored.Count);
            foreach (ScoredOption option in scored) spec.Options.Add(option.Option);
        }

        List<CliOption> chosen = ShouldPass(spec, request, advice) ? null : Choose(engine, spec, scored, advice);
        return new Decision { Spec = spec, Agenda = agenda, Advice = advice, Engine = engine, Without = without, Chosen = chosen };
    }

    /// <summary>Write a <see cref="Decide"/>d answer into <paramref name="request"/>. Main thread only.</summary>
    public void Apply(InputRequest request, Decision decision)
    {
        InputRequestSpec spec = decision.Spec;
        if (decision.Chosen == null)
        {
            spec.ApplyPass(request);
            Passed++;
            Trace(spec, null, decision.Advice, decision.Agenda);
        }
        else
        {
            spec.Apply(request, decision.Chosen);
            Trace(spec, decision.Chosen, decision.Advice, decision.Agenda);
            if (decision.Without != null) TraceDifference(spec, decision.Chosen, decision.Advice, decision.Without, decision.Engine);
        }
        LogSeatPick(spec, decision.Chosen, decision.Advice);
    }

    /// <summary>
    /// For a seat with no trace (an AI seat in a GUI game): one log line per card play with the hand, each option's score
    /// (every rule's, the search included) and the pick, so "why did the AI play that" can be read from godot.log.
    /// </summary>
    private void LogSeatPick(InputRequestSpec spec, List<CliOption> chosen, BotAdvice advice)
    {
        if (_trace != null) return;
        if (spec.Kind != "HandCardPlay")
        {
            LogSeatChoice(spec, chosen, advice);
            return;
        }
        FactionRecord piles = BoardState.Live.ForFaction(spec.Faction);
        HashSet<int> offered = spec.Options.Concat(advice.VetoedOptions().Select(v => v.Option)).Select(o => o.Id).ToHashSet();
        List<(string, string)> unplayable = CardState.ForIds(piles.Hand.Where(id => !offered.Contains(id)).ToList())
            .Select(c => (c.CardName, "not playable")).ToList();
        string picked = chosen == null ? "pass" : string.Join(", ", chosen.Select(c => c.Label));
        string purpose = BotPurposes.CarriedFor(spec.Faction) is { } choice ? $" | {choice.Summary}" : "";
        string persona = BotPersonas.Describe(spec.Faction) is { Length: > 0 } described ? $" | persona {described}" : "";
        DebugUtilities.PrintAi($"AI PICK {spec.Faction} round {GameFlow.Instance?.Round ?? 0}: played {picked} | " +
                               $"{advice.VetoCount} vetoed, deck {piles.Deck.Count}{purpose}{persona}" + ScoreLines(spec, advice, chosen, unplayable));
    }

    /// <summary>
    /// Any other choice by such a seat (a build space, a battle target, discards, a reaction played): the card asking,
    /// what was chosen and each option's score. A prompt with one option, or a reaction or optional discard passed, has
    /// nothing to explain.
    /// </summary>
    private static void LogSeatChoice(InputRequestSpec spec, List<CliOption> chosen, BotAdvice advice)
    {
        string note = BotPurposes.TakeTargetNote(spec.Faction) is { } narrowed ? $" | {narrowed}" : "";
        if (spec.Options.Count + advice.VetoCount <= 1 || (chosen == null && spec.Kind is "ActivateCard" or "HandCardsDiscard")) return;
        string origin = spec.OriginCardId >= 0 ? CardState.ForId(spec.OriginCardId)?.CardName ?? "?" : "-";
        string picked = chosen == null ? "pass" : string.Join(", ", chosen.Select(c => c.Label));
        DebugUtilities.PrintAi($"AI CHOICE {spec.Faction} round {GameFlow.Instance?.Round ?? 0} {spec.Kind} [{origin}]: chose {picked} | " +
                               $"{advice.VetoCount} vetoed{note}" + ScoreLines(spec, advice, chosen, null));
    }

    /// <summary>
    /// One indented line per option still offered, best first, the chosen marked "&gt;": its score on the decision's own 1-10
    /// scale (the best 10, the worst 1, all 10 when they tie), then its raw score in VP; for a searched card play, the search's
    /// value and its parts instead of the rules' scores. Then the options vetoed, not searched or in <paramref name="unscored"/>
    /// (hand cards not on offer), each with its reason.
    /// </summary>
    private static string ScoreLines(InputRequestSpec spec, BotAdvice advice, List<CliOption> chosen, List<(string Label, string Why)> unscored)
    {
        Dictionary<string, double> raw = advice.NonZeroScores();
        Dictionary<string, (double Total, string Detail)> search = advice.SearchValues;
        HashSet<string> picked = chosen?.Select(c => c.Label).ToHashSet() ?? new();
        List<string> labels = spec.Options.Select(o => o.Label).Distinct().ToList();
        List<(string Label, double Score, string Detail)> options = (search == null
                ? labels.Select(label => (label, raw.GetValueOrDefault(label), ""))
                : labels.Where(search.ContainsKey).Select(label => (label, search[label].Total, search[label].Detail)))
            .OrderByDescending(o => o.Item2).ToList();
        HashSet<string> shown = options.Select(o => o.Label).ToHashSet();
        unscored = advice.VetoedOptions().Where(v => shown.Add(v.Option.Label)).Select(v => (v.Option.Label, $"vetoed by {v.Why}"))
            .Concat(labels.Where(shown.Add).Select(label => (label, "not searched")))
            .Concat(unscored ?? new()).ToList();
        if (options.Count + unscored.Count == 0) return "";
        int width = options.Select(o => o.Label).Concat(unscored.Select(u => u.Label)).Max(label => label.Length);
        double low = options.Count > 0 ? options.Min(o => o.Score) : 0, high = options.Count > 0 ? options.Max(o => o.Score) : 0;
        IEnumerable<string> lines = options.Select(o =>
            $"  {(picked.Contains(o.Label) ? ">" : " ")} {o.Label.PadRight(width)}  {(high > low ? 1 + 9 * (o.Score - low) / (high - low) : 10),4:0.#}  ({o.Score:0.##}{o.Detail})");
        return "\n" + string.Join("\n", lines.Concat(unscored.Select(u => $"    {u.Label.PadRight(width)}     -  ({u.Why})")));
    }

    /// <summary>
    /// One line per decision. Reports the counts alongside the pick, because "passed" covers three
    /// different things — declined a real choice, had none to make, or had none left once the rules had
    /// spoken — and only the counts tell them apart.
    ///
    /// `offered` is the set the bot actually chose from and `vetoed` is what the rules removed, so the
    /// two together reconstruct what the game put on the table. `hollow` is kept as its own field, even
    /// though it is now just no_hollow's share of `vetoed`, so a script written against the pre-engine
    /// trace still reads.
    /// </summary>
    private void Trace(InputRequestSpec spec, List<CliOption> chosen, BotAdvice advice, BotAgenda agenda)
    {
        if (_trace == null) return;

        int vetoed = advice.VetoCount;

        string picked = chosen == null
            ? (spec.Options.Count > 0 ? "pass"
             : vetoed > 0 ? "pass (all vetoed)"
             : "pass (nothing offered)")
            : string.Join(", ", chosen.Select(c => c.Label));

        CliEvent e = new CliEvent("bot_answer")
            .Set("kind", spec.Kind)
            .Set("faction", spec.Faction.ToString())
            .Set("offered", spec.Options.Count)
            .Set("hollow", advice.VetoesBy("no_hollow"))
            .Set("vetoed", vetoed)
            .Set("chosen", chosen?.Select(c => c.Label).ToList());
        if (spec.Kind == "HandCardPlay")
        {
            FactionRecord piles = BoardState.Live.ForFaction(spec.Faction);
            e.Set("round", GameFlow.Instance?.Round ?? 0).Set("hand", piles.Hand.Count).Set("deck", piles.Deck.Count);
        }

        // Conditional, so an ordinary line stays readable: on most prompts the rules have nothing to
        // say, and a run is hundreds of prompts long.
        // Who is asking, and what for. Present only on prompts a card step raised, and the card NAME
        // rather than its id because the point of this field is to be read: it is what turns "some
        // SelectCountry prompt is unclassified" into a worklist of cards to annotate.
        if (spec.OriginCardId >= 0)
        {
            e.Set("origin_card", CardState.ForId(spec.OriginCardId)?.CardName ?? $"card#{spec.OriginCardId}");
            e.Set("step_kind", spec.OriginStepKind.ToString());
        }

        // The agenda is the whole output of the agent layer right now — nothing acts on it — so the
        // trace is the only place its correctness is observable. Emitted as one flat string rather than
        // structured fields because it is read by eye against the board, and because it has to stay
        // byte-stable for a given (seed, decision_seed) to be diffable between runs.
        if (agenda != null)
        {
            e.Set("agenda", agenda.Headline);
            if (agenda.Top is { } top) e.Set("goal", top.Kind.ToString());
        }

        if (vetoed > 0) e.Set("by", advice.RulesThatVetoed.ToList());
        if (advice.AnyScores) e.Set("scored", advice.NonZeroScores());
        if (advice.UnvaluedLabels() is { Count: > 0 } unvalued) e.Set("unvalued", unvalued);
        if (advice.Floored) e.Set("floor", true);
        if (advice.PassBy != null) e.Set("pass_by", advice.PassBy);

        string flags = (advice.Floored ? " FLOOR" : "")
                     + (advice.PassBy != null ? $" pass_by={advice.PassBy}" : "");

        string origin = spec.OriginCardId >= 0
            ? $" [{CardState.ForId(spec.OriginCardId)?.CardName ?? "?"}/{spec.OriginStepKind}]"
            : "";

        _trace.Emit(e.Text($"BOT {spec.Kind,-26} {spec.Faction,-15} " +
                           $"offered={spec.Options.Count,-3} vetoed={vetoed,-3} <- {picked}{flags}{origin}"));

        // Its own line, indented under the decision it belongs to: the headline carries the board read
        // AND the top goals, which does not fit the single-line BOT format without making the common
        // case unreadable.
        if (agenda != null) _trace.Emit(new CliEvent("bot_agenda")
            .Set("faction", spec.Faction.ToString())
            .Set("goals", agenda.Goals.Count)
            .Text($"    AGENDA {agenda.Headline}"));
    }

    /// <summary>The same prompt scored with the <c>bot_compare</c> switches forced off. Never draws from the decision stream.</summary>
    private List<ScoredOption> ScoreWithoutCompared(InputRequestSpec spec, InputRequest request, BotRuleEngine engine)
    {
        bool?[] was = _compare.Select(name => BotSides.ForcedValue(name, spec.Faction)).ToArray();
        foreach (string name in _compare) BotSides.Force(name, spec.Faction, false);
        ProjectionValuer.ForgetCaches();
        try
        {
            BotDecision shadow = BotDecision.Build(spec, request);
            return engine.Survivors(shadow, engine.Consult(shadow));
        }
        finally
        {
            for (int i = 0; i < _compare.Length; i++) BotSides.Restore(_compare[i], spec.Faction, was[i]);
            ProjectionValuer.ForgetCaches();
        }
    }

    /// <summary>Trace a pick that the switches changed: what was chosen, what would have been, and both score sets.</summary>
    private void TraceDifference(InputRequestSpec spec, List<CliOption> chosen, BotAdvice advice, List<ScoredOption> without,
                                 BotRuleEngine engine)
    {
        List<CliOption> wouldHave = engine.Tiers(without).FirstOrDefault() ?? new List<CliOption>();
        if (chosen.All(c => wouldHave.Any(w => w.Kind == c.Kind && w.Id == c.Id))) return;

        Dictionary<string, double> before = without.Where(s => s.Score != 0).GroupBy(s => s.Option.Label)
            .ToDictionary(g => g.Key, g => Math.Round(g.Max(s => s.Score), 2));
        Dictionary<string, double> after = advice.NonZeroScores().ToDictionary(p => p.Key, p => Math.Round(p.Value, 2));
        string origin = spec.OriginCardId >= 0 ? CardState.ForId(spec.OriginCardId)?.CardName ?? "?" : "-";
        _trace.Emit(new CliEvent("bot_diff")
            .Set("kind", spec.Kind).Set("faction", spec.Faction.ToString()).Set("round", GameFlow.Instance?.Round ?? 0)
            .Set("origin_card", origin)
            .Set("chosen", chosen.Select(c => c.Label).ToList()).Set("would_have", wouldHave.Select(c => c.Label).ToList())
            .Set("scores_now", after).Set("scores_before", before)
            .Text($"DIFF {spec.Kind} {spec.Faction} [{origin}] now={string.Join(", ", chosen.Select(c => c.Label))} " +
                  $"before={string.Join(" | ", wouldHave.Select(c => c.Label))}"));
    }

    /// <summary>
    /// An empty option list is not a policy decision — an always-ask reaction window offers nothing
    /// and passing is the only legal answer, so that check comes before the roll. ReorderCards is
    /// the other exception: its "pass" echoes the original order, which is a real (and boring)
    /// choice rather than a decline, so let <see cref="Choose"/> shuffle instead.
    ///
    /// The two rule hooks sit AFTER those three structural returns, deliberately: no rule may make a
    /// mandatory prompt pass or a reorder prompt skip, however strongly it feels. A refusal beats a
    /// force because wrongly forcing a pass is silent passivity — the failure this bot exists to avoid
    /// — while wrongly refusing one is a bad play that shows up in the statistics.
    /// </summary>
    private bool ShouldPass(InputRequestSpec spec, InputRequest request, BotAdvice advice)
    {
        if (spec.Options.Count == 0) return true;
        if (!spec.CanPass) return false;
        if (spec.Pass == PassMode.EchoTargets) return false;
        if (advice.RefusesPass) return false;
        if (advice.ForcesPass) return true;
        if (IsOptionalCost(request)) return Draw() >= _discardChance;
        return _passChance > 0 && Draw() < _passChance;
    }

    /// <summary>
    /// The end-of-turn discard: an offer to throw cards away rather than to do something with them.
    /// Its `MinSelections` is 0 because zero is the ordinary answer.
    ///
    /// It needs its own rule because "never pass when there is something to choose" is a statement
    /// about taking ACTIONS, and this is not an action — it is a cost. Treating it as an opportunity
    /// makes the bot discard a random slice of its hand every single turn, and the hand never
    /// recovers: measured over a full 20-round game that left factions with nothing playable on
    /// roughly half their turns, suppressing card plays far more than any rules interaction did. A
    /// statistics run built on that would be measuring the bot, not the game.
    ///
    /// Kept here as a private predicate rather than moved into the rule registry, unlike the hollow
    /// filter. It is not a statement about OPTIONS — it is a statement about what the prompt IS — and
    /// it only ever feeds the pass decision, so expressing it as a rule would mean either giving rules
    /// a third power or re-deriving bot_discard as a probabilistic ForcePass, which the no-randomness-
    /// in-rules invariant forbids. Rules can still SCORE this prompt's options, which composes with
    /// bot_discard instead of replacing it, and that is the useful half.
    ///
    /// Deliberately NOT <see cref="InputRequest.CardsRequestHandler"/>, which shares this row in
    /// InputRequestSpec and inherits its "Select cards to discard" title but is not necessarily a
    /// discard: it is a generic optional pick from an arbitrary card list.
    ///
    /// The mandatory discards are unaffected — <see cref="InputRequest.ForceDiscardHandCardsRequestHandler"/>
    /// reports <see cref="PassMode.NotAllowed"/> and never reaches here.
    /// </summary>
    private static bool IsOptionalCost(InputRequest request)
        => request is InputRequest.HandCardsDiscardRequestHandler;

    /// <summary>
    /// Pick a legal number of distinct options, uniformly among the ones the rules ranked highest.
    ///
    /// The lower bound is <c>max(MinSelections, 1)</c>: having already decided not to pass, choosing
    /// zero would be a pass by another route, and for the prompts whose MinSelections is 0 (playing a
    /// card, activating one) that is exactly the passivity this bot exists to avoid.
    ///
    /// HOW MANY to take is drawn first, from the same distribution and the same single draw as before
    /// this method learned about rules — that is the sampler's business, and rules steer only WHICH.
    /// The unscored path below is then byte-for-byte the original: an early return rather than a
    /// single-tier special case, so the equivalence is visible instead of argued.
    /// </summary>
    private List<CliOption> Choose(BotRuleEngine engine, InputRequestSpec spec, List<ScoredOption> scored, BotAdvice advice)
    {
        int max = Math.Min(spec.MaxSelections, spec.Options.Count);
        int min = Math.Min(Math.Max(spec.MinSelections, 1), max);
        int count = min == max ? min : Draw(min, max + 1);

        if (!advice.AnyScores) return PartialShuffle(new List<CliOption>(spec.Options), count);

        // Fill from the best tier down. A prompt taking more options than the top tier holds spills
        // into the next one, which is the right reading of a multi-select: take everything you prefer,
        // then make up the number at random from what is left.
        List<CliOption> picked = new(count);
        foreach (List<CliOption> tier in engine.Tiers(scored))
        {
            if (picked.Count >= count) break;
            picked.AddRange(PartialShuffle(tier, Math.Min(count - picked.Count, tier.Count)));
        }
        return picked;
    }

    /// <summary>
    /// Fisher-Yates over the list, returning the first <paramref name="count"/>.
    ///
    /// A partial shuffle rather than repeated rejection sampling so that ReorderCards — which takes
    /// every option — gets a genuinely uniform permutation from the same code path as a one-of-N pick.
    /// Mutates the list it is given, so pass a copy of anything you still need in its original order.
    /// </summary>
    private List<CliOption> PartialShuffle(List<CliOption> pool, int count)
    {
        for (int i = 0; i < count; i++)
        {
            int j = Draw(i, pool.Count);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }
        return pool.Take(count).ToList();
    }
}
