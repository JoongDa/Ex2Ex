namespace GameHelper.Plugin;

using System;
using System.Diagnostics;
using System.Threading;
using ImGuiNET;

// Render-thread measurements. Only the shared memory reader can run on worker threads.
internal static class DataPerformance
{
    internal enum Metric { Backpack, Stash, Merchant, Ritual, Hovered, Item, TrialRooms, AtlasStats, Recipes, Hiveblood, Spoils }
    private sealed class Counter
    {
        internal long Calls, Hits, Ticks, Bytes;
        internal string Row = "";
    }

    private static readonly Counter[] Counters = Array.ConvertAll(Enum.GetValues<Metric>(), _ => new Counter());
    private static long reads, lastSample, readsPerSecond;
    private static bool enabled = true;
    internal static bool Enabled => enabled;
    internal static void CountRead()
    {
        if (Core.GHSettings.ShowMemoryDiagnostics) Interlocked.Increment(ref reads);
    }

    internal readonly struct Sample : IDisposable
    {
        private readonly Counter? counter;
        private readonly long start, allocated;
        internal Sample(Metric metric)
        {
            if (!Core.GHSettings.ShowMemoryDiagnostics) return;
            counter = Counters[(int)metric];
            counter.Calls++;
            start = Stopwatch.GetTimestamp();
            allocated = GC.GetAllocatedBytesForCurrentThread();
        }

        internal void Hit()
        {
            if (counter != null) counter.Hits++;
        }

        public void Dispose()
        {
            if (counter == null) return;
            counter.Ticks += Stopwatch.GetTimestamp() - start;
            counter.Bytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
        }
    }

    internal static void Draw()
    {
        bool reset = ImGui.Checkbox("Reuse data across frames", ref enabled);
        long now = Environment.TickCount64;
        double seconds = (now - lastSample) / 1000d;
        if (reset || seconds >= 1 || lastSample == 0)
        {
            bool valid = !reset && lastSample != 0 && seconds is >= 1 and < 3;
            lastSample = now;
            long count = Interlocked.Exchange(ref reads, 0);
            readsPerSecond = valid ? (long)(count / seconds) : 0;
            for (int i = 0; i < Counters.Length; i++)
            {
                var c = Counters[i];
                c.Row = !valid || c.Calls == 0 ? "" :
                    $"{(Metric)i,-12} {c.Calls / seconds,7:F1} {(c.Calls - c.Hits) / seconds,7:F1} " +
                    $"{100d * c.Hits / c.Calls,5:F1}% {1000d * c.Ticks / Stopwatch.Frequency / c.Calls,8:F3} {c.Bytes / 1024d / seconds,9:F1}";
                c.Calls = c.Hits = c.Ticks = c.Bytes = 0;
            }
        }

        ImGui.Text($"Core memory read attempts/s: {readsPerSecond}");
        ImGui.TextUnformatted("Data          Calls/s Miss/s   Hit %  ms/call    KiB/s");
        foreach (var c in Counters)
            if (c.Row.Length > 0) ImGui.TextUnformatted(c.Row);
        ImGui.TextDisabled("Inclusive timings and allocations. Nested rows overlap.");
        ImGui.Separator();
    }
}
