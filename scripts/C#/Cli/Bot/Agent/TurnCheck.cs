using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

/// <summary>
/// A debug check that <see cref="TurnSimulator"/> plays each automatic step as the live game does. With
/// <c>turn_check=true</c>, the host forks the board as each Supply, Victory, Discard, Draw and end-of-turn
/// step starts, records the events the live step applies, and when the next step starts plays the same
/// step on the fork (with the live Discard step's cards) and compares a full <see cref="BoardState.Digest"/>.
///
/// A step whose live events differ from the simulated ones is DIVERGED, not a mismatch: a reaction card or
/// a step mutator acted in it, which the simulator does not play. TURNCHECK_MISMATCH means the same events
/// left different boards. Off by default and free when off; the counts print as TURNCHECK_PROGRESS.
/// </summary>
public static class TurnCheck
{
    private static readonly bool Enabled = CliArgs.GetBool("turn_check");

    private static readonly HashSet<TurnStep> Checked = [TurnStep.SUPPLY, TurnStep.VICTORY_POINT, TurnStep.DISCARD, TurnStep.DRAW, TurnStep.END];

    private sealed class Window
    {
        public TurnStep Step;
        public Faction Faction;
        public BoardState Start;
        public readonly List<ChangeEvent> Live = new();
        /// <summary>The live situation the live board's tags were last derived in: the fork's are derived in it too.</summary>
        public GameSituation Situation;
    }

    private static Window _open;
    public static int Matched { get; private set; }
    public static int Mismatched { get; private set; }
    public static int Diverged { get; private set; }

    /// <summary>A step is starting on the host: settle the one before it, and open this one if it is checked.</summary>
    public static void OnStep(TurnStep step, Faction faction)
    {
        if (!Enabled || MultiplayerSession.Instance?.Multiplayer.IsServer() != true) return;
        Close(null);
        if (Checked.Contains(step))
            _open = new Window { Step = step, Faction = faction, Start = BoardState.Live.Fork(copyAllSteps: true), Situation = GameSituation.Live };
    }

    /// <summary>A live ChangeEvent has applied and been recalculated: part of the open step, if there is one.</summary>
    public static void Observe(ChangeEvent change)
    {
        if (_open != null) _open.Live.Add(change);
    }

    /// <summary>
    /// The live board's tags were just derived in <paramref name="situation"/>: a reaction window derives them
    /// with its trigger, after the event's own pass, so the fork must be derived in the last one, not the event's.
    /// </summary>
    public static void LiveRecalculated(GameSituation situation)
    {
        if (_open != null) _open.Situation = situation;
    }

    /// <summary>The game ended at the close of a turn: the open end-of-turn step must have predicted it, for the same reason.</summary>
    public static void OnGameEnd(string reason)
    {
        if (!Enabled) return;
        Close(reason);
        GD.Print($"TURNCHECK_DONE {Matched} matched, {Mismatched} mismatched, {Diverged} diverged");
    }

    private static void Close(string liveEnd)
    {
        Window window = _open;
        _open = null;
        if (window == null) return;

        List<StepOption> built = new();
        try { Compare(window, liveEnd, built); }
        catch (Exception e) { Report(window, $"the simulator threw {e.GetType().Name}: {e.Message}"); }
        finally { StepChoice.Release(built); }

        if ((Matched + Mismatched + Diverged) % 250 == 0)
            GD.Print($"TURNCHECK_PROGRESS {Matched} matched, {Mismatched} mismatched, {Diverged} diverged");
    }

    private static void Compare(Window window, string liveEnd, List<StepOption> built)
    {
        BoardState fork = window.Start;
        if (window.Step == TurnStep.END)
        {
            string simEnd = TurnSimulator.GameEndReason(fork);
            if (simEnd != liveEnd) { Report(window, $"game end: live `{liveEnd ?? "none"}` sim `{simEnd ?? "none"}`"); return; }
            if (liveEnd != null) { Matched++; return; }
        }

        // The live players' choices: the cards discarded, those a step mutator placed (Rosie the Riveter), and
        // where each stranded Air Force went.
        TurnSimulator.StepChoices choices = new(
            window.Live.OfType<DiscardHandCardsChangeEvent>().Where(d => d.IsDiscardStep).SelectMany(d => d.CardIds).ToList(),
            window.Live.OfType<RecycleCardChangeEvent>().Select(r => r.CardId).ToList(),
            window.Live.OfType<MoveAirForceChangeEvent>().Where(m => m.Reason == AirForceMoveReason.REPOSITION).Select(m => m.ToCountryId).ToList());
        List<ChangeEvent> simulated = new();
        if (!TurnSimulator.RunStep(fork, window.Step, window.Faction, choices, built, simulated))
        {
            Report(window, $"the fork refused the step after {Names(simulated)}");
            return;
        }

        string live = Names(window.Live), sim = Names(simulated);
        if (live != sim)
        {
            Diverged++;
            GD.Print($"TURNCHECK_DIVERGED {window.Step} {window.Faction} turn {window.Start.GameTurn}: live [{live}] sim [{sim}]");
            return;
        }

        GameStateCalculator.CalculateAll(RecalcScope.All, window.Situation.WithBoard(fork));
        List<string> liveDigest = BoardState.Live.Digest(), forkDigest = fork.Digest();
        for (int i = 0; i < Math.Max(liveDigest.Count, forkDigest.Count); i++)
        {
            string l = i < liveDigest.Count ? liveDigest[i] : "<none>";
            string f = i < forkDigest.Count ? forkDigest[i] : "<none>";
            if (l == f) continue;
            Report(window, $"live `{l}` fork `{f}`{StepCard(l)} after [{live}]");
            return;
        }
        Matched++;
    }

    /// <summary>For a step line of the digest, the card the step belongs to: what a reader needs to find its condition.</summary>
    private static string StepCard(string line)
    {
        if (!line.StartsWith('S') || !int.TryParse(line[1..].Split(' ')[0], out int id)) return "";
        return GameSession.Current.GameState.CardStepsById.TryGetValue(id, out CardStep step)
            ? $" ({step.CardLogic.CardState.CardName}, {step.GetType().Name})" : "";
    }

    private static string Names(IEnumerable<ChangeEvent> events) => string.Join(", ", events.Select(e => e.ScriptName));

    private static void Report(Window window, string detail)
    {
        Mismatched++;
        GD.Print($"TURNCHECK_MISMATCH {window.Step} {window.Faction} turn {window.Start.GameTurn}: {detail}");
    }
}
