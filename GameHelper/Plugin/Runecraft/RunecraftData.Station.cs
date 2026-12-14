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
        private const int StationOwnerOffset = 0x10;      // → device entity
        private const int StationAnchorRefOffset = 0x28;  // → Expedition2Runes row ptr
        private const int StationAnchorHolderOffset = 0x30;
        private const int StationHoleCountOffset = 0x38;   // → N (recipe hole count)
        private const int StationAnchorPosOffset = 0x3c;   // → anchor hole index (0..5)
        // → selected/locked recipe ROW pointer (in-memory Expedition2Recipes row). On a sealed
        // (rerolled) monolith this is the locked recipe; on a choosable one it tracks the current
        // highlight. Set by the station net-packet deserializer (Ghidra FUN_1417bb930, 2026-06-25:
        // opcode 0 full-state and opcode 2 selection both write +0x60). The row's language-independent
        // Id (UTF-16 at row+0x00, e.g. "4SlotArchaicRuneofControl1") matches the offline catalog id,
        // so we resolve it by Id and never need the per-area recipe table base.
        private const int StationSelectedRecipeOffset = 0x60;
        // Server-authoritative recipe-mode enum (RuneStation_DeserializeNetState op0 [0xb], Ghidra
        // 0x1417bb9b0): real Expedition dig monolith=1, unique=3 (also triggers the run-state buffs),
        // and the current league's standalone "additional" monolith=0. Used to drop the foreigner from
        // the route (see EnumerateMonoliths). NOT reward-based — it's the game's own monolith-type field.
        private const int StationRecipeModeOffset = 0x58;
        // Server byte "the runes on this station are EMPOWERED" — i.e. a Power rune is already in effect /
        // was propagated into this station. Read verbatim from the net-state (RuneStation_DeserializeNetState
        // op0, right after +0x5c). Ghidra-confirmed via Expedition2_SetRowRunesEmpowered (0x14061d900,
        // 0.5.4FHF): the panel draws every rune slot with its EMPOWERED art when
        //     (selected recipe contains Expedition2Runes index 0x20 == "Power")  OR  (byte +0x5d != 0)
        // so the client does expose Power-in-chain — no need to ask the player. Used by the rune-chain
        // valuation (RunecraftHelperCore.RuneChain.cs).
        private const int StationRunesEmpoweredOffset = 0x5d;
        // → listener registered by the open Runeshape Combinations panel (an in-module vtable ptr). Set
        // only while THIS station's panel is open, null otherwise — the direct "which monolith is the
        // player browsing" signal (distance/SM-range don't discriminate; several monoliths cluster and
        // any can be opened from one spot). Verified 2026-06-25: open station +0xB8 = module ptr, the two
        // closed neighbours = 0. Used to pin the locked-recipe panel highlight to the right monolith.
        private const int StationPanelOpenOffset = 0xB8;
        private const int StateMachineListenerVecOffset = 0x20;
        // node[0] = station + 0xA0. Was 0x98 until the 2026-06-25 patch inserted an 8-byte field into
        // RuneStation between +0x48 and the listener sub-object (all earlier fields — owner +0x10,
        // anchor +0x28, holder +0x30, sockets +0x38, anchor-pos +0x3c — kept their offsets). Re-verified
        // live: sub − station == 0xA0, station+0x00 = in-module RuneStation vtable, station+0x10 = device.
        private const int StationListenerSubOffset = 0xA0;
        // Expedition2Runes row stride. Was 0x6c (108) until the 2026-06-25 patch shrank the .dat row to
        // 104 bytes (dump logs "Expedition2Runes ROWLEN 104!=schema 108"); the in-memory rune table
        // mirrors the .dat layout, so the live stride is now 0x68. Re-verified live: (rowPtr−tableBase)
        // = 0x9C0 = 24 × 0x68 exactly (0x6c would be misaligned).
        private const int ExpeditionRuneStride = 0x7C; // 1.0: 0x68 -> 0x7C (Expedition2Runes getRowByIndex; dat dump rowlen 124, still 34 rows)
        private const int RuneCount = 34;                  // Expedition2Runes rows 0..33

        // AreaInstance -> std::vector<i32> of this area’s content tags, the set HF9 intersects a
        // gated recipe against (the panel copies it from here before calling the offer builder).
        // Live: an Expedition logbook area holds exactly one entry, 54 — the tag the logbook recipe
        // requires. NB this sits in AreaInstance’s early region, the one that took -8 in 0.5.5, so
        // re-derive it rather than shifting it blindly on the next patch.
        private const int AreaContentTagsVecOffset = 0x110;  // 1.0: 0x100 -> 0x110.  // 2026-11-07 patch: 0xF8 -> 0x100 (early region +8), verified live

        private readonly HashSet<int> areaContentTags = new();
        private string areaContentTagsHash = string.Empty;   // area hash the set was read for
        private bool areaContentTagsOk;        // false => read failed => gate is not enforced

        // Refreshes areaContentTags when the area changes. Deliberately FAIL-SAFE: on any doubt the
        // set is marked unusable and BuildCandidates stops enforcing the gate, i.e. it degrades to
        // pre-HF9 behaviour (one recipe possibly over-offered) rather than silently dropping
        // recipes. Two offsets broke silently in this very file during 0.5.5, so the outcome of a
        // bad read must be visible (expScanStatus) and harmless, never a quiet empty list.
        private void RefreshAreaContentTags()
        {
            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            if (area == null || area.Address == IntPtr.Zero)
            {
                this.areaContentTagsOk = false;
                return;
            }

            var hash = area.AreaHash ?? string.Empty;
            if (this.areaContentTagsOk && hash == this.areaContentTagsHash) return;

            this.areaContentTagsHash = hash;
            this.areaContentTags.Clear();
            this.areaContentTagsOk = false;

            if (!this.TryReadStdVector(area.Address + AreaContentTagsVecOffset, out var first, out var last))
                return;

            long span = (long)last - (long)first;
            if (span < 0 || (span % 4) != 0 || span > 4096) return;   // 1024-tag sanity cap
            if (span == 0)
            {
                this.areaContentTagsOk = true;   // a genuinely tagless area: gate applies, set empty
                return;
            }

            var buf = Core.Process.Handle.ReadMemoryArray<byte>(first, (int)(span));
            if (buf.Length == 0) return;
            for (int off = 0; off + 4 <= buf.Length; off += 4)
                this.areaContentTags.Add(BitConverter.ToInt32(buf, off));

            this.areaContentTagsOk = true;
        }

        // Walk the device StateMachine's listener vector to the RuneStation that registered on it.
        // `diag` records the failure step so community debug reports can pinpoint why big/odd monoliths
        // don't resolve (empty on success).
        private bool TryResolveStation(StateMachine sm, IntPtr deviceAddr, out IntPtr station, out string diag)
        {
            station = IntPtr.Zero;
            diag = string.Empty;
            if (sm == null || sm.Address == IntPtr.Zero) { diag = "SM component null"; return false; }
            if (!this.TryReadStdVector(sm.Address + StateMachineListenerVecOffset, out var first, out var last))
            {
                diag = "SM listener vector (+0x20) unreadable";
                return false;
            }

            long n = ((long)last - (long)first) / 8;
            if (n <= 0 || n > 256)
            {
                diag = $"listener vector size out of range (n={n})";
                return false;
            }

            for (long i = 0; i < n; i++)
            {
                var node = this.ReadPtr(first + (nint)(i * 8));
                if (node == IntPtr.Zero) continue;
                var sub = this.ReadPtr(node);            // = candidate station + 0x98
                if (sub == IntPtr.Zero) continue;
                var cand = sub - StationListenerSubOffset;
                if (this.ReadPtr(cand + StationOwnerOffset) == deviceAddr)
                {
                    station = cand;
                    return true;
                }
            }

            diag = $"no listener matched device ({n} checked)";

            return false;
        }

        // anchor rune index = (station+0x28 row ptr − table base)/0x6c; hole pos = station+0x3c.
        // `diag` records which step failed so debug reports distinguish "no rune socketed" from a
        // genuinely different station layout (empty on success).
        private bool TryReadAnchor(IntPtr station, out int idx, out int pos, out string diag)
        {
            idx = -1;
            pos = -1;
            diag = string.Empty;
            if (station == IntPtr.Zero) { diag = "station null"; return false; }

            this.TryReadI32(station + StationAnchorPosOffset, out pos);

            var rowPtr = this.ReadPtr(station + StationAnchorRefOffset);
            if (rowPtr == IntPtr.Zero) { diag = "rune row ptr null at +0x28 (no rune socketed?)"; return false; }

            // Rune-table base must be computed per station: the Expedition2Runes row array is
            // re-instantiated per area, so its base differs every map. Caching it across areas
            // makes rowPtr − base go negative on the next map (mirrors FUN_14179ed70 exactly).
            var holder = this.ReadPtr(station + StationAnchorHolderOffset);
            if (holder == IntPtr.Zero) { diag = "holder null at +0x30"; return false; }
            var p1 = this.ReadPtr(holder + 0x28);
            if (p1 == IntPtr.Zero) { diag = "rune table ptr null at holder+0x28"; return false; }
            long tableBase = this.ReadPtr(p1).ToInt64();
            if (tableBase == 0) { diag = "rune table base 0"; return false; }
            long delta = rowPtr.ToInt64() - tableBase;
            if (delta < 0 || delta % ExpeditionRuneStride != 0) { diag = $"rowPtr-base misaligned (delta=0x{delta:X})"; return false; }
            long i = delta / ExpeditionRuneStride;
            if (i < 0 || i >= RuneCount) { diag = $"rune index out of range (i={i}, pos={pos})"; return false; }

            idx = (int)i;
            return true;
        }

        // Build {BaseItemType.Id → localized Name} once per session so the rewards window can show reward
        // names in the client's language (the catalog json carries only English names). Rooted at the
        // global FileRoot registry (Core.CurrentAreaLoadedFiles.Address) — always available in-game, so it
        // works without the Combinations panel being open (unlike the price-overlay's nameToArtId, which is
        // built from a panel BFS root). Throttled while empty so the pointer walk doesn't run every frame.
        // FileRoot route + row layout: obsidian poe2/Loaders.md.
        public void BuildMetaToLocalNameIfNeeded()
        {
            if (this.metaToLocalName.Count > 0) return;
            var now = DateTime.UtcNow;
            if (now < this.metaToLocalNextTryUtc) return;
            this.metaToLocalNextTryUtc = now.AddSeconds(2);
            if (!this.EnsureProcess()) return;

            var fileRoot = Core.CurrentAreaLoadedFiles.Address;
            if (fileRoot == IntPtr.Zero) return;
            var bitTable = this.FindBaseItemTypesHandle(fileRoot, IntPtr.Zero);
            if (bitTable == IntPtr.Zero) return;

            var bitVec = this.ReadPtr(bitTable + TableRowsVectorOffset);
            var bitBegin = this.ReadPtr(bitVec);
            var bitEnd = this.ReadPtr(bitVec + 8);
            if (bitBegin == IntPtr.Zero || (long)bitEnd <= (long)bitBegin) return;
            long bitCount = ((long)bitEnd - (long)bitBegin) / BaseItemTypeStride;
            if (bitCount <= 0 || bitCount > 200000) return;

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            for (long j = 0; j < bitCount; j++)
            {
                var row = bitBegin + (nint)(j * BaseItemTypeStride);
                var id = this.ReadUtf16Z(this.ReadPtr(row + BaseItemTypeIdOffset), 128);
                if (id.Length == 0) continue;
                var name = this.ReadUtf16Z(this.ReadPtr(row + BaseItemTypeNameOffset), 64);
                if (name.Length < 2) continue;
                dict[id] = name.Trim();
            }

            if (dict.Count > 0) this.metaToLocalName = dict;
        }
        private bool TryReadSelectedRecipeId(IntPtr station, out string id)
        {
            id = string.Empty;
            if (station == IntPtr.Zero) return false;
            var rowPtr = this.ReadPtr(station + StationSelectedRecipeOffset);
            if (rowPtr == IntPtr.Zero) return false;
            var idPtr = this.ReadPtr(rowPtr);
            if (idPtr == IntPtr.Zero) return false;
            var s = this.ReadUtf16Z(idPtr, 64);
            if (s.Length < 3) return false;
            id = s;
            return true;
        }
        private bool TryReadI32(IntPtr addr, out int val) => Core.Process.Handle.TryReadMemory(addr, out val);
        private bool TryReadU8(IntPtr addr, out byte val) => Core.Process.Handle.TryReadMemory(addr, out val);

        public bool AreaTagsAvailable => areaContentTagsOk;
        public IReadOnlySet<int> AreaTags => areaContentTags;
        public class Station
        {
            public long StationAddr { get; internal set; }       // resolved RuneStation address (0 if unresolved)
            public int HoleCount;          // N — authoritative, from station +0x38
            public int Field40 = int.MinValue; // station +0x40 (debug; not used for offers)
            public int Field44 = int.MinValue; // station +0x44 (debug)
            public int GlowCount = -1;     // station+0x40 glow-socket vector size (debug; NOT the foreigner discriminator — both glow)
            public int RecipeMode = -1;    // station+0x58 server recipe-mode enum: dig=1, unique=3, standalone "additional"=0
            public int AnchorIdx = -1;
            public int AnchorPos = -1;
            public bool IsUnique;          // anchor-less "unique" monolith: offers all size<=N (docs §6.12)
            public bool PanelOpen;         // this monolith's Combinations panel is open (station+0xB8 set)
            public string SelectedRecipeId = string.Empty; // committed recipe Id (station+0x60); empty = untouched
            public string StationDiag = string.Empty; // why station/anchor failed to resolve (debug)
            public bool RunesEmpowered;    // station+0x5d — a Power rune is already in effect on this station
            public List<int> GlowSockets = new();        // raw glowing socket indices (station+0x40); used by the panel rune overlay

        }

        public byte[] GetStationDiagnostics(Station station) =>
            station.StationAddr != 0 && EnsureProcess()
                ? Core.Process.Handle.ReadMemoryArray<byte>((IntPtr)station.StationAddr, 0xE0)
                : Array.Empty<byte>();

        public bool ReadStation(Entity device, StateMachine sm, Station v)
        {
            if (!TryResolveStation(sm, device.Address, out var station, out var reason))
            {
                v.StationDiag = reason;
                return false;
            }
            v.StationAddr = station.ToInt64();
            // Read the station fields whenever it resolves — independent of the anchor. N (hole
            // count) is authoritative from +0x38 (what the in-game offer builder uses); the
            // StateMachine "sockets" state caps at 6 and under-reports >6-hole monoliths. These
            // must run even when the anchor read fails (e.g. no rune socketed) so the debug still
            // shows the true N and +0x40/+0x44.
            if (this.TryReadI32(station + StationHoleCountOffset, out var nHoles) && nHoles > 0 && nHoles <= 16)
                v.HoleCount = nHoles;
            if (this.TryReadI32(station + 0x40, out var f40)) v.Field40 = f40;
            if (this.TryReadI32(station + 0x44, out var f44)) v.Field44 = f44;

            // Glow-socket vector size (station+0x40 std::vector<int32>). DEBUG ONLY — NOT a foreigner
            // discriminator: both the dig monoliths and the standalone "additional" one have a non-empty
            // glow vector (the standalone's glow just sits on a socket without rendering the gold ring).
            IntPtr gFirst = this.ReadPtr(station + 0x40);
            IntPtr gLast = this.ReadPtr(station + 0x48);
            v.GlowCount = (gFirst != IntPtr.Zero && (long)gLast > (long)gFirst)
                ? (int)(((long)gLast - (long)gFirst) / 4)
                : 0;

            // Foreigner discriminator (server-authoritative): station+0x58 = recipe-mode enum, written
            // verbatim from the server net-state (RuneStation_DeserializeNetState op0 [0xb], Ghidra
            // 0x1417bb9b0). Real Expedition dig monolith=1, unique=3; the current league's standalone
            // "additional" monolith=0. Live-confirmed: dig 1297/1299 = mode 1, standalone 1383 = mode 0.
            if (this.TryReadI32(station + StationRecipeModeOffset, out var rmode)) v.RecipeMode = rmode;

            // Power-empowered flag (station+0x5d) — see StationRunesEmpoweredOffset.
            if (this.TryReadU8(station + StationRunesEmpoweredOffset, out var emp))
                v.RunesEmpowered = emp != 0;

            // Panel-open listener: an in-module vtable ptr only while THIS monolith's Combinations
            // panel is open (null on the others). Direct signal of which monolith the player is
            // browsing — used to anchor the locked-recipe highlight to the right one.
            v.PanelOpen = IsExeAddr(this.ReadPtr(station + StationPanelOpenOffset));

            // Area gate (HF9): resolved once per area, cheap after the first hit, and needed by
            // both candidate builders below.
            this.RefreshAreaContentTags();

            v.IsUnique = ReadPtr(station + StationAnchorRefOffset) == IntPtr.Zero && v.HoleCount > 0;
            if (!v.IsUnique)
            {
                if (TryReadAnchor(station, out var idx, out var pos, out var diag))
                {
                    v.AnchorIdx = idx;
                    v.AnchorPos = pos;
                }
                else v.StationDiag = $"station resolved, anchor read failed: {diag}";
            }

            if (TryReadSelectedRecipeId(station, out var id)) v.SelectedRecipeId = id;
            if (v.GlowCount is > 0 and <= 16)
            {
                for (int i = 0; i < v.GlowCount; i++)
                {
                    if (TryReadI32(gFirst + i * 4, out var socket) && socket >= 0 && !v.GlowSockets.Contains(socket))
                        v.GlowSockets.Add(socket);
                }
            }
            return true;
        }
    }
}
