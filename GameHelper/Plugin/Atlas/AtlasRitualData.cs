#nullable disable
namespace GameHelper.Plugin
{
    using GameHelper;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.RemoteObjects.UiElement;
    using GameHelper.Utils;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Drawing;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using System.Text;

    public sealed class AtlasRitualData
    {
        private readonly IntPtr panel;
        private readonly int maxNodes;
        private List<StdTuple2D<int>> committed, pending;
        private Dictionary<int, int> stats;
        private Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> candidates;
        private int? picks;
        private uint? lineId;

        public AtlasRitualData(int nodeCount)
        {
            panel = Core.States.InGameStateObject.GameUi.Atlas.Address;
            maxNodes = Math.Clamp(nodeCount, 64, 30000);
            Active = panel != IntPtr.Zero && Read<byte>(panel + PanelLineModeOffset) != 0;
        }

        public bool Active { get; }
        public uint LineId => lineId ??= Read<uint>(panel + PanelLineIdOffset);
        public IReadOnlyList<StdTuple2D<int>> Committed => committed ??= ReadGridVector(panel + PanelCommittedVecOffset);
        public IReadOnlyList<StdTuple2D<int>> Pending => pending ??= ReadGridVector(panel + PanelPendingVecOffset, maxNodes);
        public IReadOnlyDictionary<int, int> Stats => stats ??= ReadRitualStats(panel, LineId);
        public int AdditionalMaps => Stats.GetValueOrDefault(0x6689);
        public int SecondModChance => Stats.GetValueOrDefault(0x668A);
        public IReadOnlyDictionary<StdTuple2D<int>, List<StdTuple2D<int>>> GetCandidates(StdTuple2D<int>? frontier = null) =>
            candidates ??= ReadCandidateTable(panel, frontier ?? (Committed.Count > 0 ? Committed[^1] : null));

        public bool TryGetPicks(out int remaining)
        {
            remaining = picks ??= TryReadRitualPickCounter(out var value) ? value : 0;
            return remaining > 0;
        }

        private static T Read<T>(IntPtr address) where T : unmanaged =>
            address == IntPtr.Zero ? default : Core.Process.Handle.ReadMemory<T>(address);

        // Ritual-line offsets and the prediction model below were reverse-engineered by yokkenUA
        // for the Atlas plugin (dfb52db and follow-up commits), using live-memory observations and
        // Ghidra analysis of AtlasPanel_ritualLineToggleNode / ritualLineNextCandidates. The notes
        // are retained here because the relationships between these fields matter as much as their
        // current numeric offsets.
        private const uint IsVisibleMask = 0x800;

        // Ritual state lives on the atlas node-list container: line mode is page mode 6, line id
        // is TinyMT seed word 0, and the two vectors contain clicked-but-pending and committed
        // atlas grid coordinates respectively.
        private const int PanelLineModeOffset = 0x6D7;
        // Current client: ritualLineToggleNode loads this into the reward-roll seed argument.
        private const int PanelLineIdOffset = 0x6E0;
        private const int PanelPendingVecOffset = 0x6E8;
        private const int PanelCommittedVecOffset = 0x700;

        // The game binary-searches this precomputed candidate table. Each 0x44-byte entry is
        // 17 int32 values: node (x,y), followed by five (x,y,extra) candidate triples. candIdx is
        // the candidate's lexicographic rank after (0,0) sentinels and committed nodes are removed.
        private const int PanelCandTableBeginOffset = 0x630;
        private const int PanelCandTableEndOffset = 0x638;
        private const int CandTableEntryStride = 0x44;
        private const int CandTableMaxCandidates = 5;
        // Reads a vector of atlas grids as (x,y) int pairs. Committed/candidate chains are tiny;
        // the pre-start selectable set can contain a sizeable fraction of the atlas.
        private static List<StdTuple2D<int>> ReadGridVector(IntPtr vecAddr, int maxEntries = 64)
        {
            var result = new List<StdTuple2D<int>>();
            var vec = Read<StdVector>(vecAddr);
            if (vec.First == IntPtr.Zero || vec.Last == IntPtr.Zero)
                return result;
            long bytes = vec.Last.ToInt64() - vec.First.ToInt64();
            if (bytes <= 0 || bytes % 8 != 0 || bytes > 8L * maxEntries)
                return result;
            int n = (int)(bytes / 8);
            for (int i = 0; i < n; i++)
                result.Add(Read<StdTuple2D<int>>(IntPtr.Add(vec.First, i * 8)));
            return result;
        }

        // Read the panel's precomputed next-candidate table into a map
        // node(x,y) -> its raw candidate list (up to 5, (0,0) sentinels dropped). The table is what
        // AtlasPanel_ritualLineNextCandidates looks up; the roll's candIdx is a node's rank among the
        // frontier's candidates. We read the whole span in one cross-process read and parse locally.
        // Cache: the neighbour table is static per atlas instance, so re-read only when its backing
        // vector changes (atlas reload). Keyed by the (begin, end) pointer pair — begin alone can
        // collide when the allocator reuses the base address for a different atlas's table.
        private static (long Process, IntPtr Panel) cacheContext;
        private static IntPtr candTableCacheBegin = IntPtr.Zero;
        private static IntPtr candTableCacheEnd = IntPtr.Zero;
        // Span already re-read once because a frontier lookup missed (see below) — a legit
        // dead-end frontier must not force a full re-read every frame.
        private static IntPtr candTableHealedBegin = IntPtr.Zero;
        private static IntPtr candTableHealedEnd = IntPtr.Zero;
        private static Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> candTableCache;

        private static Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>> ReadCandidateTable(
            IntPtr panel, StdTuple2D<int>? frontier = null)
        {
            var map = new Dictionary<StdTuple2D<int>, List<StdTuple2D<int>>>();
            if (panel == IntPtr.Zero)
                return map;
            var context = ((long)Core.Process.Pid, panel);
            if (context != cacheContext)
            {
                cacheContext = context;
                candTableCache = null;
                candTableHealedBegin = candTableHealedEnd = IntPtr.Zero;
            }
            var begin = Read<IntPtr>(IntPtr.Add(panel, PanelCandTableBeginOffset));
            var end = Read<IntPtr>(IntPtr.Add(panel, PanelCandTableEndOffset));
            if (begin == IntPtr.Zero || end == IntPtr.Zero)
                return map;
            if (begin == candTableCacheBegin && end == candTableCacheEnd && candTableCache != null)
            {
                // Self-heal a stale cache: the line's frontier node always belongs to its own
                // atlas's table, so a miss means the cache was filled from another atlas instance
                // (pointer reuse) or from a not-yet-populated load frame. Drop it and re-read —
                // at most once per table span.
                bool healedThisSpan = begin == candTableHealedBegin && end == candTableHealedEnd;
                if (frontier == null || healedThisSpan || candTableCache.ContainsKey(frontier.Value))
                    return candTableCache;
                candTableCache = null;
                candTableHealedBegin = begin;
                candTableHealedEnd = end;
            }
            long bytes = end.ToInt64() - begin.ToInt64();
            // The live table is ~4k nodes; allow up to 64k entries. Must be a whole number of entries.
            if (bytes <= 0 || bytes % CandTableEntryStride != 0 || bytes > CandTableEntryStride * 65536L)
                return map;
            int n = (int)(bytes / CandTableEntryStride);

            var buf = Core.Process.Handle.ReadMemoryArray<byte>(begin, (int)bytes);
            if (buf.Length != bytes)
                return map;

            bool anyCands = false;
            for (int e = 0; e < n; e++)
            {
                int o = e * CandTableEntryStride;
                int nx = BitConverter.ToInt32(buf, o + 0);
                int ny = BitConverter.ToInt32(buf, o + 4);
                var cands = new List<StdTuple2D<int>>(CandTableMaxCandidates);
                for (int c = 0; c < CandTableMaxCandidates; c++)
                {
                    int co = o + 8 + c * 12;      // ints [2..], 3 per candidate (x,y,extra)
                    int cx = BitConverter.ToInt32(buf, co + 0);
                    int cy = BitConverter.ToInt32(buf, co + 4);
                    if (cx == 0 && cy == 0)
                        continue;                 // empty slot sentinel
                    cands.Add(new StdTuple2D<int> { X = cx, Y = cy });
                }
                if (cands.Count > 0)
                    anyCands = true;
                map[new StdTuple2D<int> { X = nx, Y = ny }] = cands;
            }
            // On an atlas-load frame the vector can exist while its entries are still zero-filled —
            // every slot parses as the (0,0) sentinel. Never cache that: the begin/end pointers
            // won't change afterwards, so the garbage would stick until a GH restart.
            if (anyCands)
            {
                candTableCacheBegin = begin;
                candTableCacheEnd = end;
                candTableCache = map;
            }
            return map;
        }

        // Read the panel's active atlas stats (id -> value, value!=0 only). Chain from
        // ritualLineToggleNode: panel+X -> +0x1b0 -> +0x3D28 -> vector [+0x418 begin, +0x420 end],
        // stride 0x28 (10 int32): stat id @ +0x00, value @ +0x08. Gates the reservoir pool and gives
        // the line length (5 + map_ritual_rite_additional_maps, runtime stat id 0x6689).
        // The first hop is a UiElement field shifted from 0x320 to 0x308 in 0.5.5. Probe both
        // layouts and accept only a vector whose byte span is a whole number of 0x28 entries.
        private static readonly int[] RitualStatsBaseOffsets = { 0x310, 0x308, 0x320 };

        private static readonly FrameMemo<(long, string, IntPtr, uint), Dictionary<int, int>> StatCache = new(500);

        private static Dictionary<int, int> ReadRitualStats(IntPtr panel, uint line)
        {
            using var sample = new DataPerformance.Sample(DataPerformance.Metric.AtlasStats);
            var key = ((long)Core.Process.Pid, Core.States.InGameStateObject.CurrentAreaInstance.AreaHash, panel, line);
            var frame = ImGui.GetFrameCount();
            var now = Environment.TickCount64;
            if (DataPerformance.Enabled && StatCache.TryGet(key, frame, now, out var result))
            {
                sample.Hit();
                return result;
            }

            StatCache.Clear();
            foreach (var baseOffset in RitualStatsBaseOffsets)
            {
                var got = ReadRitualStatsAt(panel, baseOffset);
                if (got.Count == 0) continue;
                if (DataPerformance.Enabled) StatCache.Store(key, frame, now, got);
                return got;
            }

            return new Dictionary<int, int>();
        }
        private static Dictionary<int, int> ReadRitualStatsAt(IntPtr panel, int baseOffset)
        {
            var stats = new Dictionary<int, int>();
            var o1 = Read<IntPtr>(IntPtr.Add(panel, baseOffset));
            if (o1 == IntPtr.Zero) return stats;
            var o2 = Read<IntPtr>(IntPtr.Add(o1, 0x1b0));
            if (o2 == IntPtr.Zero) return stats;
            var holder = Read<IntPtr>(IntPtr.Add(o2, 0x3D28));
            if (holder == IntPtr.Zero) return stats;
            var begin = Read<IntPtr>(IntPtr.Add(holder, 0x418));
            var end = Read<IntPtr>(IntPtr.Add(holder, 0x420));
            if (begin == IntPtr.Zero || end == IntPtr.Zero) return stats;
            long bytes = end.ToInt64() - begin.ToInt64();
            if (bytes <= 0 || bytes % 0x28 != 0 || bytes > 0x28 * 8192L) return stats;
            int n = (int)(bytes / 0x28);
            var buf = Core.Process.Handle.ReadMemoryArray<byte>(begin, (int)bytes);
            if (buf.Length != bytes)
                return stats;
            for (int e = 0; e < n; e++)
            {
                int id = BitConverter.ToInt32(buf, e * 0x28 + 0);
                int val = BitConverter.ToInt32(buf, e * 0x28 + 8);
                if (val != 0) stats[id] = val;
            }
            return stats;
        }

        // ── "Select N maps" pick counter ─────────────────────────────────────────────────
        // While drawing the ritual line the game shows a header with how many maps can still
        // be picked (the first pick — the start node — consumes one). Authoritative live value,
        // so it overrides the computed 5 + additional-maps stat when readable.
        // GameUi → [23] → [2] → [0], label fingerprint 0x502EE1.
        private static readonly int[] RitualPickCounterPath = { 23, 2, 0 };
        private const uint RitualPickCounterFp = 0x502EE1;

        // Reads the counter as the first integer in the label text (locale-independent).
        // False when the element is absent/hidden/moved (index path or fp drifted) or the
        // number is implausible — callers fall back to the stat-derived line length.
        private static bool TryReadRitualPickCounter(out int remaining)
        {
            remaining = 0;
            var addr = Core.States.InGameStateObject.GameUi.Address;
            if (addr == IntPtr.Zero)
                return false;
            foreach (var idx in RitualPickCounterPath)
            {
                if (!GameItemData.TryChildren(addr, out var children, out _) || idx >= children.Length) return false;
                addr = children[idx];
                if (addr == IntPtr.Zero)
                    return false;
            }

            var leaf = Read<UiElementBaseOffset>(addr);
            if ((leaf.Flags & ~IsVisibleMask) != (RitualPickCounterFp & ~IsVisibleMask)
                || (leaf.Flags & IsVisibleMask) == 0)
                return false;

            var text = UiElementBase.ReadLabelText(addr);
            if (string.IsNullOrEmpty(text))
                return false;
            int n = 0;
            bool seen = false;
            foreach (var ch in text)
            {
                if (ch >= '0' && ch <= '9') { n = (n * 10) + (ch - '0'); seen = true; }
                else if (seen) break;
            }

            if (!seen || n <= 0 || n > 30)
                return false;
            remaining = n;
            return true;
        }
    }
}
