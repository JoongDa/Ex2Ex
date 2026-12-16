using GameHelper.Plugin.Trial;
namespace SekhemaHelper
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

    public sealed class SekhemaHelperCore : PCore<SekhemaHelperSettings>
    {
        private string SettingPathname => Path.Join(DllDirectory, "config", "settings.txt");

        // UI localization via GameHelper's per-plugin dictionaries (Localization\<lang>.json next to the
        // dll). Lazy so it's ready even if a Draw* runs before OnEnable. English literal fallback at each
        // call site keeps the plugin working with no dictionaries present.
        private PluginLocalization loc;
        private PluginLocalization Loc => this.loc ??= new PluginLocalization(this.DllDirectory);
        private string L(string key, string fallback) => this.Loc.T(key, fallback);
        private string LF(string key, string fallback, params object[] args) => this.Loc.F(key, fallback, args);

        private WeightCalculator weightCalculator;
        private bool dumpRequested;
        private bool scanHonourRequested;
        private bool scanHonourByValueRequested;
        private int honourScanCur;
        private int honourScanMax;
        private bool dumpUiFpRequested;
        private bool dumpFloorRequested;
        // Node->physical-room mapping research (FloorResearch): collect ground-truth across many floors.
        private bool researchNewFloorRequested;
        private bool researchRecordRoomRequested;
        private bool researchSaveFloorRequested;

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(SettingPathname))
            {
                var content = File.ReadAllText(SettingPathname);
                var opts = new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace };
                Settings = JsonConvert.DeserializeObject<SekhemaHelperSettings>(content, opts) ?? Settings;
            }

            // Migration: profiles saved before AfflictionWeights was (re)introduced deserialize it as
            // null. Backfill from the default table so room-affliction weighting works without losing
            // the user's other tuned weights.
            foreach (var profile in Settings.Profiles.Values)
                profile.AfflictionWeights ??= ProfileContent.CreateDefaultProfile().AfflictionWeights;

            this.weightCalculator = new WeightCalculator(Settings);
        }

        private bool inTrial;
        public override void OnDisable()
        {
            inTrial = false;
            TrialData.Close();
        }

        public override void SaveSettings()
        {
            var dir = Path.GetDirectoryName(SettingPathname);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(SettingPathname, JsonConvert.SerializeObject(Settings, Formatting.Indented));
        }

        public override void DrawSettings()
        {
            // ---- Profile ----
            ImGui.SeparatorText(this.L("sk.profile", "Profile"));
            if (ImGui.BeginCombo(this.L("sk.active_profile", "Active Profile"), Settings.CurrentProfile))
            {
                foreach (var name in Settings.Profiles.Keys)
                {
                    bool sel = name == Settings.CurrentProfile;
                    if (ImGui.Selectable(name, sel))
                        Settings.CurrentProfile = name;
                    if (sel)
                        ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }

            // ---- Weights — {profile} (Reset + Room types / Afflictions / Rewards) ----
            DrawWeightSettings();

            ImGui.Checkbox(this.L("sk.debug", "Debug (show weights)"), ref Settings.DebugEnable);
            if (Settings.DebugEnable)
            {
                // Debug/RE dump tooling below is developer-facing (references config file paths) — left in English.
                ColorSwatch("Debug Text Color", ref Settings.TextColor);
                ColorSwatch("Debug Background", ref Settings.BackgroundColor);
                // Force the Death-crystal route through an explicit crystal-id set (ignores active/collected
                // state + room filter), to reproduce a routing bug with a known crystal set.
                ImGui.InputText("Force Crystal IDs (route override)", ref Settings.HazardDebugCrystalIds, 128);
                ImGuiHelper.ToolTip("Comma/space separated crystal entity ids (read from the yellow/grey id labels). Empty = normal room route.");
                ImGui.Checkbox("Paint Walkable Grid (where can I walk)", ref Settings.HazardDebugDrawWalkable);
                ImGuiHelper.ToolTip("Green = cells the game marks walkable, around the player. Shows why an A* leg goes straight (player on a non-walkable cell).");
                if (Settings.HazardDebugDrawWalkable)
                    ImGui.SliderFloat("Walkable Paint Radius", ref Settings.HazardDebugWalkableRadius, 50f, 1200f, "%.0f");
                // Dump every room's content FK pairs (+ the FloorData content vector) to
                // config\fk_dump.txt on the next frame the Trial map is open.
                if (ImGui.Button("Dump FK -> config\\fk_dump.txt"))
                    this.dumpRequested = true;
                if (ImGui.Button("Dump Honour candidates -> config\\honour_scan.txt"))
                    this.scanHonourRequested = true;
                ImGui.InputInt("Honour current", ref this.honourScanCur);
                ImGui.InputInt("Honour max", ref this.honourScanMax);
                if (ImGui.Button("Locate Honour by value -> config\\honour_byvalue.txt") &&
                    this.honourScanCur > 0 && this.honourScanMax > 0)
                    this.scanHonourByValueRequested = true;
                if (ImGui.Button("Dump UI fingerprints -> config\\ui_fp_dump.txt"))
                    this.dumpUiFpRequested = true;

                // Whole-floor read (SanctumPlugin picks + placement records): draw every room (incl.
                // UI-hidden) on the large map, and dump the floor + raw door bytes for edge-graph RE.
                ImGui.Checkbox("Draw floor plots (all rooms on large map)", ref Settings.DebugDrawFloorPlots);
                ImGuiHelper.ToolTip("Reads the client's terrain layout: every room's type+reward at its world position, incl. rooms the UI hides. Open the large map to see it.");
                if (ImGui.Button("Dump floor -> config\\sekhema_floor_dump.txt"))
                    this.dumpFloorRequested = true;

                // --- Node->physical-room mapping research (open the Trial map for each action) ---
                ImGui.SeparatorText("Room-mapping research");
                ImGuiHelper.ToolTip("Collect ground-truth to reverse the server's (layer,room)->physical-room assignment. Keep the Trial map OPEN when pressing these.\n1) enter a fresh floor -> New floor snapshot\n2) in each room you visit -> Record current room\n3) at floor end -> Save floor\nRepeat for 8-15 floors; data lands in config\\sekhema_research\\dataset.jsonl.");
                if (ImGui.Button("1) New floor snapshot"))
                    this.researchNewFloorRequested = true;
                ImGui.SameLine();
                if (ImGui.Button("2) Record current room"))
                    this.researchRecordRoomRequested = true;
                ImGui.SameLine();
                if (ImGui.Button("3) Save floor -> dataset.jsonl"))
                    this.researchSaveFloorRequested = true;
                ImGui.TextDisabled(FloorResearch.Status);
            }

            // ---- Display ----
            ImGui.SeparatorText(this.L("sk.display", "Display"));
            ImGui.Checkbox(this.L("sk.draw_best_path", "Draw Best Path"), ref Settings.DrawBestPath);
            ImGui.SliderFloat(this.L("sk.frame_thickness", "Frame Thickness"), ref Settings.FrameThickness, 1f, 10f);
            ColorSwatch(this.L("sk.best_path_color", "Best Path Color"), ref Settings.BestPathColor);

            // ---- Overlay POI (Portals / Levers / Crystals) ----
            if (ImGui.CollapsingHeader(this.Loc.Title("sk.overlay_poi", "Overlay POI", "sk_overlay_poi")))
            {
                ImGui.Indent();

                ImGui.Checkbox(this.L("sk.show_portals", "Show Portals (Ritual)"), ref Settings.ShowPortals);
                ImGuiHelper.ToolTip(this.L("sk.show_portals_hint", "Mark ACTIVE hazard Portals on the large map. Removed once a portal closes."));
                if (Settings.ShowPortals)
                    ColorSwatch(this.L("sk.portal_color", "Portal Color"), ref Settings.PortalColor);

                ImGui.Checkbox(this.L("sk.show_levers", "Show Levers (Gauntlet)"), ref Settings.ShowLevers);
                ImGuiHelper.ToolTip(this.L("sk.show_levers_hint", "Mark the un-activated Sanctum lever on the large map. Removed once pulled."));
                if (Settings.ShowLevers)
                    ColorSwatch(this.L("sk.lever_color", "Lever Color"), ref Settings.LeverColor);

                if (Settings.ShowPortals || Settings.ShowLevers)
                    ImGui.SliderFloat(this.L("sk.poi_marker_radius", "POI Marker Radius"), ref Settings.RoomObjectMarkerRadius, 4f, 20f);

                ImGui.Spacing();
                ImGui.Checkbox(this.L("sk.show_crystals", "Show Crystals (Escape)"), ref Settings.DrawHazardRoute);
                ImGuiHelper.ToolTip(this.L("sk.show_crystals_hint", "Death-crystal (HourglassLethal) collection route + markers on the map overlay."));
                if (Settings.DrawHazardRoute)
                {
                    ImGui.Checkbox(this.L("sk.follow_walkable", "Follow Walkable Terrain (A*)"), ref Settings.HazardWalkableRoute);
                    ImGuiHelper.ToolTip(this.L("sk.follow_walkable_hint", "On: route follows the walkable path like Radar. Off: straight lines."));
                    ColorSwatch(this.L("sk.route_line_color", "Route Line Color"), ref Settings.HazardRouteColor);
                    ImGui.SameLine();
                    ColorSwatch(this.L("sk.crystal_marker_color", "Crystal Marker Color"), ref Settings.HazardMarkerColor);
                    ImGui.SliderFloat(this.L("sk.route_thickness", "Route Thickness"), ref Settings.HazardRouteThickness, 1f, 8f);
                    ImGui.SliderFloat(this.L("sk.marker_radius", "Marker Radius"), ref Settings.HazardMarkerRadius, 3f, 20f);
                    ImGui.SliderFloat(this.L("sk.max_grid_distance", "Max Grid Distance (0 = all)"), ref Settings.HazardMaxGridDistance, 0f, 500f, "%.0f");
                    ImGui.SliderInt(this.L("sk.room_id_gap", "Room ID Gap (0 = off)"), ref Settings.HazardIdGroupGap, 0, 200);
                    ImGuiHelper.ToolTip(this.L("sk.room_id_gap_hint", "Crystals of one room share contiguous entity ids; a larger gap = another room. Only the player's room is routed."));
                    ImGui.SliderFloat(this.L("sk.room_margin", "Room Margin (in-room gate)"), ref Settings.HazardRoomMargin, 0f, 800f, "%.0f");
                    ImGuiHelper.ToolTip(this.L("sk.room_margin_hint", "Route shows only when the player is within the crystal room's bounding box + this margin. Prevents it appearing from an adjacent room."));
                }

                ImGui.Unindent();
            }

            ImGui.Separator();

            // ---- Final-room chest priority ----
            ImGui.Checkbox(this.L("sk.mark_best_chests", "Mark Best Chests by Keys"), ref Settings.DrawChestPriority);
            ImGuiHelper.ToolTip(this.L("sk.mark_best_chests_hint", "In the reward room, marks the best chests on the large map. For each key\n" +
                "tier it highlights the top-N chests by content priority, where N = your live\n" +
                "Bronze/Silver/Gold key count."));
            if (Settings.DrawChestPriority)
            {
                ColorSwatch(this.L("sk.selected_marker_color", "Selected Marker Color"), ref Settings.ChestMarkerColor);
                ImGui.SliderFloat(this.L("sk.chest_marker_radius", "Chest Marker Radius"), ref Settings.ChestMarkerRadius, 4f, 24f);
                Settings.ChestPriorityOrder ??= ChestPriority.DefaultOrder();
                Settings.ChestDisabledContent ??= new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
                if (ImGui.TreeNode(this.Loc.Title("sk.content_priority", "Content priority (top = best)", "sk_content_priority")))
                {
                    ImGui.TextDisabled(this.L("sk.content_priority_hint", "Tick a type to track it; higher in the list = higher priority.\n" +
                        "Un-tick types you don't want marked (to track only a few, un-tick the rest).\n" +
                        "Use the arrows to reorder."));
                    var order = Settings.ChestPriorityOrder;
                    var off = Settings.ChestDisabledContent;
                    int moveFrom = -1, moveTo = -1;
                    if (ImGui.BeginTable("chestPrio", 2,
                        ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit))
                    {
                        ImGui.TableSetupColumn("##move", ImGuiTableColumnFlags.WidthFixed, 64f);
                        ImGui.TableSetupColumn(this.L("sk.col_content", "Content"), ImGuiTableColumnFlags.WidthStretch);
                        for (int i = 0; i < order.Count; i++)
                        {
                            ImGui.TableNextRow();
                            ImGui.TableSetColumnIndex(0);
                            ImGui.PushID(i);
                            if (ImGui.ArrowButton("up", ImGuiDir.Up) && i > 0)
                            {
                                moveFrom = i; moveTo = i - 1;
                            }
                            ImGui.SameLine();
                            if (ImGui.ArrowButton("down", ImGuiDir.Down) && i < order.Count - 1)
                            {
                                moveFrom = i; moveTo = i + 1;
                            }
                            ImGui.TableSetColumnIndex(1);
                            bool enabled = !off.Contains(order[i]);
                            if (ImGui.Checkbox($"{i + 1}.  {order[i]}", ref enabled))
                            {
                                if (enabled) off.Remove(order[i]);
                                else off.Add(order[i]);
                            }
                            ImGui.PopID();
                        }
                        ImGui.EndTable();
                    }
                    // Apply at most one move per frame (after the loop, so the table isn't mutated mid-draw).
                    if (moveFrom >= 0 && moveTo >= 0)
                    {
                        var item = order[moveFrom];
                        order.RemoveAt(moveFrom);
                        order.Insert(moveTo, item);
                    }
                    if (ImGui.Button(this.L("sk.reset_chest_priority", "Reset chest priority order")))
                    {
                        Settings.ChestPriorityOrder = ChestPriority.DefaultOrder();
                        Settings.ChestDisabledContent = ChestPriority.DefaultDisabled();
                    }
                    ImGui.TreePop();
                }
            }
        }

        // Edit the active profile's weights in place. Everything lives in Settings.Profiles, which is
        // serialized to config\settings.txt, so edits persist and load with the profile; the
        // WeightCalculator reads the active profile every frame, so changes take effect live.
        private void DrawWeightSettings()
        {
            if (!Settings.Profiles.TryGetValue(Settings.CurrentProfile, out var profile) || profile == null)
                return;

            ImGui.SeparatorText(this.LF("sk.weights", "Weights — {0}", Settings.CurrentProfile));
            ImGui.TextDisabled(this.L("sk.weights_hint", "Higher = more desirable. Drag to adjust (Ctrl+click to type). Saved to config."));

            if (ImGui.Button(this.L("sk.reset_profile", "Reset this profile to defaults")))
            {
                Settings.Profiles[Settings.CurrentProfile] = Settings.CurrentProfile == "No-Hit"
                    ? ProfileContent.CreateNoHitProfile()
                    : ProfileContent.CreateDefaultProfile();
                return;
            }

            DrawWeightGroup(this.L("sk.group_room_types", "Room types"), "roomtypes", profile.RoomTypeWeights);

            // Resource-aware reward suppression. SOFT: lowers the reward so an equally-good alternative is
            // preferred, but the path still routes through it when every other option is worse. Lives on
            // Settings (not per-profile). Grouped under Room types per the menu layout.
            ImGui.Indent();
            ImGui.Checkbox(this.L("sk.avoid_merchant", "Avoid Merchant when water below"), ref Settings.SuppressMerchantLowWater);
            if (Settings.SuppressMerchantLowWater)
            {
                ImGui.SameLine();
                ImGui.SetNextItemWidth(130f);
                ImGui.SliderInt("##merchantwater", ref Settings.MerchantWaterThreshold, 100, 1000);
            }
            ImGui.Checkbox(this.L("sk.avoid_honour_restore", "Avoid honour restore when honour above"), ref Settings.SuppressHonourRestoreHighPct);
            if (Settings.SuppressHonourRestoreHighPct)
            {
                ImGui.SameLine();
                ImGui.SetNextItemWidth(130f);
                ImGui.SliderInt("##honourpct", ref Settings.HonourRestoreThresholdPct, 30, 100, "%d%%");
            }
            ImGui.Unindent();

            DrawWeightGroup(this.L("sk.group_afflictions", "Afflictions"), "afflictions", profile.AfflictionWeights);
            DrawWeightGroup(this.L("sk.group_rewards", "Rewards"), "rewards", profile.RewardWeights);
        }

        // One collapsible group of {name → weight} sliders. Edits the dictionary value in place.
        // `title` is the (localized) display label; `id` is a stable, language-independent ImGui id so
        // the collapse state and per-slider ids don't reset when the UI language changes.
        private static void DrawWeightGroup(string title, string id, Dictionary<string, float> weights)
        {
            if (weights == null || weights.Count == 0)
                return;
            if (!ImGui.CollapsingHeader($"{title} ({weights.Count})###{id}"))
                return;

            ImGui.PushID(id);
            ImGui.Indent();
            var keys = new List<string>(weights.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var key in keys)
            {
                float v = weights[key];
                if (ImGui.DragFloat(key, ref v, 10f, -1_000_000f, 1_000_000f, "%.0f"))
                    weights[key] = v;
            }
            ImGui.Unindent();
            ImGui.PopID();
        }

        public override void DrawUI()
        {
            if (!TrialData.IsTrialArea(Core.States.InGameStateObject.CurrentWorldInstance?.AreaDetails?.Id))
            {
                if (inTrial) TrialData.Close();
                inTrial = false;
                return;
            }
            inTrial = true;
            // Draw while the game OR GameHelper itself is foreground (so config/debug is visible too).
            bool ghForeground = Process.GetCurrentProcess().MainWindowHandle == GetForegroundWindow();
            if (!Core.Process.Foreground && !ghForeground)
                return;

            var drawList = ImGui.GetBackgroundDrawList();

            // "Death crystal" (HourglassLethal) collection route — drawn on the map overlay (large map
            // + minimap) like Radar, independent of the Trial map panel.
            if (this.scanHonourRequested)
            {
                this.scanHonourRequested = false;
                HonourReader.DumpCandidates(Path.Join(DllDirectory, "config", "honour_scan.txt"));
            }

            if (this.scanHonourByValueRequested)
            {
                this.scanHonourByValueRequested = false;
                HonourReader.ScanForPair(this.honourScanCur, this.honourScanMax,
                    Path.Join(DllDirectory, "config", "honour_byvalue.txt"));
            }

            // The route draws into its own transparent culling windows (like Radar), not this draw
            // list, so the in-game map texture can't hide it. It manages its own ImGui.Begin/End.
            HazardRoute.Draw(Settings);

            // Room interactables (Portals / Lever) on the large map, coloured by used/activated state
            // (§12). Self-gates on large-map visibility; independent of the Trial map panel below.
            RoomObjects.Draw(Settings);

            // Whole-floor plots (all rooms incl. UI-hidden) on the large map — debug overlay + dump.
            PlotOverlay.Draw(Settings);
            if (this.dumpFloorRequested)
            {
                this.dumpFloorRequested = false;
                FloorReader.Dump(Path.Join(DllDirectory, "config", "sekhema_floor_dump.txt"));
            }

            var gameUi = Core.States.InGameStateObject.GameUi;

            var panel = gameUi?.SekhemasTrialMapPanel;
            if (panel == null)
            {
                DebugHud(drawList, "panel = null (not in Trial?)");
                return;
            }

            // Honour% from the bottom-HUD bar fill geometry (docs §4.7.10) — read here, BEFORE the
            // map-visibility gate: when the map opens the honour bar relocates to the top and the
            // bottom bar at [1][13][5] is hidden, so we'd read nothing. Reading while the map is
            // closed (bar present) and caching the last value is correct — honour can't change while
            // you're paused on the map. Replaces the retired HonourReader heap scan.
            TrialData.RefreshHud();
            // Final-room chest priority: mark the best openable chests on the large map using the live
            // key budget (§11.3/§11.5). Self-gates on large-map visibility; uses this frame's key counts.
            ChestPriority.Draw(Settings, TrialData.Bronze, TrialData.Silver, TrialData.Gold);
            // Harvest fp chains (debug): dump the learned chains + a live walk. Honour only exists while
            // the map is CLOSED and water only while it's OPEN, so the chains are learned in-memory frame
            // by frame — walk around (learns honour) then open the map (learns water), then dump both.
            if (this.dumpUiFpRequested)
            {
                this.dumpUiFpRequested = false;
                TrialData.DumpUiFingerprints(SettingPathname, panel.Address, gameUi.Address);
            }
            if (Settings.DebugEnable)
                DrawResourcesHud(drawList);
            if (!panel.IsVisible)
            {
                DebugHud(drawList, $"panel 0x{panel.Address.ToInt64():X} not visible (map closed)");
                return;
            }

            var floor = SekhemaReader.Read(panel);
            DebugHud(drawList, $"panel 0x{panel.Address.ToInt64():X}  {floor.Status}");
            if (!floor.IsValid)
                return;

            if (this.dumpRequested)
            {
                this.dumpRequested = false;
                TrialData.DumpFk(SettingPathname, floor);
            }


            // Room-mapping research harness (ground-truth collection across floors). Handled here so the
            // classified `floor` (revealed ids) and the open-map FloorData are both available.
            if (this.researchNewFloorRequested)
            {
                this.researchNewFloorRequested = false;
                FloorResearch.NewFloor(floor);
            }
            if (this.researchRecordRoomRequested)
            {
                this.researchRecordRoomRequested = false;
                FloorResearch.RecordRoom(floor);
            }
            if (this.researchSaveFloorRequested)
            {
                this.researchSaveFloorRequested = false;
                FloorResearch.SaveFloor(Path.Join(DllDirectory, "config", "sekhema_research"));
            }

            this.weightCalculator ??= new WeightCalculator(Settings);
            // Live water + key counts from the visible map panel's counter text (docs §4.7.9 / §4.6).
            // Cached so the HUD can keep showing them once the map closes.
            TrialData.RefreshMap();

            // Player defensive stats for the dynamic affliction model (a "no Armour" curse hurts an
            // armour build far more than an evasion one). Best-effort; 0 when unknown → dynamic terms
            // collapse and the static affliction weight is used. NOT the removed runState scan.
            TrialData.ReadPlayerStats(out var evasion, out var es, out var armour, out var life, out var qotf);
            this.weightCalculator.Evasion = evasion;
            this.weightCalculator.EnergyShield = es;
            this.weightCalculator.Armour = armour;
            this.weightCalculator.Life = life;
            this.weightCalculator.HasQueenOfTheForest = qotf;

            // Live resources for resource-aware reward suppression (Merchant vs water, honour restore vs
            // honour%). -1 stays unknown → the calculator skips those rules.
            this.weightCalculator.Water = TrialData.Water;
            this.weightCalculator.HonourPct = TrialData.HonourPct;

            // Weights per room.
            var weights = new Dictionary<(int, int), double>();
            var debugTexts = new Dictionary<(int, int), string>();
            for (int l = 0; l < floor.Layers.Count; l++)
                for (int r = 0; r < floor.Layers[l].Count; r++)
                {
                    var (w, dbg) = this.weightCalculator.Calculate(floor.Layers[l][r]);
                    weights[(l, r)] = w;
                    debugTexts[(l, r)] = dbg;
                }

            if (Settings.DebugEnable)
            {
                foreach (var layer in floor.Layers)
                    foreach (var room in layer)
                    {
                        if (!room.HasWidget)
                            continue;
                        var txt = $"W:{weights[(room.Layer, room.Index)]:F0}\n{debugTexts[(room.Layer, room.Index)]}";
                        drawList.AddText(room.ScreenPos, ImGuiHelper.Color(Settings.TextColor), txt);
                    }
            }

            if (Settings.DrawBestPath)
            {
                var path = PathFinder.FindBestPath(floor, weights);
                uint color = ImGuiHelper.Color(Settings.BestPathColor);
                foreach (var (l, r) in path)
                {
                    if (l == floor.PlayerLayer && r == floor.PlayerRoom)
                        continue;
                    var room = floor.Get(l, r);
                    if (room == null || !room.HasWidget)
                        continue;
                    drawList.AddRect(room.ScreenPos, room.ScreenPos + room.ScreenSize,
                        color, 0f, ImDrawFlags.None, Settings.FrameThickness);
                }
            }
        }
        // Minimal resources HUD (when Debug is on): just the live Sacred Water + Honour readout.
        private static void DrawResourcesHud(ImDrawListPtr drawList)
        {
            var waterStr = TrialData.Water >= 0 ? TrialData.Water.ToString() : "?";
            var honourStr = TrialData.HonourPct >= 0 ? $"{TrialData.HonourPct:F0}%" : "?";
            string K(int v) => v >= 0 ? v.ToString() : "?";
            var text = $"water {waterStr}, honour {honourStr}, keys {K(TrialData.Bronze)}/{K(TrialData.Silver)}/{K(TrialData.Gold)} (B/S/G)";
            var pos = new Vector2(20f, 160f);
            var size = ImGui.CalcTextSize(text);
            drawList.AddRectFilled(pos - new Vector2(4, 2), pos + size + new Vector2(4, 2),
                ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 0.8f)));
            drawList.AddText(pos, ImGuiHelper.Color(new Vector4(0.5f, 1f, 0.6f, 1f)), text);
        }

        private void DebugHud(ImDrawListPtr drawList, string text)
        {
            if (!Settings.DebugEnable)
                return;
            var pos = new Vector2(20f, 120f);
            var size = ImGui.CalcTextSize(text);
            drawList.AddRectFilled(pos - new Vector2(4, 2), pos + size + new Vector2(4, 2),
                ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 0.8f)));
            drawList.AddText(pos, ImGuiHelper.Color(new Vector4(1f, 0.9f, 0.2f, 1f)), "SekhemaHelper: " + text);
        }

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        private static void ColorSwatch(string label, ref Vector4 color)
        {
            if (ImGui.ColorButton(label, color))
                ImGui.OpenPopup(label);
            ImGui.SameLine();
            ImGui.Text(label);
            if (ImGui.BeginPopup(label))
            {
                ImGui.ColorPicker4(label, ref color);
                ImGui.EndPopup();
            }
        }
    }
}
