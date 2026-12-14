using Recipe = GameHelper.Plugin.RunecraftData.Recipe;
namespace RunecraftHelper
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using System.Text;
    using ClickableTransparentOverlay.Win32;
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

    public sealed partial class RunecraftHelperCore : PCore<RunecraftHelperSettings>
    {
        private readonly RunecraftData data = new();

        private static bool IsAnyLargePanelOpen =>
            Core.States.InGameStateObject.GameUi.IsAnyLargePanelOpen;

        private readonly PriceCache priceCache = new();
        private DateTime nextAutoRefreshCheckUtc = DateTime.MinValue;

        // Throttles the league-list staleness check (same one-minute tick as the price check).
        private DateTime nextLeagueCheckUtc = DateTime.MinValue;

        // FetchedUtc of the league list the last time we evaluated it — a change means a fresh list
        // arrived, which is the only moment "the saved league disappeared" can newly become true.
        private DateTime lastSeenLeagueListUtc = DateTime.MinValue;

        // Set when the plugin moved itself off a league that vanished from poe.ninja's economyLeagues,
        // so the settings pane can say so instead of silently swapping the user's league. Stored as the
        // two raw names (not a formatted sentence) so the note follows the UI language at draw time.
        private string leagueNoteFrom = string.Empty;
        private string leagueNoteTo = string.Empty;

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");
        private string PriceCachePathname => Path.Join(this.DllDirectory, "config", "prices.json");

        // poe.ninja's economyLeagues list (see NinjaLeagues). League-independent by design — the file
        // name must NOT carry a league, it caches the list of leagues itself.
        private string LeagueCachePathname => Path.Join(this.DllDirectory, "config", "leagues.json");

        // Localization: JSON dictionaries in <plugin>/Localization/<lang-code>.json, keyed by the stable keys
        // used at the call sites. Resolves against GameHelper's selected UI language (OverlayLocalization.
        // CurrentLanguage), falling back to en-US.json and then the English literal passed as `fallback`.
        // Lazy so it's ready even if a Draw* runs before OnEnable. See obsidian fork-mods/runecraft-localization.
        private PluginLocalization? loc;
        private PluginLocalization Loc => this.loc ??= new PluginLocalization(this.DllDirectory);

        // Short helpers: L = plain string, LF = formatted (args). Fallback is the canonical English text, so the
        // plugin still reads correctly with NO json files present (English users need no Localization dir at all).
        private string L(string key, string fallback) => this.Loc.T(key, fallback);
        private string LF(string key, string fallback, params object[] args) => this.Loc.F(key, fallback, args);

        // Metadata substring identifying the persistent monolith device entity (used by the
        // Monolith reward window in RunecraftHelperCore.MonolithRewards.cs).
        private const string MonolithDevicePath = "Expedition2Encounter";

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingPathname))
            {
                var content = File.ReadAllText(this.SettingPathname);
                this.Settings = JsonConvert.DeserializeObject<RunecraftHelperSettings>(content)
                                ?? new RunecraftHelperSettings();
            }

            // League list first: the price fetch below needs a league name that still exists, and the
            // settings combo should have content on the very first frame.
            if (!NinjaLeagues.TryLoadFromDisk(this.LeagueCachePathname, NinjaLeagues.DefaultTtlHours))
            {
                NinjaLeagues.StartRefresh(this.LeagueCachePathname);
            }

            this.MaybeAdoptIndexedLeague();

            var fresh = this.priceCache.TryLoadFromDisk(
                this.PriceCachePathname, this.Settings.CacheTtlMinutes, this.Settings.League);
            if (!fresh)
                this.priceCache.StartRefresh(this.Settings.League, this.PriceCachePathname);
        }

        public override void OnDisable() => this.data.ResetHandle();

        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname)!);
            this.Settings.LastSyncUtc = this.priceCache.LastSyncUtc;
            File.WriteAllText(this.SettingPathname, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
        }

        public override void DrawSettings()
        {
            ImGui.TextWrapped(this.L("settings.intro",
                            "RunecraftHelper: while the in-game Runeshape Combinations panel is open, the " +
                            "poe.ninja Exalted price is drawn on the right edge of each visible reward row. " +
                            "The reward name shown is the game's own (any client language)."));

            ImGui.Spacing();
            ImGui.Separator();

            if(ImGui.CollapsingHeader(this.Loc.Title("settings.poeninja", "poe.ninja settings", "rh_poeninja"))) {
                this.DrawLeaguePicker();
                ImGui.SliderInt(this.L("settings.refresh_interval", "Refresh interval (min)"), ref this.Settings.CacheTtlMinutes, 5, 60);

                // poe.ninja price sync status + manual refresh — common (the price overlay is shared by all features).
                ImGui.Spacing();
                var status = this.priceCache.Status;
                var lastSync = this.priceCache.LastSyncUtc;
                string statusText = status switch
                {
                    PriceSyncStatus.Syncing => this.L("status.syncing", "syncing…"),
                    PriceSyncStatus.Ready => lastSync == DateTime.MinValue
                        ? this.L("status.ready_nodata", "ready (no data yet)")
                        : this.LF("status.updated_ago", "updated {0} ago", FormatRelative(lastSync)),
                    PriceSyncStatus.Error => this.LF("status.error", "error: {0}", this.priceCache.LastError),
                    _ => this.L("status.idle", "idle"),
                };

                ImGui.Text(this.LF("status.label", "Status: {0}", statusText));

                // The single most common pricing failure: a league name the API doesn't know (typically a
                // web slug), which answers 200 with an empty body. PriceCache reports it verbatim (it has
                // no localization access), so the localized explanation lives here.
                if (status == PriceSyncStatus.Error &&
                    this.priceCache.LastError.Contains("returned 0 rows", StringComparison.Ordinal))
                {
                    ImGui.TextWrapped(this.L("status.zero_rows",
                        "poe.ninja answered, but has no rows for this league. Check the league name: it must be\n" +
                        "the API name with spaces (\"Runes of Aldur\"), not the web slug (\"runesofaldur\")."));
                }

                ImGui.Text(this.LF("status.items_cached", "Items cached: {0}", this.priceCache.PriceCount));
                if (this.priceCache.DivineToExaltedRate > 0)
                    ImGui.Text(this.LF("status.divine_rate", "1 Divine = {0:F2} Exalted", this.priceCache.DivineToExaltedRate));

                ImGui.BeginDisabled(status == PriceSyncStatus.Syncing);
                if (ImGui.Button(this.L("settings.refresh_now", "Refresh now")))
                    this.priceCache.StartRefresh(this.Settings.League, this.PriceCachePathname);
                ImGui.EndDisabled();
            }

            ImGui.Spacing();
            if (!ImGui.BeginTabBar("rh_settings_tabs"))
                return;

            if (ImGui.BeginTabItem(this.Loc.Title("tab.monoliths", "Runestone monoliths", "rh_tab_monoliths")))
            {
                ImGui.Spacing();

                ImGui.TextDisabled(this.L("mono.map_value_hint", "Paints each monolith's best value (ex) on the large-map overlay"));
                ImGui.Checkbox(this.L("mono.draw_on_map", "Draw value on map overlay"), ref this.Settings.DrawMonolithValueOnMap);
                if (this.Settings.DrawMonolithValueOnMap)
                {
                    ImGui.Indent();
                    ImGui.Checkbox(this.L("mono.show_holes_on_map", "Show socket count"), ref this.Settings.ShowHoleCountOnMap);
                    ImGui.TextDisabled(this.L("mono.show_holes_hint", "Prefixes the label with the socket count: \"[5] 49 ex\""));
                    ImGui.Spacing();
                    ImGui.Checkbox(this.L("mono.chosen_rune_on_map", "Name the committed rune"),
                                   ref this.Settings.ShowChosenRuneOnMap);
                    ImGui.TextDisabled(this.L("mono.chosen_rune_hint",
                        "A monolith whose chosen recipe is not its best-paying one was taken for the rune,\n" +
                        "so the label names that rune instead of a price that undersells it: \"[5] Opulent\".\n" +
                        "A monolith sealed by a currency reroll shows both, since neither can change any\n" +
                        "more and its recipe was force-picked at random: \"[5] 49 ex | Opulent\"."));
                    ImGui.Unindent();
                }

                ImGui.Spacing();

                // Just the toggle — which runes are worth showing comes from the rune-chain weight table
                // (Expedition tab), so there is no second rune list to keep in sync with it.
                ImGui.Checkbox(this.L("mono.show_glow_runes", "Show glow runes"), ref this.Settings.ShowGlowRunes);
                if (this.Settings.ShowGlowRunes)
                    ImGui.TextDisabled(this.L("mono.glow_hint",
                        "Labels a monolith on the large map with the rune(s) it would propagate from its gold\n" +
                        "socket, best first, joined by \" | \". Only runes the rune-chain table values above\n" +
                        "1.00 are shown — a monolith with nothing worth propagating stays unlabelled."));

                ImGui.Separator();
                ImGui.Spacing();

                ImGui.Checkbox(this.L("mono.show_rewards", "Show monolith reward window"), ref this.Settings.ShowMonolithRewards);
                if (this.Settings.ShowMonolithRewards)
                {
                    // Price overlay controls live here — they tint / position the per-recipe price text drawn on the
                    // in-game Runeshape Combinations panel (the monolith reward overlay).
                    int colorMode = (int)this.Settings.ColorMode;
                    // Combo items are null-separated for ImGui; keep the \0 joins in C# and localize each item on
                    // its own key (avoids fragile \0 escapes inside the JSON dictionaries).
                    string priceItems = this.L("mono.price_off", "Off") + "\0" +
                                        this.L("mono.price_relative", "Relative (vs. median on screen)") + "\0" +
                                        this.L("mono.price_absolute", "Absolute (Exalted thresholds)") + "\0";
                    if (ImGui.Combo(this.L("mono.price_color", "Price color"), ref colorMode, priceItems))
                        this.Settings.ColorMode = (RewardColorMode)colorMode;

                    ImGui.SliderFloat(this.L("mono.price_x", "Price X offset"), ref this.Settings.OverlayXOffset, -400f, 400f, "%.0f px");

                    ImGui.SliderFloat(this.L("mono.hide_under", "Hide rewards under (ex)"), ref this.Settings.MonolithRewardsMinExalted, 0f, 50f, "%.0f ex");

                    ImGui.InputFloat(this.L("mono.highlight_threshold", "Highlight threshold (ex)"), ref this.Settings.MonolithHighlightThreshold, 1f, 10f, "%.0f");
                    if (this.Settings.MonolithHighlightThreshold < 0f) this.Settings.MonolithHighlightThreshold = 0f;
                    ImGui.TextDisabled(this.L("mono.highlight_threshold_hint",
                        "Tints a monolith's header by its best reward value: green at/above the\n" +
                        "threshold, yellow from 0.6× up to it, none below. 0 = off (use Price color)."));
                }

                //ImGui.Checkbox("Show monolith debug window", ref this.Settings.ShowWindow);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem(this.Loc.Title("tab.expedition", "Expedition", "rh_tab_expedition")))
            {
                ImGui.Spacing();

                ImGui.TextDisabled(this.L("exp.planner_caption", "Explosive-chain route planner"));
                ImGui.Checkbox(this.L("exp.show_planner", "Show route planner"), ref this.Settings.ShowExpeditionPlanner);
                if (this.Settings.ShowExpeditionPlanner)
                {
                    ImGui.TextDisabled(this.L("exp.planner_hint", "A planner window appears while the in-game explosive HUD is visible"));

                    // Run hotkey. Kept next to the planner toggle rather than on a general "input" page: it is
                    // meaningless unless the planner is on, and the key only does anything inside an expedition.
                    ImGui.Checkbox(this.L("exp.run_hotkey", "Run hotkey"), ref this.Settings.ExpPlannerRunHotkeyEnabled);
                    if (this.Settings.ExpPlannerRunHotkeyEnabled)
                    {
                        ImGui.Indent();
                        ImGui.SetNextItemWidth(220f);
                        ImGuiHelper.NonContinuousEnumComboBox(this.L("exp.run_hotkey_key", "Key"), ref this.Settings.ExpPlannerRunHotkey);
                        ImGui.TextDisabled(this.L("exp.run_hotkey_hint",
                            "Rebuilds the route without the mouse, and works while the planner window is\n" +
                            "collapsed. It listens only during an expedition, before the detonator is\n" +
                            "pressed, so a key the game uses elsewhere (Shift) is usually fine here."));
                        ImGui.Unindent();
                    }
                    if(ImGui.CollapsingHeader(this.Loc.Title("exp.reward_profile", "Reward / target profile", "rh_exp_reward"))) {
                        this.DrawExpeditionTargetProfileSettings();
                    }

                    if(ImGui.CollapsingHeader(this.Loc.Title("exp.buff_profile", "Relic buff profile", "rh_exp_buff"))) {
                        this.DrawExpeditionBuffProfileSettings();
                    }

                    // Rune-chain valuation is a route-planning input (it values the chain of monsters the
                    // explosives unearth), so it lives with the planner and is gated on it.
                    this.DrawRuneChainSection();
                }

                // Separator sits outside the planner gate so Debug is always set off from the section above
                // it, planner on or off.
                ImGui.Separator();
                ImGui.Spacing();

                if (ImGui.CollapsingHeader(this.Loc.Title("common.debug", "Debug", "rh_exp_debug")))
                {
                    //ImGui.Checkbox("Show Expedition debug window", ref this.Settings.ShowExpeditionDebug);
                    ImGui.Checkbox(this.L("exp.show_grid_value", "Show grid value"), ref this.Settings.ShowExpeditionGridValue);
                    //ImGui.Checkbox("Show path blockers (gates)", ref this.Settings.ShowExpeditionGates);
                    //if (this.Settings.ShowExpeditionGates)
                    //{
                    //    ImGui.TextDisabled("Paints, on the large map (Tab), the footprint of each TriggerableBlockage\n" +
                    //        "terrain object — the hole it punches in the walkable grid. Red = still blocking,\n" +
                    //        "green dot = open. Visualization + route now uses blast-opened paths (WIP).");
                    //    ImGui.Indent();
                    //    ImGui.SetNextItemWidth(160);
                    //    ImGui.SliderInt("flood max radius", ref this.Settings.ExpGateFloodMaxRadius, 5, 120);
                    //    ImGui.SetNextItemWidth(160);
                    //    ImGui.SliderInt("flood max cells", ref this.Settings.ExpGateFloodMaxCells, 100, 8000);
                    //    ImGui.SetNextItemWidth(160);
                    //    ImGui.SliderInt("disk fallback radius", ref this.Settings.ExpGateDiskRadius, 2, 40);
                    //    ImGui.TextDisabled("Tune until the red footprint covers the blocker (re-floods live).");
                    //    ImGui.Unindent();
                    //}

                    //ImGui.Checkbox("Show weight heatmap (all)", ref this.Settings.ShowExpeditionHeatmap);
                    //ImGui.Checkbox("Show marker heatmap (non-monolith)", ref this.Settings.ShowExpeditionHeatmapMarkers);
                    //if (this.Settings.ShowExpeditionHeatmap || this.Settings.ShowExpeditionHeatmapMarkers)
                    //{
                    //    ImGui.Indent();
                    //    ImGui.SetNextItemWidth(160);
                    //    ImGui.SliderInt("heatmap radius", ref this.Settings.ExpHeatmapRadius, 20, 200);
                    //    ImGui.TextDisabled("Dumps expedition_inventory.txt.");
                    //    ImGui.Unindent();
                    //}

                    ImGui.Checkbox(this.L("exp.show_spine", "Show route spine (Router)"), ref this.Settings.ShowExpeditionSpine);
                    if (this.Settings.ShowExpeditionSpine)
                        ImGui.TextDisabled(this.L("exp.spine_hint",
                            "Large map (Tab): draws the Router's strict-spine polyline (cyan) — the path\n" +
                            "walked (detonator → anchors), shown separately from the charge placements."));

                    ImGui.Checkbox(this.L("exp.log_planner", "Log planner decisions"), ref this.Settings.ExpLogPlanner);
                    if (this.Settings.ExpLogPlanner)
                    {
                        ImGui.TextDisabled(this.L("exp.log_hint",
                            "Writes a full decision trace on each Run (every candidate, its score,\n" +
                            "rejections, gate openings, final pick) to expedition_planner_log.txt in the\n" +
                            "plugin folder. For debugging why the route chose a path."));
                        if (this.expLogLines > 0)
                        {
                            ImGui.TextDisabled(this.LF("exp.log_lines", "planner log: {0} lines", this.expLogLines));
                            ImGui.SameLine();
                            if (ImGui.SmallButton(this.L("exp.open_log", "open log")))
                            {
                                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(this.expLogPath) { UseShellExecute = true }); }
                                catch { /* ignore */ }
                            }

                            ImGui.SameLine();
                            if (ImGui.SmallButton(this.L("exp.copy_path", "copy path"))) ImGui.SetClipboardText(this.expLogPath);
                        }
                    }
                }

                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        // League selector. Filled from poe.ninja's economyLeagues (NinjaLeagues), grouped by the
        // `hardcore` flag, with a free-text escape hatch for league-launch day (when the new league
        // isn't in index-state yet).
        //
        // Deliberately NOT ImGuiHelper.IEnumerableComboBox: that helper renders entries as
        // "0:Runes of Aldur" (index prefix), which is a core debug idiom, not user-facing UI.
        // Every label goes through Loc.Label/a literal "##id" so the ImGui item ID stays stable when
        // the GameHelper UI language changes.
        private void DrawLeaguePicker()
        {
            if (this.Settings.UseCustomLeague)
            {
                if (ImGui.InputText(this.Loc.Label("settings.league", "League", "RhLeagueInput"), ref this.Settings.League, 64))
                {
                    this.Settings.LeaguePinned = true;
                }

                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    this.priceCache.StartRefresh(this.Settings.League, this.PriceCachePathname);
                }

                ImGui.TextDisabled(this.L("settings.custom_league_hint",
                    "Enter poe.ninja's API name, with spaces (\"Runes of Aldur\") — not the web slug\n" +
                    "(\"runesofaldur\"), which the API answers with an empty result."));
            }
            else
            {
                // Preview is the RAW saved value, so the user sees what will be sent even before the
                // list has loaded (or when the saved league isn't in it at all).
                var softcore = new List<NinjaLeague>();
                var hardcore = new List<NinjaLeague>();
                foreach (var name in NinjaLeagues.ComboItems(this.Settings.League))
                {
                    var lg = NinjaLeagues.Resolve(name);
                    (lg.Hardcore ? hardcore : softcore).Add(lg);
                }

                void Group(string header, List<NinjaLeague> items)
                {
                    if (items.Count == 0)
                    {
                        return;
                    }

                    ImGui.SeparatorText(header);
                    foreach (var lg in items)
                    {
                        var selected = string.Equals(lg.Name, this.Settings.League, StringComparison.OrdinalIgnoreCase);
                        if (ImGui.IsWindowAppearing() && selected)
                        {
                            ImGui.SetScrollHereY();
                        }

                        if (ImGui.Selectable($"{NinjaLeagues.LabelOf(lg)}##lg_{lg.Name}", selected) && !selected)
                        {
                            this.Settings.League = lg.Name;
                            this.Settings.LeaguePinned = true;
                            this.leagueNoteFrom = string.Empty;
                            this.leagueNoteTo = string.Empty;
                            this.priceCache.StartRefresh(this.Settings.League, this.PriceCachePathname);
                        }
                    }
                }

                if (ImGui.BeginCombo(this.Loc.Label("settings.league", "League", "RhLeagueCombo"), this.Settings.League))
                {
                    Group(this.L("settings.league_softcore", "Softcore"), softcore);
                    Group(this.L("settings.league_hardcore", "Hardcore"), hardcore);
                    ImGui.EndCombo();
                }

                ImGui.TextDisabled(this.L("settings.league_hint",
                    "Prices are fetched for exactly this poe.ninja league."));
            }

            ImGui.Checkbox(
                this.Loc.Label("settings.custom_league", "Type the league name manually", "RhCustomLeague"),
                ref this.Settings.UseCustomLeague);

            var listStatus = NinjaLeagues.Status;
            ImGui.BeginDisabled(listStatus == PriceSyncStatus.Syncing);
            if (ImGui.Button(this.Loc.Label("settings.refresh_leagues", "Refresh league list", "RhRefreshLeagues")))
            {
                NinjaLeagues.StartRefresh(this.LeagueCachePathname);
            }

            ImGui.EndDisabled();

            string listText;
            if (listStatus == PriceSyncStatus.Syncing)
            {
                listText = this.L("settings.leagues_loading", "loading league list…");
            }
            else if (listStatus == PriceSyncStatus.Error)
            {
                listText = NinjaLeagues.IsLoaded
                    ? this.LF("settings.leagues_offline_cached", "offline — using cached list ({0} old)", FormatRelative(NinjaLeagues.FetchedUtc))
                    : this.L("settings.leagues_offline_builtin", "offline — using built-in list");
            }
            else if (NinjaLeagues.IsLoaded)
            {
                listText = this.LF("settings.leagues_ok", "{0} leagues, updated {1} ago", NinjaLeagues.All.Count, FormatRelative(NinjaLeagues.FetchedUtc));
            }
            else
            {
                listText = this.L("settings.leagues_offline_builtin", "offline — using built-in list");
            }

            ImGui.SameLine();
            ImGui.TextDisabled(listText);

            if (!string.IsNullOrEmpty(this.leagueNoteTo))
            {
                ImGui.TextWrapped(this.LF(
                    "settings.league_adopted",
                    "League \"{0}\" is gone from poe.ninja; switched to \"{1}\".",
                    this.leagueNoteFrom,
                    this.leagueNoteTo));
            }
        }

        public override void DrawUI()
        {
            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                return;
            }

            this.MaybeAutoRefreshPrices();

            // When neither the game nor GameHelper is the foreground window the game hides its
            // panels; our overlay must follow suit, otherwise the price text floats over the
            // desktop / other apps (the game stays InGameState while alt-tabbed out).
            if (!Core.Process.Foreground &&
                System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle != GetForegroundWindow())
            {
                return;
            }

            if (!this.data.EnsureProcess()) return;

            // Local co-op state first: both the panel walk below and every large-map overlay need it,
            // and resolving it costs an entity scan -- so it happens exactly once per frame.
            bool panelOpen = this.data.BeginFrame(this.Settings.AutoDetectCoopMode ? null : this.Settings.EnableCoopMode);

            // Monolith windows (rewards list + per-monolith debug dump). Both are driven by the same
            // scan inside DrawMonolithRewards; ShowWindow now opens the monolith debug window. The
            // locked-recipe highlight also needs the scan (to know each nearby station's locked recipe).
            bool wantLockHighlight = panelOpen && this.Settings.HighlightLockedRecipeInPanel;
            if (this.Settings.ShowMonolithRewards || this.Settings.ShowWindow ||
                this.Settings.DrawMonolithValueOnMap || this.Settings.ShowGlowRunes || wantLockHighlight)
                this.DrawMonolithRewards(panelOpen);

            // Which monolith's panel is open? Distance is NOT a discriminator — several monoliths can sit
            // together and any be opened from one spot. The open monolith's station carries a panel-open
            // listener (read in the scan); if that monolith is also sealed, take its locked recipe metaId.
            if (wantLockHighlight)
            {
                this.ResolveLockedPanelReward();
            }
            else
            {
                this.lockedPanelMetaId = string.Empty;
                this.lockedPanelName = string.Empty;
            }

            // Expedition planner (WIP) — runs independently of the Runeshape Combinations panel, so do it
            // before the panel-open early-return below.
            if (this.Settings.ShowExpeditionDebug || this.Settings.ShowExpeditionGridValue ||
                this.Settings.ShowExpeditionPlanner || this.Settings.ShowExpeditionGates ||
                this.Settings.ShowExpeditionProps ||
                this.Settings.ShowExpeditionHeatmap || this.Settings.ShowExpeditionHeatmapMarkers)
                this.ExpeditionTick();

            if (!panelOpen)
            {
                return;
            }

            this.data.RefreshRecipes();
            if (this.data.Recipes.Count == 0) return;

            this.DrawOverlay();
        }

        // ── Price refresh polling ─────────────────────────────────────────

        // Cheap once-a-minute poll: if the cache is older than the configured TTL and no sync is
        // already in flight, kick one off. The first refresh after OnEnable is initiated there;
        // this only handles long-lived sessions where the TTL eventually expires.
        private void MaybeAutoRefreshPrices()
        {
            var now = DateTime.UtcNow;
            if (now < this.nextAutoRefreshCheckUtc) return;
            this.nextAutoRefreshCheckUtc = now.AddMinutes(1);

            // League list ages on its own (12h) clock, independent of the price TTL.
            if (now >= this.nextLeagueCheckUtc)
            {
                this.nextLeagueCheckUtc = now.AddMinutes(1);
                var wasLoaded = NinjaLeagues.IsLoaded;
                var listAt = NinjaLeagues.FetchedUtc;

                if (NinjaLeagues.IsStale && NinjaLeagues.Status != PriceSyncStatus.Syncing)
                {
                    NinjaLeagues.StartRefresh(this.LeagueCachePathname);
                }
                else if (NinjaLeagues.IsLoaded &&
                         (!wasLoaded || listAt != this.lastSeenLeagueListUtc) &&
                         !this.Settings.LeaguePinned &&
                         !this.Settings.UseCustomLeague &&
                         !NinjaLeagues.Contains(this.Settings.League))
                {
                    // The list just changed under us and the saved league is no longer offered.
                    this.MaybeAdoptIndexedLeague();
                }

                this.lastSeenLeagueListUtc = NinjaLeagues.FetchedUtc;
            }

            if (this.priceCache.Status == PriceSyncStatus.Syncing) return;
            var ttl = TimeSpan.FromMinutes(Math.Max(1, this.Settings.CacheTtlMinutes));
            if (this.priceCache.LastSyncUtc != DateTime.MinValue && now - this.priceCache.LastSyncUtc < ttl) return;

            this.priceCache.StartRefresh(this.Settings.League, this.PriceCachePathname);
        }

        // One-time, opt-out-able migration: if the user never picked a league themselves and the one
        // we have saved is gone from poe.ninja's economyLeagues (new league launched), move to the
        // league poe.ninja itself defaults to and re-fetch prices. A user with a league that still
        // exists only gets LeaguePinned set — nothing else changes for them.
        //
        // `Indexed` is used ONLY here (default picking); it does not mean "has economy data".
        private void MaybeAdoptIndexedLeague()
        {
            if (this.Settings.LeaguePinned || this.Settings.UseCustomLeague)
            {
                return;
            }

            // Built-in fallback only (no network, no cache): we can't tell whether the saved league is
            // gone or merely unseen, so do nothing and retry on a later tick.
            if (!NinjaLeagues.IsLoaded)
            {
                return;
            }

            this.lastSeenLeagueListUtc = NinjaLeagues.FetchedUtc;

            if (NinjaLeagues.Contains(this.Settings.League))
            {
                this.Settings.LeaguePinned = true;
                return;
            }

            if (!NinjaLeagues.TryPickDefault(out var picked) ||
                string.Equals(picked, this.Settings.League, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var previous = this.Settings.League;
            this.Settings.League = picked;
            this.Settings.LeaguePinned = true;
            this.leagueNoteFrom = previous;
            this.leagueNoteTo = picked;
            this.priceCache.StartRefresh(this.Settings.League, this.PriceCachePathname);
        }


        // Scratch list of resolved rows, rebuilt each frame (kept as a field to avoid per-frame allocs).
        // Locked = this row is the sealed monolith's locked-in recipe (gold-bordered).
        // Two INDEPENDENT signals per row, deliberately not merged into one number:
        //   BestPrice — highest reward price (green frame, unchanged behaviour);
        //   BestRune  — this row's recipe would drop the best-valued rune on the monolith's gold
        //               (propagating) socket → amber frame around the rune name, no figures.
        // A row can carry either, both, or neither; the player weighs price against chain themselves.
        private readonly List<(Vector2 Pos, Vector2 Size, double Total, bool Priced, bool Locked, string Rune, bool BestPrice, bool BestRune, uint RuneColor)> overlayRows = new();

        // Priced rows for the current frame (RowAddress + total), built BEFORE geometry is resolved so
        // the Relative-mode median is computed over the full priced set, independent of whether any
        // individual row's screen geometry read succeeds this frame. Locked: see overlayRows.
        // RuneMult = the propagated rune's effective loot multiplier (1.0 = none / no rune), the ranking
        // key for the BestRune frame. ChainRune distinguishes a chain-resolved propagating rune (tinted by
        // its class) from the older glow-rune SCOUTING label, which keeps its plain amber.
        // One panel row's overlay content. Priced says whether Total means anything: a row whose reward has
        // no poe.ninja price still belongs here, because the RUNE it would propagate is knowledge of its own
        // and does not come from the price. Tying the two together hid the rune on every unpriced row -- and
        // on a panel of nothing but unpriced rewards (a rune-reward panel) it hid the whole overlay.
        private readonly List<(IntPtr Addr, double Total, bool Priced, bool Locked, string Rune, double RuneMult, bool ChainRune)> rowScratch = new();

        private const uint ColorWhite = 0xFFFFFFFFu;
        private const uint ColorGreen = 0xFF55FF55u;
        private const uint ColorYellow = 0xFF55FFFFu;
        private const uint ColorRed = 0xFF4040FFu;
        private const uint ColorShadow = 0xCC000000u;
        private const uint ColorPriceBg = 0xE6000000u; // 90%-opaque black plate behind the price text
        private const uint ColorGold = 0xFF00D7FFu;     // gold border on the sealed monolith's locked row
        private const uint ColorGlowRune = 0xFF4DCCFFu;  // amber — watched-rune name after the price (matches the map label)
        // Rune-chain tinting of that name, so "no good rune here" is distinguishable from "not working"
        // without printing a single figure. Amber (above) = gains loot down the chain; grey = pure danger,
        // no loot effect (most runes, and any rune absent from the weight table); red = a net cost to
        // propagate (Wisdom's experience-only).
        private const uint ColorRuneNeutral = 0xFF9A9A9Au;

        // Reward metaId of the locked recipe for the sealed monolith the open panel belongs to (the
        // closest monolith). Set each frame in DrawUI; a visible panel row whose MetaId matches gets a
        // gold border. Empty = not a sealed monolith / highlight disabled → no border.
        private string lockedPanelMetaId = string.Empty;
        // Reward NAME of that locked recipe — the fallback match key. Rune/SoulCore rewards read an
        // empty BaseItemType.Id (so MetaId is blank for the whole rune panel); the localized name is the
        // only identity shared between the offline recipe catalog and the live panel rows for them.
        private string lockedPanelName = string.Empty;
        // Alpha for the plate behind the monolith price on the large-map overlay. Matches the LootTracker
        // map/hideout bars (their BarOpacity default); the plate uses the theme's WindowBg colour at this
        // alpha, computed live in DrawMonolithMapLabels.
        private const float MonolithMapBgAlpha = 0.55f;

        private void DrawOverlay()
        {
            this.overlayRows.Clear();

            // 1) Resolve prices first (lock-guarded, stable). The Relative-mode median is computed over
            //    this full priced set — NOT over the rows whose geometry happens to resolve this frame —
            //    so a transient geometry read miss can't shift the colour thresholds and flip every
            //    row green/yellow/red.
            this.rowScratch.Clear();
            foreach (var r in this.data.Recipes)
            {
                bool priced = this.TryGetRecipePrice(in r, out var unit);

                // Match the locked row on metaId when it's available, else fall back to the reward
                // name (rune/SoulCore rewards have a blank live MetaId -- see lockedPanelName).
                bool locked =
                    (this.lockedPanelMetaId.Length > 0 &&
                     string.Equals(r.MetaId, this.lockedPanelMetaId, StringComparison.Ordinal)) ||
                    (this.lockedPanelName.Length > 0 &&
                     string.Equals(r.Name, this.lockedPanelName, StringComparison.Ordinal));
                // Watched rune this recipe would place on the open monolith's glowing socket (empty if none).
                string rune = this.GlowRuneLabelForRecipe(r.Id);
                // Rune-chain: the gold socket is a POSITION, so we know which rune this recipe would
                // propagate even before the player picks anything. Its label wins over the scouting one
                // (it names the rune that actually propagates, not merely a watched one).
                double runeMult = 1.0;
                bool chainRune = this.TryGetPropagatedRuneForRecipeId(
                    r.Id, out var pRune, out var pMult, out var pTaken);
                if (chainRune)
                {
                    // Spell out WHY a strong-looking rune is drawn plain: it is already propagating in
                    // this chain (locked in on another monolith, or on one detonated earlier), and the
                    // same runeshape modifier does not stack with itself.
                    rune = pTaken
                        ? pRune + " " + this.L("panel.rune_taken", "(taken)")
                        : pRune;
                    runeMult = pMult;
                }

                // A row earns its place with EITHER piece of information. The rune matters most exactly
                // where the price is missing: league runeshape rewards carry no poe.ninja price at all, so
                // the panel the player is standing in front of was the one telling them nothing.
                if (!priced && string.IsNullOrEmpty(rune)) continue;
                this.rowScratch.Add((r.RowAddress, priced ? unit * Math.Max(1, r.Count) : 0.0,
                                     priced, locked, rune, runeMult, chainRune));
            }

            if (this.rowScratch.Count == 0) return;

            // Best PRICE (green frame below) — the highest-priced offered row, computed over the full priced
            // set so it is independent of which rows' geometry resolves this frame.
            double bestTotal = double.NegativeInfinity;
            foreach (var p in this.rowScratch) if (p.Priced && p.Total > bestTotal) bestTotal = p.Total;

            // Best RUNE (amber frame around the rune name) — the strongest rune any offered row can drop on
            // the gold socket. Only a rune that actually gains loot qualifies (> 1.0), so a panel where the
            // only propagatable rune is Wisdom (multiplier below 1) frames nothing. Ties frame all.
            double bestRuneMult = 1.0;
            foreach (var p in this.rowScratch) if (p.RuneMult > bestRuneMult) bestRuneMult = p.RuneMult;

            double median = 0;
            if (this.Settings.ColorMode == RewardColorMode.Relative)
                median = MedianOf(this.rowScratch);

            // 2) Resolve each row's screen geometry, falling back to its last-good (pos, size) for a few
            //    frames on a read miss so the price doesn't blink out or teleport on a single bad read.
            foreach (var (addr, total, priced, locked, rune, runeMult, chainRune) in this.rowScratch)
            {
                if (!this.data.TryResolveRowGeometry(addr, out var pos, out var size)) continue;
                bool bestPrice = priced && total >= bestTotal && bestTotal > double.NegativeInfinity;
                bool bestRune = bestRuneMult > 1.0 && runeMult >= bestRuneMult;
                // A scouting-only label keeps its plain amber; a chain-resolved rune is tinted by class.
                uint runeColor = !chainRune ? ColorGlowRune
                    : runeMult > 1.0 ? ColorGlowRune
                    : runeMult < 1.0 ? ColorRed
                    : ColorRuneNeutral;
                this.overlayRows.Add((pos, size, total, priced, locked, rune, bestPrice, bestRune, runeColor));
            }
            if (this.overlayRows.Count == 0) return;

            // Draw at an explicit per-row pixel size via the font-size AddText overload, rather than
            // mutating the shared font's global Scale per iteration (that leaks ImGui font state
            // between rows and makes the size flip-flop). The ambient font size is read once and used
            // only to scale the measured text width.
            var drawList = ImGui.GetForegroundDrawList();
            var font = ImGui.GetFont();
            float ambient = ImGui.GetFontSize();

            // Resolve the scroll viewport's screen rect — the fixed clip window (fp 0x00502EF7, the
            // recipes-container's grandparent; see docs/re-findings.md §3). Rows scrolled out of this
            // window still report IsVisible=true (the game clips them with a scissor rect, not the
            // flag), so we drop any row whose vertical centre falls outside it. We clip only vertically:
            // the X position is the user's to set via Price X offset, so it may intentionally sit
            // outside the frame. If the viewport can't be resolved this frame, fall back to no clip.
            Vector2 vpPos = default, vpSize = default;
            bool haveClip = this.data.TryGetViewport(out vpPos, out vpSize);
            float clipTop = haveClip ? vpPos.Y : 0f;
            float clipBottom = haveClip ? vpPos.Y + vpSize.Y : 0f;

            foreach (var row in this.overlayRows)
            {
                // Vertical clip: drop rows whose centre is outside the viewport (scrolled off-list).
                if (haveClip)
                {
                    float centreY = row.Pos.Y + row.Size.Y * 0.5f;
                    if (centreY < clipTop || centreY > clipBottom) continue;
                }

                // Scale the text to the row height so it reads at any UI scale.
                float fontPx = Math.Clamp(row.Size.Y * 0.5f, 12f, 40f);
                float k = fontPx / ambient;
                string text = row.Priced ? FormatExalted(row.Total) : string.Empty;

                // An unpriced row occupies no width at the price anchor, so the rune plate below slides into
                // the place the price box would have held -- the row's right end, where the eye already is.
                var ts = row.Priced ? ImGui.CalcTextSize(text) * k : Vector2.Zero;
                float lineH = ts.Y > 0f ? ts.Y : ImGui.CalcTextSize("0").Y * k;
                float padding = 6f * k;
                float x = row.Pos.X + row.Size.X - ts.X - padding + this.Settings.OverlayXOffset;
                float y = row.Pos.Y + (row.Size.Y - lineH) * 0.5f;
                var at = new Vector2(x, y);
                var bgPad = new Vector2(4f * k, 2f * k);

                if (row.Priced)
                {
                    uint color = this.PickColor(row.Total, median);
                    drawList.AddRectFilled(at - bgPad, at + ts + bgPad, ColorPriceBg, 3f * k);

                    // Best PRICE: green frame. Drawn as an OUTER ring (offset beyond the gold box) so it never
                    // overlaps the locked-recipe gold frame -- when the best row IS the locked row you see green
                    // outside + gold inside; otherwise each ring sits on its own row.
                    if (row.BestPrice)
                    {
                        var gp = bgPad + new Vector2(2f * k, 2f * k);
                        drawList.AddRect(at - gp, at + ts + gp, ColorGreen, 4f * k, ImDrawFlags.None, 2f * k);
                    }

                    if (row.Locked)
                    {
                        // Sealed monolith: ring the locked-in recipe's price box in gold so it's obvious
                        // which of the listed combinations the monolith will actually produce.
                        drawList.AddRect(at - bgPad, at + ts + bgPad, ColorGold, 3f * k, ImDrawFlags.None, 2f * k);
                    }

                    drawList.AddText(font, fontPx, at + new Vector2(1f, 1f), ColorShadow, text);
                    drawList.AddText(font, fontPx, at, color, text);
                }

                // Glow-rune label: this recipe places a watched / propagating rune on the monolith's gold
                // socket — write its NAME AFTER the price, on its own transparent plate (same style as the
                // price box). No figures here on purpose: price and chain are two separate decisions, and
                // mixing them into one number hid which was which.
                if (!string.IsNullOrEmpty(row.Rune))
                {
                    var rts = ImGui.CalcTextSize(row.Rune) * k;
                    var rat = new Vector2(at.X + ts.X + bgPad.X + (8f * k), y);
                    drawList.AddRectFilled(rat - bgPad, rat + rts + bgPad, ColorPriceBg, 3f * k);

                    // Best rune: ring the NAME plate in the rune text's own colour, mirroring the green
                    // price ring. Green says "most valuable reward", amber says "strongest chain rune" —
                    // the two can land on different rows, which is exactly the trade-off to see.
                    if (row.BestRune)
                        drawList.AddRect(rat - bgPad, rat + rts + bgPad, ColorGlowRune, 3f * k, ImDrawFlags.None, 2f * k);
                    else if (row.Locked && !row.Priced)
                        drawList.AddRect(rat - bgPad, rat + rts + bgPad, ColorGold, 3f * k, ImDrawFlags.None, 2f * k);

                    drawList.AddText(font, fontPx, rat + new Vector2(1f, 1f), ColorShadow, row.Rune);
                    drawList.AddText(font, fontPx, rat, row.RuneColor, row.Rune);
                }
            }
        }
        private uint PickColor(double total, double median)
        {
            switch (this.Settings.ColorMode)
            {
                case RewardColorMode.Absolute:
                    if (total >= 5.0) return ColorGreen;
                    if (total < 0.5) return ColorRed;
                    return ColorYellow;
                case RewardColorMode.Relative:
                    if (median <= 0) return ColorWhite;
                    double ratio = total / median;
                    if (ratio >= 1.3) return ColorGreen;
                    if (ratio <= 0.7) return ColorRed;
                    return ColorYellow;
                default:
                    return ColorWhite;
            }
        }

        // Median of the PRICED rows only -- the relative-colour thresholds compare prices, and an unpriced
        // row's Total is 0, which would drag the median down and tint the real prices green.
        private static double MedianOf(
            List<(IntPtr Addr, double Total, bool Priced, bool Locked, string Rune, double RuneMult, bool ChainRune)> rows)
        {
            var list = new List<double>(rows.Count);
            foreach (var r in rows) if (r.Priced) list.Add(r.Total);
            if (list.Count == 0) return 0;
            var arr = list.ToArray();
            Array.Sort(arr);
            int n = arr.Length;
            return n % 2 == 1 ? arr[n / 2] : (arr[n / 2 - 1] + arr[n / 2]) * 0.5;
        }
        private static string LastMetaSegment(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            int slash = path.LastIndexOf('/');
            return slash >= 0 ? path[(slash + 1)..] : path;
        }


        // Price for a reward, by priority:
        //   0) uncut gems        — handled separately (see below): strictly dds-art + level, where
        //        the level is the metaId's trailing digits ("SkillGemUncut19" → 19). No fall-through.
        //   1) metaId            — exact BaseItemType.Id (Regal tier families: …/…2/…3).
        //   2a) dds-art + level  — for leveled shared-icon currency (Thaumaturgic Flux): the icon is
        //        shared across levels, so we must pin the level (parsed from "…Level<n>"); we do NOT
        //        fall through to the bare dds-art here — it would return some arbitrary level's price.
        //   2b) dds-art          — for non-leveled distinct-icon families (Jeweller's …01/02/03).
        //   3) English name      — from the offline catalog (poe.ninja keys some items, e.g. logbooks,
        //        by NAME, and their metaId/dds miss); language-independent.
        //   4) localized name    — English clients / unmapped.
        private bool TryGetRecipePrice(in Recipe r, out double unit)
        {
            // Uncut gems (Skill/Support/Spirit) reuse ONE icon per family; the level is the metaId's
            // trailing digits with no "Level" marker. Try dds-art + level first (e.g. "UncutSkillGemBuff"
            // + 19), then fall back to the metaId→English-name path, which is level-SPECIFIC (the catalog
            // name carries "(Level 19)") and language-independent — this rescues the gem when the live
            // dds-art read comes back empty (offset drift) or its art id differs from poe.ninja's. We must
            // NOT fall through to the BARE dds-art key, which holds an arbitrary level's price.
            if (IsUncutGem(r.MetaId))
            {
                int gemLevel = UncutGemLevel(r.MetaId);
                if (gemLevel < 0) { unit = 0; return false; }   // base/quest variant — not tradable
                if (!string.IsNullOrEmpty(r.DdsArt) &&
                    this.priceCache.TryGetPriceByArtId(r.DdsArt + gemLevel.ToString(), out unit) && unit > 0)
                    return true;
                if (this.TryPriceByMetaEnglish(r.MetaId, out unit)) return true;
                unit = 0;
                return false;
            }

            if (!string.IsNullOrEmpty(r.MetaId) && this.priceCache.TryGetPriceByArtId(r.MetaId, out unit) && unit > 0)
                return true;

            int level = LevelFromMetaId(r.MetaId);
            if (level >= 0)
            {
                if (!string.IsNullOrEmpty(r.DdsArt) &&
                    this.priceCache.TryGetPriceByArtId(r.DdsArt + level.ToString(), out unit) && unit > 0)
                    return true;
            }
            else if (!string.IsNullOrEmpty(r.DdsArt) && this.priceCache.TryGetPriceByArtId(r.DdsArt, out unit) && unit > 0)
            {
                return true;
            }

            // English-name fallback: poe.ninja keys some items (notably Expedition logbooks) by display
            // NAME, not metaId/dds. The live panel only gives the LOCALIZED name, so resolve the reward's
            // ENGLISH name from the offline catalog (by metaId) and price by that — language-independent.
            if (this.TryPriceByMetaEnglish(r.MetaId, out unit)) return true;

            if (this.priceCache.TryGetExaltedPrice(r.Name, out unit) && unit > 0)
                return true;
            unit = 0;
            return false;
        }

        // Price by the reward's ENGLISH catalog name resolved from its metaId (BaseItemType.Id last
        // segment). Language-independent and level-specific (the catalog name carries "(Level N)"), so it
        // works on any client. metaIdToEnglish is built from the offline recipe catalog.
        private bool TryPriceByMetaEnglish(string metaId, out double unit)
        {
            unit = 0;
            if (string.IsNullOrEmpty(metaId)) return false;
            this.BuildMetaIdToEnglishIfNeeded();
            return this.metaIdToEnglish.TryGetValue(metaId, out var eng) &&
                   this.priceCache.TryGetExaltedPrice(eng, out unit) && unit > 0;
        }

        // Debug: mirror TryGetRecipePrice's branch order and report which path priced the row (and to what),
        // so a mis-resolution (e.g. an uncut gem priced as a different item) is visible in the debug window.
        private (double price, string branch) TraceRecipePrice(in Recipe r)
        {
            if (IsUncutGem(r.MetaId))
            {
                int lvl = UncutGemLevel(r.MetaId);
                if (lvl < 0) return (0, "uncut base/quest (no level)");
                if (!string.IsNullOrEmpty(r.DdsArt) &&
                    this.priceCache.TryGetPriceByArtId(r.DdsArt + lvl, out var u) && u > 0)
                    return (u, $"uncut dds+lvl [{r.DdsArt}{lvl}]");
                if (this.TryPriceByMetaEnglish(r.MetaId, out var ue2)) return (ue2, $"uncut meta→eng");
                return (0, $"uncut MISS lvl={lvl} dds={r.DdsArt}");
            }

            if (!string.IsNullOrEmpty(r.MetaId) && this.priceCache.TryGetPriceByArtId(r.MetaId, out var um) && um > 0)
                return (um, $"metaId [{r.MetaId}]");

            int level = LevelFromMetaId(r.MetaId);
            if (level >= 0)
            {
                if (!string.IsNullOrEmpty(r.DdsArt) &&
                    this.priceCache.TryGetPriceByArtId(r.DdsArt + level, out var ul) && ul > 0)
                    return (ul, $"dds+lvl [{r.DdsArt}{level}]");
            }
            else if (!string.IsNullOrEmpty(r.DdsArt) && this.priceCache.TryGetPriceByArtId(r.DdsArt, out var ud) && ud > 0)
            {
                return (ud, $"dds bare [{r.DdsArt}]");
            }

            if (!string.IsNullOrEmpty(r.MetaId))
            {
                this.BuildMetaIdToEnglishIfNeeded();
                if (this.metaIdToEnglish.TryGetValue(r.MetaId, out var eng) &&
                    this.priceCache.TryGetExaltedPrice(eng, out var ue) && ue > 0)
                    return (ue, $"meta→eng [{eng}]");
            }

            if (this.priceCache.TryGetExaltedPrice(r.Name, out var un) && un > 0)
                return (un, $"name [{r.Name}]");
            return (0, "none");
        }

        // {metaId (BaseItemType.Id last segment) → English reward name}, from the offline recipe catalog
        // (built once; English names are language-independent). Used as a price fallback for items
        // poe.ninja keys by name. monolithRecipes / LoadMonolithData live in the MonolithRewards partial.
        private Dictionary<string, string> metaIdToEnglish = new(StringComparer.Ordinal);

        private void BuildMetaIdToEnglishIfNeeded()
        {
            if (this.metaIdToEnglish.Count > 0) return;
            if (!this.LoadMonolithData()) return;

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rec in this.monolithRecipes)
            {
                var id = rec?.reward?.id;
                var nm = rec?.reward?.name;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(nm)) continue;
                var key = LastMetaSegment(id);
                if (key.Length > 0) map[key] = nm;
            }

            if (map.Count > 0) this.metaIdToEnglish = map;
        }

        // BaseItemType.Id ending in "Level<n>" → n (leveled gem currency, e.g. Thaumaturgic Flux's
        // "CurrencySetKalguuranSkillGemLevel9" → 9), else -1. The literal "Level" guard keeps
        // tier-suffixed ids like "…Socket4" / "…ToRare2" out — those use metaId / dds-art directly.
        private static int LevelFromMetaId(string metaId)
        {
            if (string.IsNullOrEmpty(metaId)) return -1;
            int i = metaId.Length;
            while (i > 0 && char.IsDigit(metaId[i - 1])) i--;
            if (i == metaId.Length) return -1;
            const string marker = "Level";
            if (i < marker.Length || !metaId.AsSpan(i - marker.Length, marker.Length).SequenceEqual(marker))
                return -1;
            return int.TryParse(metaId.AsSpan(i), out var n) ? n : -1;
        }

        // True for the uncut-gem families (Uncut Skill / Support / Spirit gems). Each family shares
        // one .dds icon across all levels; the level is the metaId's trailing digits (NO "Level"
        // marker, so LevelFromMetaId misses them on purpose). Priced strictly as dds-art + level.
        private static bool IsUncutGem(string metaId) =>
            !string.IsNullOrEmpty(metaId) &&
            (metaId.StartsWith("SkillGemUncut", StringComparison.Ordinal)
             || metaId.StartsWith("SupportGemUncut", StringComparison.Ordinal)
             || metaId.StartsWith("ReservationGemUncut", StringComparison.Ordinal));

        // Uncut-gem level = trailing digits of the metaId ("SkillGemUncut19" → 19,
        // "ReservationGemUncut8" → 8). Base/quest variants carry no digit
        // ("SkillGemUncutQuest", "ReservationGemUncut", "SupportGemUncut") → -1 → not tradable.
        private static int UncutGemLevel(string metaId)
        {
            if (string.IsNullOrEmpty(metaId)) return -1;
            int i = metaId.Length;
            while (i > 0 && char.IsDigit(metaId[i - 1])) i--;
            if (i == metaId.Length) return -1;
            return int.TryParse(metaId.AsSpan(i), out var n) ? n : -1;
        }

        private static string FormatExalted(double value)
        {
            // Round by magnitude, then strip trailing zeros but keep at least one decimal for
            // sub-100 values — so a ~1ex reward reads "1,0 ex", not "1,000 ex".
            if (value >= 100) return $"{value:F0} ex";
            int decimals = value >= 1 ? 1 : value >= 0.1 ? 2 : 3;
            double rounded = Math.Round(value, decimals, MidpointRounding.AwayFromZero);
            string num = rounded.ToString("0.###");
            var sep = System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
            if (!num.Contains(sep)) num += sep + "0";
            return $"{num} ex";
        }

        private static string FormatRelative(DateTime utc)
        {
            var span = DateTime.UtcNow - utc;
            if (span.TotalSeconds < 60) return $"{(int)span.TotalSeconds}s";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m";
            if (span.TotalHours < 24)   return $"{(int)span.TotalHours}h";
            return $"{(int)span.TotalDays}d";
        }

        // ── Memory primitives ────────────────────────────────────────────

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
    }
}
