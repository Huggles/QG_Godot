using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

/// <summary>
/// What the bot's imagining costs: forks, event mutations and tag recalculations on forks, leaf
/// valuations, freed projection events, and whole decisions by prompt kind. <c>bot_perf=true</c>
/// turns it on; off, every hook is one bool read. Measures, never changes a pick: the numbers that
/// size a search budget (ISMCTS Phase 0). Emitted after <c>sim_perf</c>, as it is wall-clock too.
/// </summary>
public static class SearchProfile
{
    public static readonly bool On = CliArgs.GetBool("bot_perf");

    private static long _forks, _forkTicks;
    private static long _applies, _applyFails, _mutateTicks, _recalcTicks;
    private static long _values, _valueTicks;
    private static long _freed, _freeTicks;

    [ThreadStatic] private static int _valueDepth;

    private sealed class Bucket
    {
        public int Count;
        public long Ticks, MaxTicks, Forks, Applies, Values, Freed, Bytes;
    }

    private static readonly Dictionary<string, Bucket> Decisions = new();
    private static readonly object Gate = new();

    public static long Now() => On ? Stopwatch.GetTimestamp() : 0;

    public static void Forked(long start)
    {
        Interlocked.Increment(ref _forks);
        Interlocked.Add(ref _forkTicks, Stopwatch.GetTimestamp() - start);
    }

    /// <summary>One fork Apply: its Mutate (ended at <paramref name="mutated"/>) and the recalculation after it.</summary>
    public static void Applied(long start, long mutated, bool ok)
    {
        Interlocked.Increment(ref _applies);
        if (!ok) { Interlocked.Increment(ref _applyFails); Interlocked.Add(ref _mutateTicks, mutated - start); return; }
        Interlocked.Add(ref _mutateTicks, mutated - start);
        Interlocked.Add(ref _recalcTicks, Stopwatch.GetTimestamp() - mutated);
    }

    /// <summary>Outermost valuations only: a valuation may price cards, which values boards again.</summary>
    public static long EnterValue() => On && _valueDepth++ == 0 ? Stopwatch.GetTimestamp() : 0;

    public static void ExitValue(long start)
    {
        if (!On) return;
        if (--_valueDepth != 0) return;
        Interlocked.Increment(ref _values);
        Interlocked.Add(ref _valueTicks, Stopwatch.GetTimestamp() - start);
    }

    public static void Freed(int count, long start)
    {
        Interlocked.Add(ref _freed, count);
        Interlocked.Add(ref _freeTicks, Stopwatch.GetTimestamp() - start);
    }

    /// <summary>A counter snapshot taken as a decision starts, so its own share can be told apart.</summary>
    public readonly record struct Mark(long Start, long Forks, long Applies, long Values, long Freed, long Bytes);

    public static Mark BeginDecision() => new(Stopwatch.GetTimestamp(), _forks, _applies, _values, _freed,
                                              GC.GetTotalAllocatedBytes(false));

    public static void EndDecision(string kind, Mark mark)
    {
        long ticks = Stopwatch.GetTimestamp() - mark.Start;
        lock (Gate)
        {
            if (!Decisions.TryGetValue(kind ?? "?", out Bucket b)) Decisions[kind ?? "?"] = b = new Bucket();
            b.Count++;
            b.Ticks += ticks;
            b.MaxTicks = Math.Max(b.MaxTicks, ticks);
            b.Forks += _forks - mark.Forks;
            b.Applies += _applies - mark.Applies;
            b.Values += _values - mark.Values;
            b.Freed += _freed - mark.Freed;
            b.Bytes += GC.GetTotalAllocatedBytes(false) - mark.Bytes;
        }
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static double Us(long ticks, long count) => count == 0 ? 0 : ticks * 1_000_000.0 / Stopwatch.Frequency / count;

    /// <summary>The whole game's totals, and one line per prompt kind, most expensive first.</summary>
    /// <summary>The process's peak working set: what a GC setting costs in memory.</summary>
    private static long PeakMb() => Process.GetCurrentProcess().PeakWorkingSet64 / 1048576;

    public static void Emit(CliRenderer renderer)
    {
        if (!On) return;
        long stepTicks = _forkTicks + _mutateTicks + _recalcTicks;
        double stepsPerSec = stepTicks == 0 ? 0 : _applies / (stepTicks / (double)Stopwatch.Frequency);
        renderer.Emit(new CliEvent("bot_perf")
            .Set("forks", _forks).Set("fork_us", Math.Round(Us(_forkTicks, _forks), 1))
            .Set("applies", _applies).Set("apply_fails", _applyFails)
            .Set("mutate_us", Math.Round(Us(_mutateTicks, _applies), 1))
            .Set("recalc_us", Math.Round(Us(_recalcTicks, _applies - _applyFails), 1))
            .Set("values", _values).Set("value_us", Math.Round(Us(_valueTicks, _values), 1))
            .Set("freed", _freed).Set("free_us", Math.Round(Us(_freeTicks, _freed), 2))
            .Set("gc", $"{GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}")
            .Set("gc_server", System.Runtime.GCSettings.IsServerGC).Set("peak_mb", PeakMb())
            .Text($"PERF forks {_forks} @ {Us(_forkTicks, _forks):0.0}us | applies {_applies} ({_applyFails} failed) " +
                  $"mutate {Us(_mutateTicks, _applies):0.0}us + recalc {Us(_recalcTicks, _applies - _applyFails):0.0}us | " +
                  $"values {_values} @ {Us(_valueTicks, _values):0.0}us | freed {_freed} @ {Us(_freeTicks, _freed):0.00}us | " +
                  $"~{stepsPerSec:0} fork+apply steps/s | gc0/1/2 {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} " +
                  $"{(System.Runtime.GCSettings.IsServerGC ? "server" : "workstation")} | peak {PeakMb()} MB"));

        lock (Gate)
            foreach ((string kind, Bucket b) in Decisions.OrderByDescending(kv => kv.Value.Ticks))
                renderer.Emit(new CliEvent("bot_perf_kind")
                    .Set("kind", kind).Set("count", b.Count)
                    .Set("total_ms", Math.Round(Ms(b.Ticks))).Set("mean_ms", Math.Round(Ms(b.Ticks) / b.Count, 1))
                    .Set("max_ms", Math.Round(Ms(b.MaxTicks), 1))
                    .Set("forks", b.Forks).Set("applies", b.Applies).Set("values", b.Values).Set("freed", b.Freed)
                    .Set("alloc_mb", Math.Round(b.Bytes / 1048576.0, 1))
                    .Text($"PERF {kind,-28} n={b.Count,5}  total {Ms(b.Ticks),8:0} ms  mean {Ms(b.Ticks) / b.Count,7:0.0}  " +
                          $"max {Ms(b.MaxTicks),7:0.0}  per prompt: forks {b.Forks / (double)b.Count,7:0.0}  " +
                          $"applies {b.Applies / (double)b.Count,7:0.0}  values {b.Values / (double)b.Count,7:0.0}  " +
                          $"alloc {b.Bytes / 1048576.0 / b.Count,6:0.00} MB"));
    }
}
