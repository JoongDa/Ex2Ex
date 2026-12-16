#nullable disable
namespace GameHelper.Plugin.Trial
{
    using GameHelper;
    using GameHelper.Localization;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.Utils;
    using ImGuiNET;
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using System.Text;

    public static class TrialData
    {
        // WorldAreaNames.tsv includes the entrance, all floors and their foyers.
        public static bool IsTrialArea(string id) =>
            id == "G2_13" || (id?.StartsWith("Sanctum_", StringComparison.Ordinal) == true &&
                id.Length > 8 && char.IsAsciiDigit(id[8]));


        // --- UITree navigation: index path primary, Flags-fingerprint fallback (docs/uitree-guide.md §2b) ---
        // Child indices jump on game patches; each element's Flags field (+0x168 on 0.5.5) encodes its stable
        // "role". Ideally we'd navigate purely by fp (like RunecraftHelper.WalkFp), but here the
        // fingerprints are GENERIC containers (0x..F1 at every level) and the terminals are WEAK (water
        // = "any numeric text", honour = "any bar geometry"), so an fp-walk could backtrack into the
        // wrong sibling. So the index path stays AUTHORITATIVE while it resolves a terminal-valid leaf,
        // and the harvested fp chain is the RECOVERY path used only when the index path breaks (a patch
        // shifted indices) — the stable Flags still find the element though it moved. Re-harvest the
        // chains after a client patch with the "Dump UI fingerprints" debug button.
        private const int UiChildrenFirstOffset = 0x10;   // UiElementBase.ChildrensPtr.First (StdVector @ +0x10).
        // 0.5.5: everything in UiElementBase AFTER ParentPtr moved -0x18 (Flags 0x180 -> 0x168,
        // UnscaledSize 0x288 -> 0x270); ParentPtr itself and the children vector are unchanged. These are
        // the same values GameOffsets.UiElementBaseOffset now carries -- this plugin keeps private copies
        // only to read a raw child address without materialising a whole element, so they must be kept in
        // step with the core by hand. A stale Flags word is silent: every fp compare simply misses.
        private const int UiElementFlagsOffset = 0x168;    // UiElementBaseOffset.Flags (uint).
        private const int UiParentOffset = 0xB8;           // UiElementBaseOffset.ParentPtr (unchanged).
        private const int UiUnscaledSizeXOffset = 0x270;   // UiElementBaseOffset.UnscaledSize.X (float).
        private const uint IsVisibleMask = 0x800;          // Flags bit 0x0B — masked before fp compare.

        // Live Sacred Water, read from the Trial map panel's water counter text leaf.
        // Index path SekhemasTrialMapPanel -> [1][0][0][1]; displayed value is the std::wstring at
        // leaf+0x490 (docs §4.7.9). -1 = not yet read (rule degrades via WeightCalculator.WaterKnown).
        // Fp chain harvested live 2026-06-23 (config\ui_fp_dump.txt); IsVisible masked at compare time.
        private static int currentWater = -1;
        private static readonly int[] WaterIndexPath = { 1, 0, 0, 1 };
        private static readonly uint[] WaterFpChain = { 0x00502EF1, 0x00502EF1, 0x00502EF3, 0x00502EE1 };
        // 0.5.5: 0x4C0 -> 0x490. A derived TEXT element lost 0x30 in total -- 0x18 from UiElementBase's
        // tail plus another 0x18 of the text class's own. Measured by reading a known string back, not
        // by shifting the old value.
        private const int WaterTextWStringOffset = 0x490;

        // Live key counts (Bronze/Silver/Gold), read from the same map-panel water+keys container as the
        // water counter: SekhemasTrialMapPanel -> [1][0] is the container, where child[0]=water and
        // child[1|2|3] are the three key tiers; each value leaf is child[N][1] with the displayed number
        // as a std::wstring at leaf+0x490 (docs re-findings-sekhema §4.6). Read while the map is open,
        // then cached so the HUD can show them when the map is closed (like water). -1 = not yet read.
        private static int currentBronze = -1, currentSilver = -1, currentGold = -1;
        // Map-OPEN source: from SekhemasTrialMapPanel (read after the visibility gate, like water).
        private static readonly int[] BronzeKeyIndexPath = { 1, 0, 1, 1 };
        private static readonly int[] SilverKeyIndexPath = { 1, 0, 2, 1 };
        private static readonly int[] GoldKeyIndexPath = { 1, 0, 3, 1 };
        // Map-CLOSED source: the bottom HUD panel GameUi.Address -> [13] (the same container that holds
        // the honour bar at [13][5]); key tiers at [13][1|2|3][1], value wstring @ +0x490. Captured live
        // 2026-06-25 (chest room: GameUi -> [13] -> [1|2|3] -> [1]). Read before the gate so keys show
        // while the map is closed; values are read fresh here (no staleness in a chest room).
        private static readonly int[] HudBronzeKeyIndexPath = { 13, 1, 1 };
        private static readonly int[] HudSilverKeyIndexPath = { 13, 2, 1 };
        private static readonly int[] HudGoldKeyIndexPath = { 13, 3, 1 };

        // Live Honour as a percentage, derived from the honour bar's fill width (docs §4.7.10).
        // GameUi.Address is uiManagerPtr (the panel resolves as GameUi.Address -> [84][0], with no
        // leading [1]). Index path GameUi.Address -> [13][5][1] = the FILL element; its parent (+0xB8)
        // is the FRAME. honour% = fill.UnscaledSize.X / frame.UnscaledSize.X * 100 (scale cancels; bar
        // fill = cur/max). The honour subtree keeps valid geometry even when the map hides the bar
        // (verified: [13] flags 0x..F1 with IsVisible cleared, still frameW=680/fillW=660.5). -1 =
        // unreadable (HonourKnown=false → threshold rules skip). Fp chain harvested live 2026-06-23.
        private static double currentHonourPct = -1;
        private static readonly int[] HonourIndexPath = { 13, 5, 1 };
        private static readonly uint[] HonourFpChain = { 0x005026F1, 0x00502EF1, 0x00502EF7 };

        // Player defensive stats for WeightCalculator's dynamic affliction model. Read from the player's
        // Stats component (standard GameHelper entity component) — NOT the runState active-effect scan.
        public static void ReadPlayerStats(out int evasion, out int energyShield, out int armour, out int life, out bool qotf)
        {
            evasion = 0;
            energyShield = 0;
            armour = 0;
            life = 0;
            qotf = false;
            var player = Core.States.InGameStateObject.CurrentAreaInstance.Player;
            if (player == null || !player.TryGetComponent<Stats>(out var stats))
                return;
            // Confirmed live 2026-06-10 (Research --stats vs character sheet):
            //  - effective Evasion / Max ES match StatsChangedByItems (NOT the sum of both dicts).
            //    The items layer is the player's OWN gear/passive total; the buff layer can carry
            //    transient externals (e.g. another player's ES aura), which must NOT count for a
            //    solo Sekhema run, so we read the items layer here.
            //  - the Queen-of-the-Forest stat is granted via the buff/action layer
            //    (key 9490 movement_speed_is_only_base_…_per_x_evasion_rating: items=0, buffs>0 when worn).
            // Armour (235) and Max Life (239) added for the relevance-based affliction model
            // (see WeightCalculator.DynamicAffliction). Stat ids verified vs game_dat/Stats.tsv.
            evasion = ItemStat(stats, GameStats.evasion_rating);
            energyShield = ItemStat(stats, GameStats.maximum_energy_shield);
            armour = ItemStat(stats, GameStats.armour);
            life = ItemStat(stats, GameStats.maximum_life);
            qotf = StatValue(stats, GameStats.movement_speed_is_only_base_positive_1percentage_per_x_evasion_rating) > 0;
        }

        // Effective value from the items layer (matches the in-game character sheet).
        private static int ItemStat(Stats stats, GameStats key)
            => stats.StatsChangedByItems != null && stats.StatsChangedByItems.TryGetValue(key, out var v) ? v : 0;

        // Sum across both stat dicts (used for buff/action-granted stats like QotF).
        private static int StatValue(Stats stats, GameStats key)
        {
            int v = 0;
            if (stats.StatsChangedByItems != null && stats.StatsChangedByItems.TryGetValue(key, out var a))
                v += a;
            if (stats.StatsChangedByBuffAndActions != null && stats.StatsChangedByBuffAndActions.TryGetValue(key, out var b))
                v += b;
            return v;
        }

        // Classify each revealed room from the FloorData content vector (FloorData+0x18, stride 0x40),
        // each entry keyed by (layer,room) in its first two bytes and carrying up to 3 content FK
        // pairs {row, table} at +0x08 + k*0x10:
        //   SanctumRooms.dat  -> fight room "Caverns_<TYPE>_NN" (type) OR "Caverns_Treasure..." (reward)
        //
        // This reads the game-data structure directly (verified live 2026-06-20: ids like
        // "Caverns_Arena_02" resolve here). It replaces the old per-widget read at widget+0x4D8, which a
        // client patch left empty — every room then fell back to base weight, so editing the weight
        // tables had no effect on the chosen path. Only revealed rooms have entries in this vector;
        // deeper rooms stay unclassified (weight = base).
        internal static void ClassifyRooms(SekhemaFloor floor)
        {
            foreach (var (key, content) in ReadContentVector(floor))
            {
                var room = floor.Get(key.Item1, key.Item2);
                if (room == null) continue;
                room.RawRoomId = content.roomId;
                room.RawRewardId = content.rewardId;
                if (content.affliction.Length > 0) room.Affliction = content.affliction;
                if (content.roomId.Length > 0 && ExtractRoomType(content.roomId) is { } type) room.RoomType = type;
                if (content.rewardId.Length > 0 && MapReward(content.rewardId) is { } reward) room.Reward = reward;
            }
        }

        // Map the SanctumRooms.Id token (parts[1]) to the in-game DISPLAY name the player sees, which
        // is also what the legacy PathfindSanctum profile keys on. Resolved offline (2026-06-10) by
        // joining SanctumRooms.RoomType -> SanctumRoomTypes display-name array (dump_dat.py):
        //   token   RoomType      UI display ("… Trial")
        //   Arena   TimerArena    Hourglass
        //   Ritual  PortalArena   Ritual
        //   Lair    Lair          Chalice
        //   Explore Explore       Escape
        //   Gauntlet Gauntlet     Gauntlet   (identity)
        //   Boss    Boss          (per-floor boss name)  (identity token kept)
        private static readonly Dictionary<string, string> TokenToDisplay = new(StringComparer.Ordinal)
        {
            ["Arena"] = "Hourglass",
            ["Lair"] = "Chalice",
            ["Explore"] = "Escape",
            // Ritual/Gauntlet/Boss tokens already match their display short name.
        };

        // "Caverns_Gauntlet_02" -> "Gauntlet"; "Caverns_Arena_03" -> "Hourglass" (UI display name).
        private static string ExtractRoomType(string id)
        {
            var parts = id.Split('_');
            if (parts.Length < 2)
                return null;
            var tok = parts[1];
            return TokenToDisplay.TryGetValue(tok, out var t) ? t : tok;
        }

        // Map a "<Region>_Treasure..." reward-room id to a ProfileContent reward name.
        // Region prefix is the floor tier (Caverns/Ruins/Depths/...); the token after "Treasure" is the kind.
        // Confirmed kinds (FOUND.md, all 4 floors): Key{Bronze,Silver,Gold}, Chest{Bronze,Silver,Gold},
        // Water{Minor,Major}, Merchant_01, LegendWater, LegendPledge, LegendHonor, LegendBoon,
        // LegendCurse, LegendRandom. Unknown -> null (base weight).
        private static string MapReward(string id)
        {
            string s = id.ToLowerInvariant();
            if (s.Contains("key"))
                return s.Contains("gold") ? "Gold Key" : s.Contains("silver") ? "Silver Key" : "Bronze Key";
            if (s.Contains("chest") || s.Contains("cache"))
                return s.Contains("gold") ? "Golden Cache" : s.Contains("silver") ? "Silver Cache" : "Bronze Cache";
            if (s.Contains("water") || s.Contains("fountain"))
                return (s.Contains("legend") || s.Contains("major") || s.Contains("large")) ? "Large Fountain" : "Fountain";
            if (s.Contains("merchant"))
                return "Merchant";
            if (s.Contains("pledge"))
                return "Pledge to Kochai";
            // The client carries no deity for the honour-shrine reward (PoE1 had Halani/Galai/...);
            // it is a single generic "Honour" reward in PoE2 0.5.x.
            if (s.Contains("honor") || s.Contains("honour"))
                return "Honour";
            if (s.Contains("boon"))
                return "Boon";
            if (s.Contains("curse"))
                return "Curse";
            if (s.Contains("random"))
                return "Random";
            return null;
        }

        // Debug recon: dump each room's content FK pairs (row, table, table-path) + any readable
        // strings in the FK row, to config\fk_dump.txt. Used to map FK -> names (room type /
        // affliction / reward) so weights can be wired. Content block lives at widget+0x4D8.
        public static void DumpFk(string SettingPathname, SekhemaFloor floor)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"FloorData=0x{floor.FloorDataAddr.ToInt64():X} mapElement=0x{floor.MapElement.ToInt64():X} " +
                          $"player=({floor.PlayerLayer},{floor.PlayerRoom})");
            foreach (var layer in floor.Layers)
            {
                foreach (var room in layer)
                {
                    if (!room.HasWidget)
                        continue;
                    sb.AppendLine($"== ({room.Layer},{room.Index}) widget=0x{room.WidgetAddr.ToInt64():X} " +
                                  $"chosen={room.IsChosen} conn=[{string.Join(",", room.NextConnections)}] ==");
                    // Room-struct FK (FloorData room +0x28/+0x30) — available for ALL rooms incl. hidden?
                    {
                        var rrow = Mem.Read<IntPtr>(room.Address + 0x28);
                        var rtab = Mem.Read<IntPtr>(room.Address + 0x30);
                        if (rrow != IntPtr.Zero || rtab != IntPtr.Zero)
                        {
                            var tp = rtab != IntPtr.Zero ? Mem.ReadWideString(Mem.Read<IntPtr>(rtab + 0x08), 80) : "";
                            var id = rrow != IntPtr.Zero ? Mem.ReadWideString(Mem.Read<IntPtr>(rrow + 0x00), 48) : "";
                            sb.AppendLine($"  roomStruct+0x28: table=\"{tp}\" id=\"{id}\"");
                        }
                    }
                    for (int k = 0; k < 4; k++)
                    {
                        var slot = room.WidgetAddr + 0x4D8 + k * 0x10;
                        var rowPtr = Mem.Read<IntPtr>(slot);
                        var tablePtr = Mem.Read<IntPtr>(slot + 8);
                        if (rowPtr == IntPtr.Zero && tablePtr == IntPtr.Zero)
                            continue;
                        string tpath = tablePtr != IntPtr.Zero
                            ? Mem.ReadWideString(Mem.Read<IntPtr>(tablePtr + 0x08), 96) : "";
                        sb.AppendLine($"  FK[{k}] row=0x{rowPtr.ToInt64():X} table=0x{tablePtr.ToInt64():X} \"{tpath}\"");
                        if (rowPtr != IntPtr.Zero)
                            for (int off = 0; off <= 0xC0; off += 8)
                            {
                                var p = Mem.Read<IntPtr>(rowPtr + off);
                                if (p == IntPtr.Zero)
                                    continue;
                                var s = Mem.ReadWideString(p, 48);
                                if (Printable(s))
                                    sb.AppendLine($"    row+0x{off:X}: \"{s}\"");
                            }
                    }
                }
            }
            // Also dump the FloorData content vector (+0x18, stride 0x40, keyed by layer/room):
            // if hidden cells have entries here, we can classify ahead of reveal.
            sb.AppendLine();
            sb.AppendLine("== FloorData content vector (FloorData+0x18) ==");
            var cFirst = Mem.Read<IntPtr>(floor.FloorDataAddr + 0x18);
            var cLast = Mem.Read<IntPtr>(floor.FloorDataAddr + 0x20);
            long ccount = (cFirst != IntPtr.Zero && cLast.ToInt64() > cFirst.ToInt64())
                ? (cLast.ToInt64() - cFirst.ToInt64()) / 0x40 : 0;
            sb.AppendLine($"  entries={ccount}");
            for (long i = 0; i < ccount && i < 512; i++)
            {
                var e = cFirst + (int)(i * 0x40);
                byte el = Mem.Read<byte>(e + 0x00);
                byte er = Mem.Read<byte>(e + 0x01);
                sb.Append($"  [{i,3}] key=({el},{er})");
                for (int k = 0; k < 3; k++)
                {
                    var row = Mem.Read<IntPtr>(e + 0x08 + k * 0x10);
                    var table = Mem.Read<IntPtr>(e + 0x10 + k * 0x10);
                    if (row == IntPtr.Zero || table == IntPtr.Zero)
                        continue;
                    var tp = Mem.ReadWideString(Mem.Read<IntPtr>(table + 0x08), 80);
                    int slash = tp.LastIndexOf('/');
                    var tshort = slash >= 0 ? tp.Substring(slash + 1) : tp;
                    var id = Mem.ReadWideString(Mem.Read<IntPtr>(row + 0x00), 48);
                    var nm = Mem.ReadWideString(Mem.Read<IntPtr>(row + 0x28), 48);
                    sb.Append($"  FK{k}[{tshort}] id=\"{id}\" n28=\"{nm}\"");
                }
                sb.AppendLine();
            }

            var dir = Path.GetDirectoryName(SettingPathname);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Join(dir, "fk_dump.txt"), sb.ToString());
        }

        private static bool Printable(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 2)
                return false;
            foreach (var c in s)
                if (c < 0x20 || c > 0x7E)
                    return false;
            return true;
        }

        // Resolve the Sacred Water counter leaf by Flags-fingerprint walk (docs §2b), then read the
        // displayed std::wstring at +0x490 and parse it (strips thousands separators, e.g. "6 267").
        // Returns -1 if the leaf can't be resolved or the text isn't numeric. Panel must be populated.
        private static int ReadSacredWaterFromUi(IntPtr panelAddr)
        {
            var leaf = ResolveLeaf(panelAddr, WaterIndexPath, WaterFpChain, IsWaterLeaf);
            return leaf == IntPtr.Zero ? -1 : ParseDigits(Mem.ReadStdWString(leaf + WaterTextWStringOffset));
        }

        // Read one key-tier counter by its index path (Bronze/Silver/Gold share the water leaf layout:
        // displayed number is the std::wstring at leaf+0x490). -1 if unresolved/non-numeric.
        private static int ReadKeyFromUi(IntPtr root, int[] indexPath)
        {
            var leaf = ResolveByIndex(root, indexPath, out _);
            return leaf == IntPtr.Zero ? -1 : ParseDigits(Mem.ReadStdWString(leaf + WaterTextWStringOffset));
        }

        // Read the three key tiers from a root + paths; update each cached value only on a valid read
        // (so a closed/absent panel leaves the last-known count on screen instead of blanking it).
        private static void CacheKeysFrom(IntPtr root, int[] bronze, int[] silver, int[] gold)
        {
            int b = ReadKeyFromUi(root, bronze);
            int s = ReadKeyFromUi(root, silver);
            int g = ReadKeyFromUi(root, gold);
            if (b >= 0) currentBronze = b;
            if (s >= 0) currentSilver = s;
            if (g >= 0) currentGold = g;
        }

        // Terminal validator: a water leaf is one whose +0x490 std::wstring parses to a number.
        private static bool IsWaterLeaf(IntPtr leaf) =>
            ParseDigits(Mem.ReadStdWString(leaf + WaterTextWStringOffset)) >= 0;

        // Strip thousands separators (game draws "6 267" with a narrow space) and parse. -1 if no digits.
        private static int ParseDigits(string text)
        {
            if (string.IsNullOrEmpty(text))
                return -1;
            var digits = new StringBuilder(text.Length);
            foreach (var ch in text)
                if (ch >= '0' && ch <= '9')
                    digits.Append(ch);
            return digits.Length > 0 && int.TryParse(digits.ToString(), out var v) ? v : -1;
        }

        // Honour percentage from the honour bar fill geometry (docs §4.7.10). Resolve the FILL leaf by
        // Flags-fingerprint walk, take its parent (+0xB8) as the FRAME: the game sizes the fill to
        // cur/max of the frame width, so fill.X / frame.X == honour fraction (verified 666.18/680.0 =
        // 0.97968 = 6267/6397). UnscaledSize ratio is scale-invariant. -1 if unreadable.
        private static double ReadHonourPctFromUi(IntPtr root)
        {
            var fill = ResolveLeaf(root, HonourIndexPath, HonourFpChain, IsHonourFill);
            return fill == IntPtr.Zero ? -1 : HonourPctFromFill(fill);
        }

        // Terminal validator: an honour fill is a leaf whose parent gives a sane fill/frame width ratio.
        private static bool IsHonourFill(IntPtr fill) => HonourPctFromFill(fill) >= 0;

        private static double HonourPctFromFill(IntPtr fill)
        {
            var frame = Mem.Read<IntPtr>(fill + UiParentOffset);
            if (frame == IntPtr.Zero)
                return -1;
            float frameW = Mem.Read<float>(frame + UiUnscaledSizeXOffset);
            float fillW = Mem.Read<float>(fill + UiUnscaledSizeXOffset);
            if (!float.IsFinite(frameW) || !float.IsFinite(fillW) || frameW <= 1f || fillW < 0f)
                return -1;
            double pct = fillW / frameW * 100.0;
            if (pct < 0 || pct > 105)
                return -1;
            return pct > 100 ? 100 : pct;
        }

        // ── UITree leaf resolution: index primary, Flags-fingerprint fallback (docs §2b) ─────────
        // The index path is authoritative while it lands on a terminal-valid leaf (indices are correct
        // until a client patch shifts them). When it breaks, fall back to the harvested fp chain: the
        // stable Flags role-bits still locate the element though it moved. Fp is the recovery path, not
        // the primary, because these fingerprints are generic and the terminals weak (see field notes).
        private static IntPtr ResolveLeaf(IntPtr root, int[] indexPath, uint[] fpChain, Func<IntPtr, bool> terminalValid)
        {
            if (root == IntPtr.Zero)
                return IntPtr.Zero;

            var byIdx = ResolveByIndex(root, indexPath, out _);
            if (byIdx != IntPtr.Zero && terminalValid(byIdx))
                return byIdx;

            if (fpChain.Length == indexPath.Length)
            {
                var byFp = WalkFp(root, fpChain, 0, terminalValid);
                if (byFp != IntPtr.Zero)
                    return byFp;
            }
            return IntPtr.Zero;
        }

        // Backtracking Flags-fingerprint walk (mirrors RunecraftHelper.WalkFp). At each step, scan the
        // parent's children for ones whose Flags (IsVisible masked) match chain[step] — visible
        // candidates first — and recurse until a branch reaches a leaf the terminal validator accepts.
        private static IntPtr WalkFp(IntPtr parent, uint[] chain, int step, Func<IntPtr, bool> terminalValid)
        {
            if (step == chain.Length)
                return terminalValid(parent) ? parent : IntPtr.Zero;
            if (!TryChildren(parent, out var first, out var count))
                return IntPtr.Zero;

            uint target = chain[step] & ~IsVisibleMask;
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantVisible = pass == 0;
                for (long i = 0; i < count; i++)
                {
                    var child = Mem.Read<IntPtr>(first + (int)(i * IntPtr.Size));
                    if (child == IntPtr.Zero)
                        continue;
                    uint flags = Mem.Read<uint>(child + UiElementFlagsOffset);
                    if ((flags & ~IsVisibleMask) != target)
                        continue;
                    if (((flags & IsVisibleMask) != 0) != wantVisible)
                        continue;
                    var deeper = WalkFp(child, chain, step + 1, terminalValid);
                    if (deeper != IntPtr.Zero)
                        return deeper;
                }
            }
            return IntPtr.Zero;
        }

        // Resolve via the legacy index path, recording each hop's Flags so the chain can be learned.
        private static IntPtr ResolveByIndex(IntPtr root, int[] path, out uint[] chain)
        {
            chain = Array.Empty<uint>();
            var cur = root;
            var rec = new uint[path.Length];
            for (int i = 0; i < path.Length; i++)
            {
                if (!TryChildren(cur, out var first, out var count) || path[i] >= count)
                    return IntPtr.Zero;
                cur = Mem.Read<IntPtr>(first + path[i] * IntPtr.Size);
                if (cur == IntPtr.Zero)
                    return IntPtr.Zero;
                rec[i] = Mem.Read<uint>(cur + UiElementFlagsOffset);
            }
            chain = rec;
            return cur;
        }

        // Read an element's children StdVector (First @ +0x10, Last @ +0x18). Count = (Last-First)/8.
        private static bool TryChildren(IntPtr elem, out IntPtr first, out long count)
        {
            first = IntPtr.Zero;
            count = 0;
            if (elem == IntPtr.Zero)
                return false;
            first = Mem.Read<IntPtr>(elem + UiChildrenFirstOffset);
            var last = Mem.Read<IntPtr>(elem + UiChildrenFirstOffset + 8);
            if (first == IntPtr.Zero || last.ToInt64() <= first.ToInt64())
                return false;
            count = (last.ToInt64() - first.ToInt64()) / IntPtr.Size;
            return count > 0 && count <= 4000;
        }

        // Debug recon: dump the resolved Flags chains for the water/honour leaves (raw + masked) plus
        // each hop's address/flags/size, to config\ui_fp_dump.txt. Run it in a Trial (water needs the
        // map open) to harvest the fingerprints, so they can be baked as static constants (docs §2b).
        public static void DumpUiFingerprints(string SettingPathname, IntPtr panelAddr, IntPtr gameUiAddr)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"panel=0x{panelAddr.ToInt64():X} gameUi=0x{gameUiAddr.ToInt64():X}");
            sb.AppendLine();
            sb.AppendLine("== Sacred Water (panel -> [1][0][0][1]) ==");
            DumpChain(sb, panelAddr, WaterIndexPath, WaterFpChain, leaf =>
                $"text=\"{Mem.ReadStdWString(leaf + WaterTextWStringOffset)}\"");
            sb.AppendLine();
            sb.AppendLine("== Honour fill (gameUi -> [13][5][1]) ==");
            DumpChain(sb, gameUiAddr, HonourIndexPath, HonourFpChain, fill =>
            {
                var frame = Mem.Read<IntPtr>(fill + UiParentOffset);
                return $"frameW={Mem.Read<float>(frame + UiUnscaledSizeXOffset):F1} " +
                       $"fillW={Mem.Read<float>(fill + UiUnscaledSizeXOffset):F1} pct={HonourPctFromFill(fill):F1}";
            });

            var dir = Path.GetDirectoryName(SettingPathname);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Join(dir, "ui_fp_dump.txt"), sb.ToString());
        }

        private static void DumpChain(StringBuilder sb, IntPtr root, int[] path, uint[] bakedChain, Func<IntPtr, string> describeLeaf)
        {
            sb.AppendLine($"  baked chain: [{string.Join(", ", Array.ConvertAll(bakedChain, f => $"0x{f:X8}"))}]");
            var cur = root;
            for (int i = 0; i < path.Length; i++)
            {
                if (!TryChildren(cur, out var first, out var count) || path[i] >= count)
                {
                    sb.AppendLine($"  [{path[i]}] <unresolved> (count={count})");
                    return;
                }
                cur = Mem.Read<IntPtr>(first + path[i] * IntPtr.Size);
                uint flags = Mem.Read<uint>(cur + UiElementFlagsOffset);
                sb.AppendLine($"  [{path[i]}] 0x{cur.ToInt64():X} flags=0x{flags:X8} masked=0x{flags & ~IsVisibleMask:X8} " +
                              $"sizeX={Mem.Read<float>(cur + UiUnscaledSizeXOffset):F1}");
            }
            sb.AppendLine($"  leaf: {describeLeaf(cur)}");
        }

        private static readonly FrameMemo<
            (long, string, IntPtr, IntPtr, IntPtr, int, int),
            Dictionary<(int, int), (string, string, string)>> Rooms = new(500);

        private static Dictionary<(int, int), (string roomId, string rewardId, string affliction)> ReadContentVector(SekhemaFloor floor)
        {
            using var sample = new DataPerformance.Sample(DataPerformance.Metric.TrialRooms);
            if (floor.FloorDataAddr == IntPtr.Zero) { Rooms.Clear(); return new(); }
            var first = Mem.Read<IntPtr>(floor.FloorDataAddr + 0x18);
            var last = Mem.Read<IntPtr>(floor.FloorDataAddr + 0x20);
            var bytes = last.ToInt64() - first.ToInt64();
            if (first == IntPtr.Zero || bytes <= 0 || bytes % 0x40 != 0 || bytes > 512 * 0x40)
            {
                Rooms.Clear();
                return new();
            }
            var key = ((long)Core.Process.Pid, Core.States.InGameStateObject.CurrentAreaInstance.AreaHash,
                floor.FloorDataAddr, first, last, floor.PlayerLayer, floor.PlayerRoom);
            var frame = ImGui.GetFrameCount();
            var now = Environment.TickCount64;
            if (DataPerformance.Enabled && Rooms.TryGet(key, frame, now, out var cached))
            {
                sample.Hit();
                return cached;
            }

            Rooms.Clear();
            var map = new Dictionary<(int, int), (string, string, string)>();
            long count = bytes / 0x40;
            for (long i = 0; i < count && i < 512; i++)
            {
                var e = first + (int)(i * 0x40);
                int layer = Mem.Read<byte>(e + 0x00);
                int room = Mem.Read<byte>(e + 0x01);
                string roomId = string.Empty, rewardId = string.Empty, affliction = string.Empty;
                for (int k = 0; k < 3; k++)
                {
                    var rowPtr = Mem.Read<IntPtr>(e + 0x08 + k * 0x10);
                    var tablePtr = Mem.Read<IntPtr>(e + 0x10 + k * 0x10);
                    if (rowPtr == IntPtr.Zero || tablePtr == IntPtr.Zero)
                        continue;
                    var tpath = Mem.ReadWideString(Mem.Read<IntPtr>(tablePtr + 0x08), 96);
                    if (string.IsNullOrEmpty(tpath))
                        continue;
                    if (tpath.IndexOf("SanctumPersistentEffects", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var name = Mem.ReadWideString(Mem.Read<IntPtr>(rowPtr + 0x28), 48);
                        if (!string.IsNullOrEmpty(name))
                            affliction = name;
                    }
                    else if (tpath.IndexOf("SanctumRooms", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var id = Mem.ReadWideString(Mem.Read<IntPtr>(rowPtr + 0x00), 64);
                        if (string.IsNullOrEmpty(id))
                            continue;
                        if (id.IndexOf("Treasure", StringComparison.OrdinalIgnoreCase) >= 0)
                            rewardId = id;
                        else
                            roomId = id;
                    }
                }
                if (roomId.Length > 0 || rewardId.Length > 0 || affliction.Length > 0)
                    map[(layer, room)] = (roomId, rewardId, affliction);
            }
            if (DataPerformance.Enabled && map.Count == count) Rooms.Store(key, frame, now, map);
            return map;
        }

        public static int Water => currentWater;
        public static int Bronze => currentBronze;
        public static int Silver => currentSilver;
        public static int Gold => currentGold;
        public static double HonourPct => currentHonourPct;
        public static void Close()
        {
            Rooms.Clear();
            Mem.Close();
            currentWater = currentBronze = currentSilver = currentGold = -1;
            currentHonourPct = -1;
        }
        public static bool IsUsed(StateMachine sm) => sm.Address != IntPtr.Zero && Mem.Read<byte>(sm.Address + 0x10) != 0;
        public static void RefreshHud()
        {
            var root = Core.States.InGameStateObject.GameUi.Address;
            var pct = ReadHonourPctFromUi(root);
            if (pct >= 0) currentHonourPct = pct;
            CacheKeysFrom(root, HudBronzeKeyIndexPath, HudSilverKeyIndexPath, HudGoldKeyIndexPath);
        }

        public static void RefreshMap()
        {
            var panel = Core.States.InGameStateObject.GameUi.SekhemasTrialMapPanel.Address;
            var water = ReadSacredWaterFromUi(panel);
            if (water >= 0) currentWater = water;
            CacheKeysFrom(panel, BronzeKeyIndexPath, SilverKeyIndexPath, GoldKeyIndexPath);
        }
    }
}
