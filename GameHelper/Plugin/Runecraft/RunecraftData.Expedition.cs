namespace GameHelper.Plugin
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using System.Text;
    using System.Linq;
    using GameHelper;
    using GameHelper.Localization;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteEnums.Entity;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.Utils;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;
    using Newtonsoft.Json;

    public sealed partial class RunecraftData
    {
        private static readonly int[] ExpWidgetPath = { 97, 9, 17, 1 };
        private const int ExpControllerOffset = 0x360;      // 0.5.5: -0x18 (was 0x378), UI-element field
        // 0.5.5: the counts left the controller. It shrank 0x2b8 -> 0x278 (dtor frees 0x278), so the old
        // total at +0x2b0 and placed-vector at +0x220 both fall outside the object now -- +0x220 reads a
        // stale pointer that faults on access. They live in a PLACEMENT-STATE sub-object instead, held by
        // a one-element container at controller+0x1E0 (the ctor's FUN_1417441c0(this+0x3c, 1) reserves it):
        //
        //   sub = [controller + 0x1E0]           (0x70 bytes, its own vtable)
        //   sub + 0x40  std::vector<GridPoint>   placed charges, element = {int32 x, int32 y}
        //   sub + 0x58  (1023, 724)              constant, looks like grid bounds
        //   sub + 0x60  {int32 x, int32 y}       last placed position (mirrors the vector's tail)
        //   sub + 0x68  u8                       TOTAL charges for the map (the MAX, not the remainder)
        //
        // Verified live: with two charges placed and the HUD showing 13, +0x68 still read 15 -- so it is
        // the max, which is what the planner budgets against; and the vector held exactly 2 entries,
        // (1113,666) and (1098,711), in the same grid space as the monoliths' GridPos.
        private const int ExpCtrlPlacementStateOffset = 0x1E0;  // -> one-element container {begin,end,cap}
        private const int ExpPlacementTotalOffset = 0x68;       // u8: max charges for the map
        private const int ExpPlacementPlacedVecOffset = 0x40;   // std::vector<{i32 x, i32 y}>

        // Structural fingerprint of the controller, from ExpeditionExplosiveController_ctor:
        // ServerController_ctorBase(this, manager, 0x33) puts the controller TYPE ID at +0x30, and the base
        // stores its manager -- the very ServerData we walked from -- at +0x48. Both were identical in
        // 0.5.4HF3 and 0.5.5 while the class body around them shifted, and the +0x48 BACK-POINTER is
        // self-verifying: only the real controller of THIS ServerData points back at it.
        private const int ExpCtrlTypeIdOffset = 0x30;
        private const int ExpCtrlTypeId = 0x33;
        private const int ExpCtrlManagerOffset = 0x48;      // -> the owning ServerData

        // Stable controller anchor (RE 2026-06-28, PoE2 0.5.4HF3 — Ghidra ExpeditionExplosiveController_ctor,
        // vtable 0x…3311e60). The controller is a ServerData field, NOT fundamentally a UI object:
        // ServerData -> +0x2618 = controller, where ServerData comes from GameHelper's own
        // AreaInstance.ServerDataObject (it parses PlayerInfo.ServerDataPtr with offsets that upstream keeps
        // patched). This source is UI-independent AND range-independent, so it survives walking away from the
        // detonator and any UI child-index / state drift that broke the old GameUi->[97][9][17][1]->+0x378 path.
        // 0.5.5 moved the slot: +0x2618 -> +0x2598. Both are tried, and if neither holds it the window is
        // scanned with the fingerprint above -- which needs no prior successful resolve, unlike the old
        // vtable-matched scan (that could only run AFTER a resolve had already captured a vtable, so on a
        // patch day it never ran at all). The window is deliberately wide: this slot has now moved twice.
        private static readonly int[] ServerDataExpCtrlOffsets = { 0x2730, 0x2598, 0x2618 }; // 1.0: 0x2598 -> 0x2730 (+0x198)
        private const int ServerDataScanStart = 0x2400;     // drift-recovery scan window
        private const int ServerDataScanEnd = 0x2800;       // 1.0: widened so 0x2730 is inside the window

        // Map/zone modifiers: the AreaInstance exposes its active mods as a std::vector<{ i32 StatsKey; i32 Value }>
        // at +0x158 (begin) / +0x160 (end) — locale-free, Value = signed integer percent (RE 2026-07-03, obsidian
        // poe2/MapMods, live-verified 0.5.4BHF3). The planner reads the Expedition placement-range / explosive-radius
        // mods straight from here so they're applied automatically (no manual entry).
        //
        // StatsKey numbering: the client's key is the Stats.dat ROW INDEX + 1. This is what the old note here
        // called a "scrambled" id space -- it is not scrambled, it is off by exactly one, uniformly. Measured
        // 2026-09-11 by decoding all 33 mods of a live area against a fresh Stats dump: at +1 every single one
        // resolves to a map_* stat (33/33), at +0 only 25/33 do and the rest land on unrelated stats such as
        // `local_flask_is_petrified`. So a key is derived as (dumped row) + 1, and NOT read off the dump directly.
        //
        // 0.5.5: 0x158 -> 0x150. This is AreaInstance's EARLY region, which took the -8 that also moved
        // WorldArea row ptr 0xA0->0x98, CurrentAreaLevel 0xC4->0xBC and CurrentAreaHash 0x11C->0x114
        // (see obsidian poe2/GameOffsets-0.5.5-drift). A plugin-private copy like this one is outside
        // GameOffsets, so the core fix never reached it and the OffsetHelper sweep cannot see it either.
        //
        // It failed SILENTLY, which is why it survived so long: at 0x158 the reads land on the vector's
        // `end` and `cap`, so begin==end, span==0, and the `span <= 0` guard returns without touching
        // ExpPlacementDistancePct / ExpBlastRadiusPct -- the stale values simply stay. No exception, no
        // log line, just a map mod that never gets applied.
        //
        // Verified live in Stagnant Basin: the triple sits at +0x150/+0x158/+0x160 spanning 0x110 = 34
        // {i32 statId, i32 value} pairs, and it contains 13471 = 35 -- the +35% explosive radius this
        // very map advertises.
        private const int AreaMapModsVecOffset = 0x168;  // 1.0: 0x158 -> 0x168 (MapMods_ReadAreaMapMods).  // 2026-11-07 patch: 0x150 -> 0x158 (early region +8), verified live

        // row 13470 map_expedition_explosion_radius_+% (+1). Confirmed live: 35 on a +35% zone.
        private const int StatMapExpeditionExplosiveRadiusPct = 13234; // 1.0 (was 13471): map_expedition_explosion_radius_+%

        // row 13685 map_expedition_maximum_placement_distance_+% (+1). This was 13685 -- the dumped row, WITHOUT
        // the +1 -- so the mod was never once applied on this build, while the radius beside it worked because
        // its constant happened to already carry the +1. Reported as "0.5.5b broke map mods"; the offset was in
        // fact fine and the vector read correctly. Confirmed live 2026-09-11 in ExpeditionLogBook_Tundra: the
        // vector holds 13686 = 30 and no radius key at all, i.e. that zone's only Expedition mod is placement.
        // Beware 13686 at face value: the dump calls that row map_expedition_number_of_monster_markers_+%, which
        // is exactly the trap the +1 rule above exists to avoid.
        private const int StatMapExpeditionPlacementRangePct = 13448; // 1.0 (was 13686): map_expedition_maximum_placement_distance_+%
        private string expCtrlSource = "none";  // which path resolved the controller (debug/diagnostics)
        private IntPtr expCtrlVtable;           // captured once for the drift-recovery scan to match against
        public (int Distance, int Radius)? GetExpeditionModifiers() =>
            GetExpeditionAreaStats() is { } stats ? (stats.Distance, stats.Radius) : null;

        public (int Distance, int Radius, int Extra, int Percent, int Fixed)? GetExpeditionAreaStats()
        {
            var areaAddr = Core.States.InGameStateObject.CurrentAreaInstance.Address;
            if (areaAddr == IntPtr.Zero) return null;

            var head = Core.Process.Handle.ReadMemoryArray<byte>(areaAddr + AreaMapModsVecOffset, 16);
            if (head.Length < 16)
                return null;

            long begin = BitConverter.ToInt64(head, 0);
            long end = BitConverter.ToInt64(head, 8);
            if (begin == 0 && end == 0) { return (0, 0, 0, 0, 0); }

            ulong b = (ulong)begin;
            if (b < 0x10000 || b > 0x7FFFFFFFFFFFul) return null;
            long span = end - begin;
            if (span <= 0 || (span % 8) != 0 || span > 0x8000) return null;   // 0x8000 ⇒ 4096-entry sanity cap

            var buf = Core.Process.Handle.ReadMemoryArray<byte>((IntPtr)begin, (int)(span));
            if (buf.Length == 0) return null;

            int distancePct = 0, radiusPct = 0, extra = 0, percent = 0, fixedCount = 0;
            for (int off = 0; off + 8 <= buf.Length; off += 8)
            {
                int statId = BitConverter.ToInt32(buf, off);
                int value = BitConverter.ToInt32(buf, off + 4);
                switch (statId)
                {
                    // Area vector stores zero-based rows, GameStats adds one.
                    case (int)GameStats.map_expedition_explosives_positive_ - 1: extra += value; break;
                    case (int)GameStats.map_expedition_explosives_positive_percentage - 1: percent += value; break;
                    case (int)GameStats.map_expedition_logbook_only_X_explosives - 1: fixedCount = value; break;
                    case (int)GameStats.map_expedition_only_one_explosive - 1:
                        if (value > 0) fixedCount = 1;
                        break;
                    case StatMapExpeditionPlacementRangePct: distancePct += value; break;
                    case StatMapExpeditionExplosiveRadiusPct: radiusPct += value; break;
                }
            }

            return (distancePct, radiusPct, extra, percent, fixedCount);
        }

        // GameUi → [97][9][17][1] → ExplosiveCounter HUD widget. Present (and IsVisible) only while the
        // player is placing explosives at the detonator.
        private bool TryGetExpeditionWidget(out IntPtr widget)
        {
            widget = IntPtr.Zero;
            var node = Core.States.InGameStateObject.GameUi.Address;
            if (node == IntPtr.Zero) return false;
            foreach (var idx in ExpWidgetPath)
            {
                node = this.GetChild(node, idx);
                if (node == IntPtr.Zero) return false;
            }

            widget = node;
            return true;
        }

        // Resolve the ExpeditionExplosiveController. Source priority, each candidate validated by
        // ExpControllerLooksValid before it's trusted:
        //   (1) STABLE — AreaInstance -> ServerData (+0x598) -> +0x2618. UI-independent and range-independent;
        //       this is the real home of the controller and the only source that stays correct as you walk the
        //       map. The old fragile UI path drifted / read null, which is what destabilised the planner.
        //   (2) UI widget +0x378 — only present while actively placing; kept purely as a fallback.
        //   (3) Drift recovery — once we've seen a valid controller we know its vtable, so we can scan a small
        //       ServerData window to re-find it if +0x2618 ever shifts on a patch (vtable-matched, so it can't
        //       grab the wrong object).
        private bool TryGetExpeditionController(out IntPtr controller)
        {
            controller = IntPtr.Zero;

            // Ask GameHelper for ServerData rather than walking AreaInstance ourselves. We used to read
            // AreaInstance+0x598, which silently became null on the 2026-09 build (the pointer had moved to
            // +0x5A0) -- with the HUD widget absent unless you stand at the detonator and no vtable captured
            // yet for the recovery scan, the controller never resolved and the planner fell back to the manual
            // 15-charge default on an 18-charge logbook. GH parses this field itself, so it stays patched.
            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            IntPtr serverData = area?.ServerDataObject?.Address ?? IntPtr.Zero;

            // (1) Known ServerData slots, newest build first.
            if (serverData != IntPtr.Zero)
            {
                foreach (var off in ServerDataExpCtrlOffsets)
                {
                    var c = this.ReadPtr(serverData + off);
                    if (!this.ExpControllerLooksValid(c, serverData)) continue;
                    this.CaptureControllerVtable(c);
                    this.expCtrlSource = $"GH serverData+0x{off:x}";
                    controller = c;
                    return true;
                }
            }

            // (2) Drift-recovery scan of the whole window. The fingerprint (type id + a back-pointer to
            // THIS ServerData) is specific enough to run unconditionally, so the next time the slot moves
            // it self-heals instead of leaving the planner on a guessed charge budget.
            if (serverData != IntPtr.Zero)
            {
                for (int off = ServerDataScanStart; off <= ServerDataScanEnd; off += 8)
                {
                    var c = this.ReadPtr(serverData + off);
                    if (!this.ExpControllerLooksValid(c, serverData)) continue;
                    this.CaptureControllerVtable(c);
                    this.expCtrlSource = $"serverData+0x{off:x} (scan)";
                    controller = c;
                    return true;
                }
            }

            // (3) HUD widget fallback (exists only while standing at the detonator).
            if (this.TryGetExpeditionWidget(out var widget))
            {
                var c = this.ReadPtr(widget + ExpControllerOffset);
                if (this.ExpControllerLooksValid(c, serverData))
                {
                    this.CaptureControllerVtable(c);
                    this.expCtrlSource = $"widget+0x{ExpControllerOffset:x}";
                    controller = c;
                    return true;
                }
            }

            this.expCtrlSource = "none";
            return false;
        }

        // Structural validation, build-stable and self-verifying: the type id at +0x30 is the 0x33 the ctor
        // passes to ServerController_ctorBase, and the manager pointer at +0x48 points back at the very
        // ServerData we walked from. No vtable hardcode, no dependence on a field that patch days keep moving.
        //
        // This used to validate on "a small total at +0x2b0 and a placed vector no longer than it". On 0.5.5
        // the class shrank (0x2b8 -> 0x278), +0x2b0 fell outside the object and read a neighbouring
        // allocation, so the controller failed validation AT ITS CORRECT ADDRESS and the planner fell back to
        // a guessed charge budget. A count is DATA -- the wrong thing to prove identity with.
        private bool ExpControllerLooksValid(IntPtr c, IntPtr serverData)
        {
            if (c == IntPtr.Zero) return false;
            if (!this.TryReadI32(c + ExpCtrlTypeIdOffset, out var typeId) || typeId != ExpCtrlTypeId) return false;
            if (serverData == IntPtr.Zero) return this.ReadPtr(c) != IntPtr.Zero; // widget path: no back-ref to test
            return this.ReadPtr(c + ExpCtrlManagerOffset) == serverData;
        }

        // Resolve the placement-state sub-object that carries both counts (see the offsets above). The
        // container at controller+0x1E0 is {begin,end,cap}; begin is the single element we want.
        private bool TryGetExpPlacementState(IntPtr c, out IntPtr state)
        {
            state = IntPtr.Zero;
            if (c == IntPtr.Zero) return false;
            var s = this.ReadPtr(c + ExpCtrlPlacementStateOffset);
            if (s == IntPtr.Zero) return false;
            if (this.ReadPtr(s) == IntPtr.Zero) return false;   // must have a vtable
            state = s;
            return true;
        }

        // Read the placed-charge count from the placement state's std::vector, TOLERATING an empty (null)
        // vector: before the first placement it is genuinely {begin=0,end=0}, and treating that as a
        // failure used to make the controller "disappear" until a charge was placed.
        // Empty ⇒ 0 placed; a non-empty vector must be 8-aligned (element = two int32) with last ≥ first.
        private bool TryReadPlacedCount(IntPtr state, out int placed)
        {
            placed = 0;
            var buf = Core.Process.Handle.ReadMemoryArray<byte>(state + ExpPlacementPlacedVecOffset, 16);
            if (buf.Length < 16)
                return false;
            long first = BitConverter.ToInt64(buf, 0);
            long last = BitConverter.ToInt64(buf, 8);
            if (first == 0 && last == 0) return true;   // empty vector ⇒ 0 placed
            ulong f = (ulong)first;
            if (f < 0x10000 || f > 0x7FFFFFFFFFFFul) return false;
            long span = last - first;
            if (span < 0 || span > 64 * 8 || (span % 8) != 0) return false;
            placed = (int)(span / 8);
            return true;
        }

        // Remember the controller's vtable the first time a validated controller resolves, so the drift-recovery
        // scan can match it exactly. Constant per game build, so capturing once per session is enough.
        private void CaptureControllerVtable(IntPtr c)
        {
            if (this.expCtrlVtable != IntPtr.Zero) return;
            var vt = this.ReadPtr(c);
            if (vt != IntPtr.Zero) this.expCtrlVtable = vt;
        }

        public bool TryReadExpeditionCounts(out int total, out int placed) =>
            TryReadExpeditionCounts(out total, out placed, out _, out _);

        public bool TryReadExpeditionCounts(out int total, out int placed, out int totalOnly, out string stage)
        {
            totalOnly = total = placed = 0;
            stage = "controller";
            if (!this.TryGetExpeditionController(out var c)) return false;
            stage = "state";
            if (!this.TryGetExpPlacementState(c, out var state)) return false;
            stage = "total:read";

            // Range-check the total and report 0 = "unknown" rather than a fabricated budget: the HUD
            // remaining-count path and the manual setting already cover an unknown total, and a wrong
            // budget silently mis-plans a whole map.
            if (this.TryReadI32(state + ExpPlacementTotalOffset, out var raw))
            {
                int t = raw & 0xFF;
                if (t >= 1 && t <= 64) total = t;
                else stage = $"total:{t}";
            }

            if (total == 0) return false;
            stage = "placed";
            if (!this.TryReadPlacedCount(state, out placed))
            {
                totalOnly = total;
                total = placed = 0;
                return false;
            }
            stage = placed > total ? "conflict" : "ok";
            if (placed > total)
            {
                total = placed = 0;
                return false;
            }
            return true;
        }

        // Cache child indices rather than addresses. The HUD is rebuilt on area changes.
        private int[] counterPath = { 97, 9, 17, 1, 0, 0, 0 };
        private long nextCounterSearch;
        public string CounterStatus { get; private set; } = "pending";

        private static bool InCounterBox(Vector2 center, float width, float height)
        {
            // Counter above the right-hand explosive button, relative to the centered action bar.
            return height > 0 && Math.Abs(center.X - width / 2 - height * .303f) <= height * .021f
                && Math.Abs(center.Y - height * .869f) <= height * .014f;
        }

        private bool TryCounterLabel(IntPtr node, out int count)
        {
            count = 0;
            if (!this.TryReadUiBase(node, out var el) || (el.Flags & IsVisibleMask) == 0) return false;
            var size = this.ScaledSize(in el);
            var window = Core.Process.WindowArea;
            if (size.X < 1 || size.Y < 1 || size.X > window.Height * .08f || size.Y > window.Height * .05f ||
                !this.TryScreenPosition(in el, out var pos) ||
                !InCounterBox(pos + size / 2, window.Width, window.Height)) return false;
            var text = GameHelper.RemoteObjects.UiElement.UiElementBase.ReadLabelText(node).Trim();
            return text.Length is 1 or 2 && int.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out count) && count is >= 0 and <= 64;
        }

        public bool TryReadExpeditionHudRemaining(out int remaining)
        {
            remaining = 0;
            var root = Core.States.InGameStateObject.GameUi.Address;
            if (root == IntPtr.Zero) return false;
            var leaf = root;
            foreach (int index in this.counterPath)
            {
                leaf = this.GetChild(leaf, index);
                if (leaf == IntPtr.Zero || !this.IsUiElementVisible(leaf)) { leaf = IntPtr.Zero; break; }
            }
            if (leaf != IntPtr.Zero && this.TryCounterLabel(leaf, out remaining)) return true;
            if (Environment.TickCount64 < this.nextCounterSearch) return false;
            this.nextCounterSearch = Environment.TickCount64 + 1500;
            var path = new int[10];
            int budget = 3000;
            int[]? match = null;
            int value = 0;
            bool ambiguous = false;
            void Visit(IntPtr parent, int depth)
            {
                if (depth == path.Length || !this.TryReadStdVector(parent + UiElementChildrenOffset,
                    out var first, out var last)) return;
                long n = ((long)last - (long)first) / 8;
                if (n < 1 || n > 512) return;
                var children = Core.Process.Handle.ReadMemoryArray<IntPtr>(first, (int)n);
                // Try the historical HUD branch and its neighbours before unrelated panels.
                IEnumerable<int> order = Enumerable.Range(0, children.Length);
                if (depth == 0) order = order.OrderBy(i => Math.Abs(i - ExpWidgetPath[0]));
                foreach (int i in order)
                {
                    if (depth == 0 && match != null) break;
                    if (--budget < 0 || ambiguous) return;
                    var child = children[i];
                    if (child == IntPtr.Zero || !this.IsUiElementVisible(child)) continue;
                    path[depth] = i;
                    if (depth >= 4 && this.TryCounterLabel(child, out int number))
                    {
                        if (match != null && number != value) { ambiguous = true; return; }
                        match = path[..(depth + 1)];
                        value = number;
                    }
                    Visit(child, depth + 1);
                }
            }
            Visit(root, 0);
            this.CounterStatus = ambiguous ? "multiple" : budget < 0 ? "limit" : match == null ? "missing" : "ok";
            if (ambiguous || match == null || budget < 0) return false;
            this.counterPath = match;
            remaining = value;
            return true;
        }

        public string ControllerSource => expCtrlSource;
        public bool IsDetonatorActive(StateMachine sm) => StateMachineNamedStateValue(sm.Address, "activated") != 0;
    }
}
