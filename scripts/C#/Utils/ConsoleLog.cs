using System;
using System.Collections.Generic;

/// <summary>
/// Bounded, thread-safe store of the lines the in-game debug console (~) shows. Any thread may Add; only the
/// console reads, on the main thread, by sequence number. Each line carries a channel ("AI" today) so other
/// logging can feed the same console later.
/// </summary>
public static class ConsoleLog
{
    public readonly record struct Line(long Seq, DateTime Time, string Channel, string Text);

    public const int Capacity = 5000;

    private static readonly object Gate = new();
    private static readonly Line[] Ring = new Line[Capacity];
    private static long _next;

    /// <summary>Off until a console exists to show the lines (never in headless or CLI runs).</summary>
    public static volatile bool Enabled;

    public static void Add(string channel, string text)
    {
        if (!Enabled || text == null) return;
        lock (Gate)
        {
            Ring[_next % Capacity] = new Line(_next, DateTime.Now, channel, text);
            _next++;
        }
    }

    /// <summary>Copy every line still held with Seq at or after <paramref name="from"/>; returns the Seq to ask for next.</summary>
    public static long ReadSince(long from, List<Line> into)
    {
        lock (Gate)
        {
            for (long seq = Math.Max(from, _next - Capacity); seq < _next; seq++) into.Add(Ring[seq % Capacity]);
            return _next;
        }
    }
}
