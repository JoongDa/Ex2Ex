namespace StashUtility
{
    using GameHelper;
    using Data = GameHelper.GameData;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.Utils;
    using ImGuiNET;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Numerics;

    public sealed class StashUtilityCore : PCore<StashUtilitySettings>
    {
        private Data.EquipmentAffixTiers equipmentAffixTiers => Data.ModDatabase.Equipment;
        private EquipmentEvaluator equipmentEvaluator;
        private string equipmentModSearchTerm = string.Empty;
        private string GreatCoinPath => Path.Combine(DllDirectory, "Assets", "hongwu_coin.png");
        private IntPtr greatCoinTexture;
        private string GreatSwordPath => Path.Combine(DllDirectory, "Assets", "goujian_sword.png");
        private IntPtr greatSwordTexture;
        private float greatSwordAspect = 2f / 3f;

        private string waystoneSearchTerm = string.Empty;
        private string tabletSearchTerm = string.Empty;

        // Jewel UI State
        private readonly Dictionary<string, string> jewelCategorySearchTerms = new();
        private readonly Dictionary<string, int> jewelCategorySelectedIndices = new();

        private string SettingPathname => Path.Combine(DllDirectory, "config", "settings.txt");

        public override void OnDisable()
        {
            StashHighlights.Clear();
            if (this.greatSwordTexture != IntPtr.Zero)
            {
                try { Core.Overlay?.RemoveImage(this.GreatSwordPath); }
                catch { /* Renderer may already be disposed during shutdown. */ }
                finally { this.greatSwordTexture = IntPtr.Zero; }
            }
            if (this.greatCoinTexture == IntPtr.Zero) return;
            try
            {
                Core.Overlay?.RemoveImage(this.GreatCoinPath);
            }
            catch
            {
                // The renderer may already have been disposed during shutdown.
            }
            finally
            {
                this.greatCoinTexture = IntPtr.Zero;
            }
        }

        private void LoadGreatCoin()
        {
            if (this.greatCoinTexture != IntPtr.Zero || Core.Overlay == null || !File.Exists(this.GreatCoinPath)) return;
            try
            {
                Core.Overlay.AddOrGetImagePointer(this.GreatCoinPath, false, out this.greatCoinTexture, out _, out _);
            }
            catch
            {
                // Keep the GREAT marker visible with an arrow if the optional image cannot load.
                this.greatCoinTexture = IntPtr.Zero;
            }
        }

        public override void OnEnable(bool isGameOpened)
        {
            equipmentEvaluator = null;
            if (File.Exists(SettingPathname))
            {
                try
                {
                    var content = File.ReadAllText(SettingPathname);
                    var saved = JObject.Parse(content);
                    Settings = saved.ToObject<StashUtilitySettings>() ?? new StashUtilitySettings();
                    if (Settings.EquipmentRules == null && saved["EquipmentGreatModTypes"] is JArray old && old.Count > 0)
                    {
                        Settings.EquipmentRules = old.Values<string>().Where(t => !string.IsNullOrWhiteSpace(t))
                            .Select(Data.EquipmentAffixTiers.NormalizeTargetType).Distinct()
                            .Select(t => new EquipmentRule { Type = t, Threshold = Settings.MaxEquipmentAffixTier }).ToList();
                        Settings.EnableEquipmentGreat = saved.Value<bool?>("FilterEquipmentGreatTargets") ?? true;
                    }
                    if (saved["GreatStyle"] == null && saved["EquipmentGreatStyle"]?.Type == JTokenType.Integer)
                        Settings.GreatStyle = saved.Value<int>("EquipmentGreatStyle");
                }
                catch
                {
                    // Fallback to defaults
                }
            }

            Settings.EquipmentRules ??= EquipmentRule.Defaults();
            Settings.EquipmentRules.RemoveAll(r => string.IsNullOrWhiteSpace(r?.Type));
            foreach (var rule in Settings.EquipmentRules)
                rule.Threshold = Math.Clamp(rule.Threshold, 1, rule.Limit);
            Settings.GreatStyle = Math.Clamp(Settings.GreatStyle, 0, 2);

            if (Settings.TabletProfiles == null)
            {
                Settings.TabletProfiles = new Dictionary<string, TabletProfile>();
            }
            foreach (var type in StashUtilitySettings.TabletTypes)
            {
                if (!Settings.TabletProfiles.ContainsKey(type))
                {
                    Settings.TabletProfiles[type] = new TabletProfile();
                }
            }

            // Migrate old global tablet settings to all profiles
            if (Settings.TabletGoodModPatterns != null && Settings.TabletGoodModPatterns.Count > 0)
            {
                foreach (var type in StashUtilitySettings.TabletTypes)
                {
                    var profile = Settings.TabletProfiles[type];
                    foreach (var pat in Settings.TabletGoodModPatterns)
                    {
                        if (!profile.GoodModPatterns.Contains(pat))
                            profile.GoodModPatterns.Add(pat);
                    }
                }
                Settings.TabletGoodModPatterns.Clear();
                SaveSettings();
            }

            if (Settings.TabletBadModPatterns != null && Settings.TabletBadModPatterns.Count > 0)
            {
                foreach (var type in StashUtilitySettings.TabletTypes)
                {
                    var profile = Settings.TabletProfiles[type];
                    foreach (var pat in Settings.TabletBadModPatterns)
                    {
                        if (!profile.BadModPatterns.Contains(pat))
                            profile.BadModPatterns.Add(pat);
                    }
                }
                Settings.TabletBadModPatterns.Clear();
                SaveSettings();
            }

            if (Settings.TabletGodModPatterns != null && Settings.TabletGodModPatterns.Count > 0)
            {
                foreach (var type in StashUtilitySettings.TabletTypes)
                {
                    var profile = Settings.TabletProfiles[type];
                    foreach (var pat in Settings.TabletGodModPatterns)
                    {
                        if (!profile.GodModPatterns.Contains(pat))
                            profile.GodModPatterns.Add(pat);
                    }
                }
                Settings.TabletGodModPatterns.Clear();
                SaveSettings();
            }

            if (Settings.TabletModRequiredMinRolls != null && Settings.TabletModRequiredMinRolls.Count > 0)
            {
                foreach (var type in StashUtilitySettings.TabletTypes)
                {
                    var profile = Settings.TabletProfiles[type];
                    foreach (var kvp in Settings.TabletModRequiredMinRolls)
                    {
                        profile.ModRequiredMinRolls[kvp.Key] = kvp.Value;
                    }
                }
                Settings.TabletModRequiredMinRolls.Clear();
                SaveSettings();
            }

            // Migration code: Convert old text patterns to new mod database IDs
            if (Settings.BadModPatterns.Count > 0)
            {
                for (int i = 0; i < Settings.BadModPatterns.Count; i++)
                {
                    var pattern = Settings.BadModPatterns[i];
                    var normalizedPat = NormalizeForMatching(pattern);
                    var match = Data.ModDatabase.AllWaystoneMods.FirstOrDefault(dbMod =>
                        NormalizeForMatching(dbMod.Name) == normalizedPat ||
                        dbMod.Id.Equals(pattern, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        Settings.BadModPatterns[i] = match.Id;
                    }
                }
            }
            if (Settings.GoodModPatterns.Count > 0)
            {
                for (int i = 0; i < Settings.GoodModPatterns.Count; i++)
                {
                    var pattern = Settings.GoodModPatterns[i];
                    var normalizedPat = NormalizeForMatching(pattern);
                    var match = Data.ModDatabase.AllWaystoneMods.FirstOrDefault(dbMod =>
                        NormalizeForMatching(dbMod.Name) == normalizedPat ||
                        dbMod.Id.Equals(pattern, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        Settings.GoodModPatterns[i] = match.Id;
                    }
                }
            }

            this.LoadGreatCoin();
            if (this.greatSwordTexture == IntPtr.Zero && Core.Overlay != null && File.Exists(this.GreatSwordPath))
            {
                try
                {
                    Core.Overlay.AddOrGetImagePointer(this.GreatSwordPath, false, out this.greatSwordTexture, out var width, out var height);
                    if (height > 0) this.greatSwordAspect = (float)width / height;
                }
                catch { this.greatSwordTexture = IntPtr.Zero; }
            }
        }

        public override void SaveSettings()
        {
            equipmentEvaluator = null;
            try
            {
                var dir = Path.GetDirectoryName(SettingPathname);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var settingsData = JsonConvert.SerializeObject(Settings, Formatting.Indented);
                File.WriteAllText(SettingPathname, settingsData);
            }
            catch
            {
                // Ignored
            }
        }

        private void DrawMinMaxFilterTableRow(string label, string id, int maxSliderVal, ref bool filterMin, ref int minVal, ref bool filterMax, ref int maxVal)
        {
            ImGui.PushID(id);
            ImGui.TableNextRow();

            // Column 1: Label
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.Text(PluginText.T($"stashutility.criteria.{id}", label));

            // Column 2: Min
            ImGui.TableNextColumn();
            ImGui.Checkbox(PluginText.T("stashutility.min", "Min"), ref filterMin);
            if (filterMin)
            {
                ImGui.SameLine();
                ImGui.SetNextItemWidth(120f);
                ImGui.SliderInt("##minval", ref minVal, 0, maxSliderVal);
            }

            // Column 3: Max
            ImGui.TableNextColumn();
            ImGui.Checkbox(PluginText.T("stashutility.max", "Max"), ref filterMax);
            if (filterMax)
            {
                ImGui.SameLine();
                ImGui.SetNextItemWidth(120f);
                ImGui.SliderInt("##maxval", ref maxVal, 0, maxSliderVal);
            }

            ImGui.PopID();
        }

        public override void DrawSettings()
        {
            ImGui.TextWrapped($"GameData {Data.ModDatabase.Version} | {Data.ModDatabase.Status}");
            if (ImGui.Button("Reload GameData")) Data.ModDatabase.Reload();
            if (ImGui.TreeNode("GameData filter diagnostics"))
            {
                var unresolved = Data.ModDatabase.Unresolved(Settings.BadModPatterns.Concat(Settings.GoodModPatterns), 6)
                    .Concat(Data.ModDatabase.Unresolved(Settings.TabletProfiles.Values.SelectMany(p =>
                        p.GoodModPatterns.Concat(p.BadModPatterns).Concat(p.GodModPatterns)), 34))
                    .Concat(Data.ModDatabase.Unresolved(Settings.JewelCategoryGroups.Values.SelectMany(groups =>
                        groups.SelectMany(g => g.ModPatternIds)), 11)).ToList();
                ImGui.TextUnformatted(Data.ModDatabase.Version == "Bundled" ? "Requires generated game data" :
                    $"Unresolved rules (retained): {unresolved.Count}");
                foreach (var rule in unresolved) ImGui.TextUnformatted(rule);
                ImGui.TreePop();
            }
            ImGui.Checkbox(PluginText.T("stashutility.show_in_bg", "Show Overlay When Game in Background"), ref Settings.ShowOverlayInBackground);
            ImGuiHelper.ToolTip(PluginText.T("stashutility.show_in_bg_tooltip", "If checked, the waystone highlights will remain visible even when the game window is in the background."));

            ImGui.Checkbox(PluginText.T("stashutility.enable_merchant_purchase", "Enable Merchant Purchase Panel Overlay"), ref Settings.EnableMerchantPurchasePanel);
            ImGuiHelper.ToolTip(PluginText.T("stashutility.enable_merchant_purchase_tooltip", "When checked, waystones and tablets in the active merchant purchase panel tab will be highlighted based on your criteria."));

            DrawEquipmentSettings();

            ImGui.Checkbox(PluginText.T("stashutility.enable_waystone_manager", "Enable Waystone Manager"), ref Settings.EnableWaystoneManager);
            ImGuiHelper.ToolTip(PluginText.T("stashutility.enable_waystone_manager_tooltip", "Enables or disables highlighting of waystones."));

            if (Settings.EnableWaystoneManager)
            {
                ImGui.Indent();
                if (ImGui.CollapsingHeader(PluginText.T("stashutility.waystone_criteria_header", "Waystone Highlight Criteria (Normal)")))
                {
                    ImGui.SliderInt(PluginText.T("stashutility.min_tier", "Min Tier"), ref Settings.MinTier, 1, 16);
                    ImGuiHelper.ToolTip(PluginText.T("stashutility.min_tier_tooltip", "Minimum Waystone Tier to highlight (Normal rarity is always ignored if Hide Normal Waystones is checked)."));

                    ImGui.Checkbox(PluginText.T("stashutility.filter_revives", "Filter Revives"), ref Settings.FilterMaxRevives);
                    if (Settings.FilterMaxRevives)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        ImGui.SliderInt(PluginText.T("stashutility.max_revives", "Max Revives Allowed##val"), ref Settings.MaxRevivesAvailable, 0, 5);
                    }

                    if (ImGui.BeginTable("FiltersTable", 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.PadOuterX))
                    {
                        ImGui.TableSetupColumn(PluginText.T("stashutility.table.criteria", "Criteria"), ImGuiTableColumnFlags.WidthFixed, 180f);
                        ImGui.TableSetupColumn(PluginText.T("stashutility.table.min_limit", "Minimum Limit"), ImGuiTableColumnFlags.WidthFixed, 190f);
                        ImGui.TableSetupColumn(PluginText.T("stashutility.table.max_limit", "Maximum Limit"), ImGuiTableColumnFlags.WidthFixed, 190f);

                        DrawMinMaxFilterTableRow("Explicit Mods", "ExplicitMods", 10, ref Settings.FilterMinExplicitMods, ref Settings.MinExplicitMods, ref Settings.FilterMaxExplicitMods, ref Settings.MaxExplicitMods);
                        DrawMinMaxFilterTableRow("Item Rarity", "ItemRarity", 200, ref Settings.FilterMinItemRarity, ref Settings.MinItemRarity, ref Settings.FilterMaxItemRarity, ref Settings.MaxItemRarity);
                        DrawMinMaxFilterTableRow("Pack Size", "PackSize", 100, ref Settings.FilterMinPackSize, ref Settings.MinPackSize, ref Settings.FilterMaxPackSize, ref Settings.MaxPackSize);
                        DrawMinMaxFilterTableRow("Monster Rarity", "MonsterRarity", 100, ref Settings.FilterMinMonsterRarity, ref Settings.MinMonsterRarity, ref Settings.FilterMaxMonsterRarity, ref Settings.MaxMonsterRarity);
                        DrawMinMaxFilterTableRow("Monster Effectiveness", "MonsterEffectiveness", 100, ref Settings.FilterMinMonsterEffectiveness, ref Settings.MinMonsterEffectiveness, ref Settings.FilterMaxMonsterEffectiveness, ref Settings.MaxMonsterEffectiveness);
                        DrawMinMaxFilterTableRow("Waystone Drop Chance", "DropChance", 300, ref Settings.FilterMinWaystoneDropChance, ref Settings.MinWaystoneDropChance, ref Settings.FilterMaxWaystoneDropChance, ref Settings.MaxWaystoneDropChance);

                        ImGui.EndTable();
                    }
                }

                if (ImGui.CollapsingHeader(PluginText.T("stashutility.waystone_mod_manager_header", "Waystone Mod Filter Manager")))
                {
                    ImGui.Checkbox(PluginText.T("stashutility.filter_bad_mods_only_on_highlighted", "Only Filter Bad Mods on Criteria-Meeting Waystones"), ref Settings.FilterBadModsOnlyOnHighlighted);
                    ImGuiHelper.ToolTip(PluginText.T("stashutility.filter_bad_mods_tooltip", "When checked, bad mod filtering is only applied to waystones that already meet the Tier and other active numerical criteria."));

                    if (ImGui.BeginCombo(PluginText.T("stashutility.add_waystone_mod", "Add Waystone Mod"), PluginText.T("stashutility.select_from_database", "Select from database...")))
                    {
                        ImGui.InputTextWithHint("##searchWaystone", PluginText.T("stashutility.search_database", "Search database..."), ref waystoneSearchTerm, 64);
                        var filtered = Data.ModDatabase.AllWaystoneMods
                            .Where(m => m.Name.Contains(waystoneSearchTerm, StringComparison.OrdinalIgnoreCase) ||
                                        m.Id.Contains(waystoneSearchTerm, StringComparison.OrdinalIgnoreCase))
                            .ToList();

                        foreach (var mod in filtered)
                        {
                            if (ImGui.Selectable($"{mod.Name}##{mod.Id}"))
                            {
                                if (!Settings.BadModPatterns.Contains(mod.Id) && !Settings.GoodModPatterns.Contains(mod.Id))
                                {
                                    Settings.BadModPatterns.Add(mod.Id);
                                    SaveSettings();
                                }
                            }
                        }
                        ImGui.EndCombo();
                    }

                    DrawModListUI(PluginText.T("stashutility.bad_mods_title", "BAD WAYSTONE MODS (RED HIGHLIGHT)"), Settings.BadModPatterns, Settings.GoodModPatterns, new Vector4(1f, 0.4f, 0.4f, 1f), true);
                    DrawModListUI(PluginText.T("stashutility.good_mods_title", "GOOD WAYSTONE MODS (GREEN HIGHLIGHT)"), Settings.GoodModPatterns, Settings.BadModPatterns, new Vector4(0.4f, 1f, 0.4f, 1f), false);
                }

                if (ImGui.CollapsingHeader(PluginText.T("stashutility.waystone_great_conditions_header", "Waystone GREAT Highlight Conditions")))
                {
                    ImGui.Checkbox(PluginText.T("stashutility.filter_great_explicit_mods", "Filter Great Min Explicit Mods Count"), ref Settings.FilterGreatExplicitMods);
                    if (Settings.FilterGreatExplicitMods)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        ImGui.SliderInt(PluginText.T("stashutility.min_great_explicit_mods", "Min Great Explicit Mods"), ref Settings.MinGreatExplicitMods, 0, 10);
                    }

                    ImGui.Checkbox(PluginText.T("stashutility.filter_great_max_explicit_mods", "Filter Great Max Explicit Mods Count"), ref Settings.FilterGreatMaxExplicitMods);
                    if (Settings.FilterGreatMaxExplicitMods)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        ImGui.SliderInt(PluginText.T("stashutility.max_great_explicit_mods", "Max Great Explicit Mods"), ref Settings.MaxGreatExplicitMods, 0, 10);
                    }

                    ImGui.Checkbox(PluginText.T("stashutility.filter_great_rarity", "Filter Great Item Rarity"), ref Settings.FilterGreatRarity);
                    if (Settings.FilterGreatRarity)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        ImGui.SliderInt(PluginText.T("stashutility.min_great_rarity", "Min Great Rarity (%)"), ref Settings.MinGreatRarity, 0, 200);
                    }

                    ImGui.Checkbox(PluginText.T("stashutility.filter_great_pack_size", "Filter Great Pack Size"), ref Settings.FilterGreatPackSize);
                    if (Settings.FilterGreatPackSize)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        ImGui.SliderInt(PluginText.T("stashutility.min_great_pack_size", "Min Great Pack Size (%)"), ref Settings.MinGreatPackSize, 0, 100);
                    }

                    ImGui.Checkbox(PluginText.T("stashutility.filter_great_monster_rarity", "Filter Great Monster Rarity"), ref Settings.FilterGreatMonstRarity);
                    if (Settings.FilterGreatMonstRarity)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        ImGui.SliderInt(PluginText.T("stashutility.min_great_monster_rarity", "Min Great Monster Rarity (%)"), ref Settings.MinGreatMonstRarity, 0, 100);
                    }

                    ImGui.Checkbox(PluginText.T("stashutility.filter_great_monster_effectiveness", "Filter Great Monster Effectiveness"), ref Settings.FilterGreatEffect);
                    if (Settings.FilterGreatEffect)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        ImGui.SliderInt(PluginText.T("stashutility.min_great_monster_effectiveness", "Min Great Effectiveness (%)"), ref Settings.MinGreatEffect, 0, 100);
                    }

                    ImGui.Checkbox(PluginText.T("stashutility.filter_great_waystone_drop_chance", "Filter Great Waystone Drop Chance"), ref Settings.FilterGreatDropChance);
                    if (Settings.FilterGreatDropChance)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        ImGui.SliderInt(PluginText.T("stashutility.min_great_waystone_drop_chance", "Min Great Drop Chance (%)"), ref Settings.MinGreatDropChance, 0, 300);
                    }
                }
                ImGui.Unindent();
            }

            ImGui.Checkbox(PluginText.T("stashutility.enable_tablet_manager", "Enable Tablet Manager"), ref Settings.EnableTabletManager);
            ImGuiHelper.ToolTip(PluginText.T("stashutility.enable_tablet_manager_tooltip", "Enables or disables highlighting of precursor/breach tablets."));
            if (Settings.EnableTabletManager)
            {
                ImGui.Indent();
                ImGui.Checkbox(PluginText.T("stashutility.disable_bad_tablet_highlight", "Disable Bad Tablet Highlight"), ref Settings.DisableBadTabletHighlight);
                ImGui.Unindent();
            }

            if (Settings.EnableTabletManager)
            {
                ImGui.Indent();
                if (ImGui.CollapsingHeader(PluginText.T("stashutility.tablet_mod_manager_header", "Tablet Mod Filter Manager")))
                {
                    ImGui.SetNextItemWidth(150f);
                    if (ImGui.SliderInt(PluginText.T("stashutility.min_tablet_mods_to_highlight", "Min Good Mods To Highlight"), ref Settings.MinTabletGoodModsToHighlight, 1, 5)) SaveSettings();

                    ImGui.SetNextItemWidth(150f);
                    if (ImGui.SliderInt(PluginText.T("stashutility.min_good_mods_to_ignore_bad", "Min Good Mods To Ignore Bad"), ref Settings.MinGoodModsToIgnoreBad, 0, 6)) SaveSettings();
                    ImGuiHelper.ToolTip(PluginText.T("stashutility.min_good_mods_to_ignore_bad_tooltip", "If a tablet has this many good mods, it will ignore any bad mods and still be highlighted as Good/Great."));

                    if (ImGui.Checkbox(PluginText.T("stashutility.filter_tablet_great", "Filter Tablet Great Status"), ref Settings.FilterTabletGreat)) SaveSettings();
                    if (Settings.FilterTabletGreat)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        if (ImGui.SliderInt(PluginText.T("stashutility.min_good_tablet_mods", "Min Good Tablet Mods Count"), ref Settings.MinTabletGoodMods, 1, 5)) SaveSettings();
                    }
                    ImGui.Spacing();

                    if (ImGui.BeginTabBar("TabletMechanicsTabs"))
                    {
                        foreach (var tabletType in StashUtilitySettings.TabletTypes)
                        {
                            string tabName = tabletType;
                            string tabId = tabletType.Replace(" ", "");

                            if (ImGui.BeginTabItem(PluginText.T($"stashutility.tablet.category.{tabId}", tabName)))
                            {
                                var profile = Settings.TabletProfiles[tabletType];

                                Func<Data.TabletMod, bool> filterFunc = tabletType switch
                                {
                                    "Breach Tablet" => m => m.Category == "General" || m.Category == "Breach",
                                    "Expedition Tablet" => m => m.Category == "General" || m.Category == "Expedition",
                                    "Delirium Tablet" => m => m.Category == "General" || m.Category == "Delirium",
                                    "Ritual Tablet" => m => m.Category == "General" || m.Category == "Ritual",
                                    "Abyss Tablet" => m => m.Category == "General" || m.Category == "Abyss",
                                    "Temple Tablet" => m => m.Category == "General" || m.Category == "Temple" || m.Category == "Incursion",
                                    "Overseer Tablet" => m => m.Category == "General" || m.Category == "Overseer",
                                    "Irradiated Tablet" => m => m.Category == "General" || m.Category == "Irradiated",
                                    _ => m => m.Category == "General"
                                };

                                var tabMods = Data.ModDatabase.AllTabletMods.Where(filterFunc).ToList();

                                ImGui.InputTextWithHint($"##search{tabId}", PluginText.F("stashutility.tablet.search_category", "Search {0} Mods...", tabName), ref tabletSearchTerm, 64);
                                var filtered = tabMods.Where(m => m.Name.Contains(tabletSearchTerm, StringComparison.OrdinalIgnoreCase) || m.Id.Contains(tabletSearchTerm, StringComparison.OrdinalIgnoreCase)).ToList();

                                var prefixes = filtered.Where(m => m.Affix == "prefix").ToList();
                                var suffixes = filtered.Where(m => m.Affix == "suffix").ToList();

                                if (ImGui.BeginTable($"Table_{tabId}", 2, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp))
                                {
                                    ImGui.TableSetupColumn(PluginText.T("stashutility.tablet.prefixes", "Base Prefixes"));
                                    ImGui.TableSetupColumn(PluginText.T("stashutility.tablet.suffixes", "Base Suffixes"));
                                    ImGui.TableHeadersRow();

                                    ImGui.TableNextRow();

                                    // Left Column: Prefixes
                                    ImGui.TableSetColumnIndex(0);
                                    if (ImGui.BeginChild($"ChildPrefix_{tabId}", new Vector2(0, 300), ImGuiChildFlags.None))
                                    {
                                        foreach (var mod in prefixes)
                                        {
                                            DrawModConfigRow(profile, tabId, mod);
                                        }
                                    }
                                    ImGui.EndChild();

                                    // Right Column: Suffixes
                                    ImGui.TableSetColumnIndex(1);
                                    if (ImGui.BeginChild($"ChildSuffix_{tabId}", new Vector2(0, 300), ImGuiChildFlags.None))
                                    {
                                        foreach (var mod in suffixes)
                                        {
                                            DrawModConfigRow(profile, tabId, mod);
                                        }
                                    }
                                    ImGui.EndChild();

                                    ImGui.EndTable();
                                }
                                ImGui.EndTabItem();
                            }
                        }
                        ImGui.EndTabBar();
                    }
                }

                ImGui.Unindent();
            }

            ImGui.Checkbox(PluginText.T("stashutility.enable_jewel_manager", "Enable Jewel Manager"), ref Settings.EnableJewelManager);
            ImGuiHelper.ToolTip(PluginText.T("stashutility.enable_jewel_manager_tooltip", "Enables or disables highlighting of Jewels in stash tabs."));
            if (Settings.EnableJewelManager)
            {
                ImGui.Indent();
                if (ImGui.CollapsingHeader(PluginText.T("stashutility.jewel_mod_manager_header", "Jewel Mod Filter Manager")))
                {
                    if (ImGui.Checkbox(PluginText.T("stashutility.filter_jewel_great", "Filter Jewel Great Status"), ref Settings.FilterJewelGreat)) SaveSettings();
                    if (Settings.FilterJewelGreat)
                    {
                        ImGui.SameLine();
                        ImGui.SetCursorPosX(300f);
                        ImGui.SetNextItemWidth(150f);
                        if (ImGui.SliderInt(PluginText.T("stashutility.min_good_jewel_mods", "Min Good Jewel Mods Count"), ref Settings.MinJewelGoodMods, 1, 4)) SaveSettings();
                    }
                    ImGui.Spacing();

                    if (ImGui.BeginTabBar("JewelCategoryTabs"))
                    {
                        var categories = new Dictionary<string, Func<Data.JewelMod, bool>>
                        {
                            { "Sapphire", m => m.Category == "Sapphire" },
                            { "Ruby", m => m.Category == "Ruby" },
                            { "Emerald", m => m.Category == "Emerald" },
                            { "Diamond", m => m.Category == "Diamond" },
                            { "Time-Lost Sapphire", m => m.Category == "Time-Lost Sapphire" },
                            { "Time-Lost Ruby", m => m.Category == "Time-Lost Ruby" },
                            { "Time-Lost Emerald", m => m.Category == "Time-Lost Emerald" },
                            { "Time-Lost Diamond", m => m.Category == "Time-Lost Diamond" }
                        };

                        foreach (var kvp in categories)
                        {
                            if (ImGui.BeginTabItem(kvp.Key))
                            {
                                string cat = kvp.Key;
                                var allCatMods = Data.ModDatabase.AllJewelMods.Where(kvp.Value).ToList();

                                if (!Settings.JewelCategoryGroups.TryGetValue(cat, out var groupList) || groupList == null)
                                {
                                    groupList = new List<StashUtility.Models.JewelGroup>();
                                    Settings.JewelCategoryGroups[cat] = groupList;
                                }

                                // Migration / Default initialization
                                if (groupList.Count == 0)
                                {
                                    var defGroup = new StashUtility.Models.JewelGroup { Name = "Default Profile", MinMatchCount = Settings.MinJewelGoodModsToHighlight };
                                    var catModIds = allCatMods.Select(m => m.Id).ToHashSet();
                                    defGroup.ModPatternIds = Settings.JewelGoodModPatterns.Where(id => catModIds.Contains(id)).ToList();
                                    foreach (var id in defGroup.ModPatternIds)
                                    {
                                        if (Settings.JewelModRequiredMinRolls.TryGetValue(id, out float roll))
                                            defGroup.ModRequiredMinRolls[id] = roll;
                                    }
                                    groupList.Add(defGroup);
                                    SaveSettings();
                                }

                                if (ImGui.Button($"+ Add New Profile Group##add_group_{cat}"))
                                {
                                    groupList.Add(new StashUtility.Models.JewelGroup { Name = $"Profile Group {groupList.Count + 1}", MinMatchCount = 2 });
                                    SaveSettings();
                                }
                                ImGui.Separator();

                                for (int gIdx = 0; gIdx < groupList.Count; gIdx++)
                                {
                                    var group = groupList[gIdx];
                                    ImGui.PushID($"Group_{cat}_{group.Id}");

                                    string groupHeaderName = string.IsNullOrWhiteSpace(group.Name) ? $"Group {gIdx + 1}" : group.Name;
                                    if (ImGui.CollapsingHeader($"{groupHeaderName} (Min Match: {group.MinMatchCount})##header_{group.Id}", ImGuiTreeNodeFlags.DefaultOpen))
                                    {
                                        ImGui.Indent(10f);

                                        string nameBuf = group.Name ?? string.Empty;
                                        ImGui.SetNextItemWidth(180f);
                                        if (ImGui.InputText($"Group Name##name_{group.Id}", ref nameBuf, 50))
                                        {
                                            group.Name = nameBuf;
                                            SaveSettings();
                                        }

                                        ImGui.SameLine();
                                        ImGui.SetNextItemWidth(140f);
                                        int minMatch = group.MinMatchCount;
                                        if (ImGui.SliderInt($"Min Match##min_{group.Id}", ref minMatch, 1, 4))
                                        {
                                            group.MinMatchCount = minMatch;
                                            SaveSettings();
                                        }

                                        if (groupList.Count > 1)
                                        {
                                            ImGui.SameLine();
                                            if (ImGui.Button($"Delete Group##del_{group.Id}"))
                                            {
                                                groupList.RemoveAt(gIdx);
                                                SaveSettings();
                                                ImGui.Unindent(10f);
                                                ImGui.PopID();
                                                break;
                                            }
                                        }

                                        // Search & Add Mod inside this group
                                        string searchKey = $"{cat}_{group.Id}";
                                        if (!jewelCategorySearchTerms.ContainsKey(searchKey)) jewelCategorySearchTerms[searchKey] = string.Empty;
                                        if (!jewelCategorySelectedIndices.ContainsKey(searchKey)) jewelCategorySelectedIndices[searchKey] = 0;

                                        string filter = jewelCategorySearchTerms[searchKey];
                                        var matchingMods = string.IsNullOrWhiteSpace(filter)
                                            ? allCatMods
                                            : allCatMods.Where(m => m.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || m.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

                                        ImGui.SetNextItemWidth(220f);
                                        if (ImGui.InputText($"Search Mod##search_{searchKey}", ref filter, 100))
                                        {
                                            jewelCategorySearchTerms[searchKey] = filter;
                                            jewelCategorySelectedIndices[searchKey] = 0;
                                        }

                                        if (matchingMods.Count > 0)
                                        {
                                            int selIdx = Math.Clamp(jewelCategorySelectedIndices[searchKey], 0, matchingMods.Count - 1);
                                            string comboLabel = matchingMods[selIdx].Name;

                                            ImGui.SetNextItemWidth(450f);
                                            if (ImGui.BeginCombo($"Select Mod##combo_{searchKey}", comboLabel))
                                            {
                                                for (int i = 0; i < matchingMods.Count; i++)
                                                {
                                                    bool isSel = (i == selIdx);
                                                    if (ImGui.Selectable(matchingMods[i].Name, isSel))
                                                    {
                                                        jewelCategorySelectedIndices[searchKey] = i;
                                                    }
                                                    if (isSel) ImGui.SetItemDefaultFocus();
                                                }
                                                ImGui.EndCombo();
                                            }

                                            ImGui.SameLine();
                                            var targetMod = matchingMods[selIdx];
                                            if (ImGui.Button($"Add Mod##add_mod_{searchKey}"))
                                            {
                                                if (!group.ModPatternIds.Contains(targetMod.Id))
                                                {
                                                    group.ModPatternIds.Add(targetMod.Id);
                                                    SaveSettings();
                                                }
                                            }
                                        }

                                        // Active Mods List inside Group
                                        ImGui.TextColored(new Vector4(0.4f, 0.8f, 1f, 1f), $"Active Group Modifiers ({group.ModPatternIds.Count}):");
                                        ImGui.BeginChild($"ActiveGroupMods_{searchKey}", new Vector2(0, 160), ImGuiChildFlags.Borders);

                                        var activeGroupMods = allCatMods.Where(m => group.ModPatternIds.Contains(m.Id)).ToList();
                                        if (activeGroupMods.Count == 0)
                                        {
                                            ImGui.TextDisabled("No modifiers added to this group profile yet.");
                                        }
                                        else
                                        {
                                            foreach (var mod in activeGroupMods)
                                            {
                                                ImGui.PushID($"GrpMod_{searchKey}_{mod.Id}");
                                                if (ImGui.Button(" X "))
                                                {
                                                    group.ModPatternIds.Remove(mod.Id);
                                                    SaveSettings();
                                                }
                                                ImGui.SameLine();
                                                ImGui.TextUnformatted(mod.Name);

                                                if (mod.MinRoll != mod.MaxRoll)
                                                {
                                                    ImGui.Indent(25f);
                                                    if (!group.ModRequiredMinRolls.ContainsKey(mod.Id))
                                                        group.ModRequiredMinRolls[mod.Id] = mod.MinRoll;

                                                    float reqRoll = group.ModRequiredMinRolls[mod.Id];
                                                    int intRoll = (int)reqRoll;
                                                    if (ImGui.SliderInt($"Req. Min Roll##min_{mod.Id}", ref intRoll, (int)mod.MinRoll, (int)mod.MaxRoll))
                                                    {
                                                        group.ModRequiredMinRolls[mod.Id] = (float)intRoll;
                                                        SaveSettings();
                                                    }
                                                    ImGui.Unindent(25f);
                                                }
                                                ImGui.PopID();
                                                ImGui.Separator();
                                            }
                                        }
                                        ImGui.EndChild();
                                        ImGui.Unindent(10f);
                                    }
                                    ImGui.PopID();
                                    ImGui.Spacing();
                                }

                                ImGui.EndTabItem();
                            }
                        }
                        ImGui.EndTabBar();
                    }
                }

                ImGui.Unindent();
            }

            if (ImGui.CollapsingHeader(PluginText.T("stashutility.visual_settings_header", "Overlay Visual Settings")))
            {
                ImGui.Checkbox(PluginText.T("stashutility.show_waystone_mod_border", "Show Waystone Mod Highlight Border"), ref Settings.ShowModBorder);
                ImGui.Checkbox(PluginText.T("stashutility.show_tablet_mod_border", "Show Tablet Mod Highlight Border"), ref Settings.ShowTabletModBorder);
                ImGui.Checkbox(PluginText.T("stashutility.show_rarity_border", "Show Rarity Corner Indicator"), ref Settings.ShowRarityBorder);
                if (Settings.ShowRarityBorder)
                {
                    ImGui.SameLine();
                    ImGui.SetNextItemWidth(150f);
                    ImGui.SliderFloat(PluginText.T("stashutility.rarity_indicator_size", "Indicator Size##size"), ref Settings.RarityIndicatorSize, 5f, 30f);
                }
                ImGui.Checkbox(PluginText.T("stashutility.hide_normal_waystones", "Hide Normal (White) Waystones"), ref Settings.HideNormalWaystones);
                ImGui.SliderFloat(PluginText.T("stashutility.border_thickness", "Border Thickness"), ref Settings.BorderThickness, 1f, 10f);
                ImGui.SliderFloat(PluginText.T("stashutility.border_margin", "Border Margin"), ref Settings.BorderMargin, 0f, 10f);

                string[] borderStyles = {
                    PluginText.T("stashutility.style_solid", "Solid"),
                    PluginText.T("stashutility.style_dashed", "Dashed"),
                    PluginText.T("stashutility.style_dotted", "Dotted")
                };
                ImGui.Combo(PluginText.T("stashutility.bad_border_style", "Bad Highlight Border Style"), ref Settings.FrameStyleBad, borderStyles, borderStyles.Length);
                ImGui.Combo(PluginText.T("stashutility.good_border_style", "Good Highlight Border Style"), ref Settings.FrameStyleGood, borderStyles, borderStyles.Length);

                string[] greatStyles =
                {
                    PluginText.T("stashutility.great_style_arrow", "Arrow"),
                    PluginText.T("stashutility.great_style_coin", "Hongwu Coin"),
                    PluginText.T("stashutility.great_style_sword", "Sword of Goujian")
                };
                if (ImGui.Combo(PluginText.Label("stashutility.great_style", "GREAT Style", "great_style"),
                    ref Settings.GreatStyle, greatStyles, greatStyles.Length)) SaveSettings();
                ImGuiHelper.ToolTip(PluginText.T("stashutility.great_style_tooltip", "Applies to equipment, waystones, tablets and jewels. Arrows use each type's configured color; coin and sword artwork keeps its original colors."));
                if (Settings.GreatStyle == 1 && this.greatCoinTexture == IntPtr.Zero)
                    ImGui.TextWrapped(PluginText.T("stashutility.great_coin_missing", "Coin artwork is unavailable. GREAT markers use arrows until the plugin is re-enabled with the artwork installed."));

                if (Settings.GreatStyle == 2 && this.greatSwordTexture == IntPtr.Zero)
                    ImGui.TextWrapped(PluginText.T("stashutility.great_sword_missing", "Sword artwork is unavailable. GREAT markers use arrows until the plugin is re-enabled with the artwork installed."));

                string[] arrowPositions = {
                    PluginText.T("stashutility.pos_top_left", "Top-Left"),
                    PluginText.T("stashutility.pos_top_right", "Top-Right"),
                    PluginText.T("stashutility.pos_bottom_left", "Bottom-Left"),
                    PluginText.T("stashutility.pos_bottom_right", "Bottom-Right")
                };
                ImGui.Combo(PluginText.T("stashutility.great_arrow_position", "GREAT Marker Position"), ref Settings.GreatIndicatorPosition, arrowPositions, arrowPositions.Length);
                ImGui.SliderFloat(PluginText.T("stashutility.great_arrow_size", "GREAT Marker Size"), ref Settings.GreatIndicatorSize, 5f, 40f);

                ImGui.SeparatorText(PluginText.T("stashutility.colors_section", "Colors"));
                if (ImGui.ColorEdit4(PluginText.T("stashutility.good_color", "Waystone Good Highlight Color"), ref Settings.GoodColor)) SaveSettings();
                if (ImGui.ColorEdit4(PluginText.T("stashutility.bad_color", "Waystone Bad Highlight Color"), ref Settings.BadColor)) SaveSettings();
                if (ImGui.ColorEdit4(PluginText.T("stashutility.tablet_good_color", "Tablet Good Highlight Color"), ref Settings.TabletGoodColor)) SaveSettings();
                if (ImGui.ColorEdit4(PluginText.T("stashutility.tablet_bad_color", "Tablet Bad Highlight Color"), ref Settings.TabletBadColor)) SaveSettings();
                if (ImGui.ColorEdit4(PluginText.T("stashutility.jewel_good_color", "Jewel Good Highlight Color"), ref Settings.JewelGoodColor)) SaveSettings();
                if (ImGui.ColorEdit4(PluginText.T("stashutility.jewel_bad_color", "Jewel Bad Highlight Color"), ref Settings.JewelBadColor)) SaveSettings();
                if (Settings.GreatStyle == 0)
                {
                    if (ImGui.ColorEdit4(PluginText.T("stashutility.waystone_great_color", "Waystone GREAT Arrow Color"), ref Settings.ColorGreat)) SaveSettings();
                    if (ImGui.ColorEdit4(PluginText.T("stashutility.tablet_great_color", "Tablet GREAT Arrow Color"), ref Settings.TabletColorGreat)) SaveSettings();
                    if (ImGui.ColorEdit4(PluginText.T("stashutility.jewel_great_color", "Jewel GREAT Arrow Color"), ref Settings.JewelColorGreat)) SaveSettings();
                    if (ImGui.ColorEdit4(PluginText.T("stashutility.equipment.great_color", "Equipment GREAT Arrow Color"), ref Settings.EquipmentGreatArrowColor)) SaveSettings();
                }
                ImGui.ColorEdit4(PluginText.T("stashutility.rare_color", "Rare Rarity Color"), ref Settings.RareRarityColor);
                ImGui.ColorEdit4(PluginText.T("stashutility.magic_color", "Magic Rarity Color"), ref Settings.MagicRarityColor);
                ImGui.ColorEdit4(PluginText.T("stashutility.normal_color", "Normal Rarity Color"), ref Settings.NormalRarityColor);
            }
        }

        private void DrawEquipmentSettings()
        {
            if (ImGui.Checkbox(PluginText.T("stashutility.equipment.enable", "Enable Equipment Manager"), ref Settings.EnableEquipmentAffixTierFilter)) SaveSettings();
            if (!Settings.EnableEquipmentAffixTierFilter) return;

            ImGui.Indent();
            if (ImGui.CollapsingHeader(PluginText.T("stashutility.equipment.normal_header", "Equipment Highlight Criteria (Normal)")))
            {
                if (ImGui.SliderInt(PluginText.T("stashutility.equipment.max_tier", "Maximum Affix Tier (T1 is best)"), ref Settings.MaxEquipmentAffixTier, 1, 20)) SaveSettings();
                ImGuiHelper.ToolTip(PluginText.T("stashutility.equipment.tooltip", "Highlight magic/rare equipment when any explicit affix has a known tier at or below this value. Uses the existing good border style and color."));
                if (this.equipmentAffixTiers.Ready)
                    ImGui.Text(PluginText.F("stashutility.equipment.data_ready", "Tier data: {0} | Bases: {1}", this.equipmentAffixTiers.SourceVersion, this.equipmentAffixTiers.BaseCount));
                else
                    ImGui.TextWrapped(PluginText.T("stashutility.equipment.data_missing", "Tier data is not ready. Generate Data/equipment_affix_tiers.json from decoded game tables; unknown items are not highlighted."));
                if (!string.IsNullOrEmpty(this.equipmentAffixTiers.Error)) ImGui.TextWrapped(this.equipmentAffixTiers.Error);
                if (ImGui.Button(PluginText.T("stashutility.equipment.reload", "Reload Affix Tier Data")))
                    Data.ModDatabase.Reload();
            }

            if (ImGui.CollapsingHeader(PluginText.T("stashutility.equipment.great_header", "Equipment GREAT Highlight Conditions")))
            {
                if (ImGui.Checkbox(PluginText.T("stashutility.equipment.rules_enable", "Enable equipment GREAT"), ref Settings.EnableEquipmentGreat)) SaveSettings();
                if (Settings.EnableEquipmentGreat) DrawEquipmentRules();
            }
            ImGui.Unindent();
        }

        private string EquipmentModTypeName(string type)
        {
            string readableName = System.Text.RegularExpressions.Regex.Replace(type, "(?<=[a-z0-9])(?=[A-Z])", " ");
            return PluginText.T($"stashutility.equipment.mod_type.{type.ToLowerInvariant()}", readableName);
        }

        private void DrawEquipmentRules()
        {
            ImGui.TextWrapped(PluginText.T("stashutility.equipment.rules_hint", "Any enabled rule matches independently of the normal tier. Explicit modifiers only."));
            if (!equipmentAffixTiers.TypesReady)
                ImGui.TextWrapped(PluginText.T("stashutility.equipment.rules_missing", "Affix type data unavailable. Reload the tier data."));
            var rules = Settings.EquipmentRules;
            if (ImGui.Button(PluginText.T("stashutility.equipment.reset_rules", "Restore defaults")))
            {
                Settings.EquipmentRules = rules = EquipmentRule.Defaults();
                SaveSettings();
            }
            if (ImGui.BeginCombo(PluginText.T("stashutility.equipment.add_target", "Add Target Affix"), PluginText.T("stashutility.equipment.select_target", "Search and select...")))
            {
                ImGui.InputTextWithHint("##equipment_mod_search", PluginText.T("stashutility.search_database", "Search database..."), ref equipmentModSearchTerm, 128);
                foreach (var type in EquipmentRule.Totals.Concat(equipmentAffixTiers.TargetTypeIds))
                {
                    string name = EquipmentModTypeName(type);
                    if (rules.Any(r => r.Type == type) ||
                        (!name.Contains(equipmentModSearchTerm, StringComparison.OrdinalIgnoreCase) &&
                         !type.Contains(equipmentModSearchTerm, StringComparison.OrdinalIgnoreCase))) continue;
                    if (ImGui.Selectable($"{name}##{type}"))
                    {
                        rules.Add(EquipmentRule.Defaults().Find(r => r.Type == type) ?? new EquipmentRule { Type = type });
                        equipmentModSearchTerm = "";
                        SaveSettings();
                        break;
                    }
                }
                ImGui.EndCombo();
            }
            for (int i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                ImGui.PushID(i);
                if (ImGui.Checkbox("##active", ref rule.Enabled)) SaveSettings();
                ImGui.SameLine();
                if (ImGui.SmallButton("X"))
                {
                    rules.RemoveAt(i--);
                    SaveSettings();
                    ImGui.PopID();
                    continue;
                }
                ImGui.SameLine();
                ImGui.TextUnformatted(rule.IsTotal ? ">=" : "T");
                ImGui.SameLine();
                ImGui.SetNextItemWidth(ImGui.GetFontSize() * 6);
                if (ImGui.InputInt("##threshold", ref rule.Threshold, 1, 5))
                {
                    rule.Threshold = Math.Clamp(rule.Threshold, 1, rule.Limit);
                    SaveSettings();
                }
                ImGui.SameLine();
                ImGui.TextUnformatted(EquipmentModTypeName(rule.Type));
                if (!rule.IsTotal && !equipmentAffixTiers.TargetTypeIds.Contains(rule.Type))
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled(PluginText.T("stashutility.equipment.target_unavailable", "(not in current data)"));
                }
                ImGui.PopID();
            }
        }

        public override void DrawUI()
        {
            StashHighlights.Clear();
            if (Core.GHSettings.EnableControllerMode ||
                (!Settings.ShowOverlayInBackground && !Core.Process.Foreground)) return;

            if (Settings.EnableWaystoneManager || Settings.EnableTabletManager ||
                Settings.EnableJewelManager || Settings.EnableEquipmentAffixTierFilter)
            {
                if (Core.States.InGameStateObject.GameUi.LeftPanel.IsVisible)
                    DrawSnapshot(ItemSource.Stash);
                if (Core.States.InGameStateObject.GameUi.RightPanel.IsVisible)
                    DrawSnapshot(ItemSource.Backpack);
            }

            if (Settings.EnableMerchantPurchasePanel) DrawSnapshot(ItemSource.Merchant);
        }

        private static readonly string[] JewelWeaponSubtypes =
        {
            "spear", "bow", "crossbow", "mace", "flail", "staff", "quarterstaff", "dagger", "sword", "axe", "wand", "shield", "sceptre"
        };

        // Reloaded definitions get new entries. Old definitions can be collected with their lookup data.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Data.JewelMod, JewelMatchDefinition>
            JewelMatchDefinitions = new();

        private sealed class JewelMatchDefinition
        {
            public readonly string GameModId, Id, Title, TitleWithoutPrefix, CoreGameModId, NormalizedName;
            public readonly bool HasCrit, HasSpeed, HasMinion, HasCurse;
            public readonly bool[] WeaponSubtypes;

            public JewelMatchDefinition(Data.JewelMod mod)
            {
                GameModId = (mod.GameModId ?? "").ToLowerInvariant();
                Id = (mod.Id ?? "").ToLowerInvariant();
                string name = (mod.Name ?? "").ToLowerInvariant();
                HasCrit = GameModId.Contains("crit") || name.Contains("critical");
                HasSpeed = GameModId.Contains("speed") || name.Contains("speed");
                HasMinion = GameModId.Contains("minion") || name.Contains("minion") || Id.Contains("minion");
                HasCurse = GameModId.Contains("curse") || name.Contains("curse") || Id.Contains("curse");
                WeaponSubtypes = JewelWeaponSubtypes
                    .Select(subtype => GameModId.Contains(subtype) || Id.Contains(subtype) || name.Contains(subtype))
                    .ToArray();
                Title = name.Split('(')[0].Trim();
                TitleWithoutPrefix = Title.StartsWith("of ", StringComparison.OrdinalIgnoreCase) ? Title.Substring(3) : Title;
                string core = GameModId.StartsWith("jewel") ? GameModId.Substring(5) : GameModId;
                CoreGameModId = core.Replace("multiplier", "damage").Replace("multi", "damage");
                NormalizedName = System.Text.RegularExpressions.Regex.Replace(name, @"[^a-z0-9]", "")
                    .Replace("multiplier", "damage").Replace("multi", "damage");
            }
        }

        private static bool IsJewelModMatch(string gameModName, Data.JewelMod def)
        {
            if (string.IsNullOrEmpty(gameModName) || def == null) return false;

            if (def.GameIds.Length != 0) return def.GameIds.Contains(gameModName, StringComparer.OrdinalIgnoreCase);
            string cleanGame = gameModName.ToLowerInvariant();
            var definition = JewelMatchDefinitions.GetValue(def, static mod => new JewelMatchDefinition(mod));
            string gameModId = definition.GameModId;
            string defId = definition.Id;

            // Category mismatch guards: prevent matching e.g. "Spell Damage" to "Critical Spell Damage"
            bool gameHasCrit = cleanGame.Contains("crit");
            bool defHasCrit = definition.HasCrit;
            if (defHasCrit != gameHasCrit) return false;

            bool gameHasSpeed = cleanGame.Contains("speed");
            bool defHasSpeed = definition.HasSpeed;
            if (defHasSpeed != gameHasSpeed) return false;

            bool gameHasMinion = cleanGame.Contains("minion");
            bool defHasMinion = definition.HasMinion;
            if (defHasMinion != gameHasMinion) return false;

            bool gameHasCurse = cleanGame.Contains("curse");
            bool defHasCurse = definition.HasCurse;
            if (defHasCurse != gameHasCurse) return false;

            // Weapon subtype guards: prevent matching weapon-specific mods (e.g. Spear) to generic attack mods
            for (int i = 0; i < JewelWeaponSubtypes.Length; i++)
            {
                bool gameHasWp = cleanGame.Contains(JewelWeaponSubtypes[i]);
                bool defHasWp = definition.WeaponSubtypes[i];
                if (gameHasWp != defHasWp) return false;
            }

            // 1. Exact or substring GameModId match
            if (!string.IsNullOrEmpty(gameModId))
            {
                if (cleanGame.Equals(gameModId, StringComparison.OrdinalIgnoreCase) ||
                    cleanGame.Contains(gameModId, StringComparison.OrdinalIgnoreCase) ||
                    gameModId.Contains(cleanGame, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // 2. Direct poe2db ID match
            if (!string.IsNullOrEmpty(defId))
            {
                if (cleanGame.Equals(defId, StringComparison.OrdinalIgnoreCase) ||
                    cleanGame.Contains(defId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // 3. Mod Title match (e.g. "Sacrificial", "Mystic", "of Annihilating", "of Unmaking", "Combat")
            string modTitle = definition.Title;
            if (modTitle.Length > 2)
            {
                if (cleanGame.Equals(modTitle, StringComparison.OrdinalIgnoreCase) || cleanGame.Contains(modTitle, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                string stripPrefix = definition.TitleWithoutPrefix;
                if (stripPrefix.Length > 2 && (cleanGame.Equals(stripPrefix, StringComparison.OrdinalIgnoreCase) || cleanGame.Contains(stripPrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            // 4. Core mod keyword matching (strip "Jewel" prefix)
            string coreGameMod = cleanGame.StartsWith("jewel") ? cleanGame.Substring(5) : cleanGame;

            // Normalize multiplier / damage / bonus synonyms for critical damage matching
            string normCoreGameMod = coreGameMod.Replace("multiplier", "damage").Replace("multi", "damage");
            string normCoreGameModId = definition.CoreGameModId;

            if (!string.IsNullOrEmpty(normCoreGameModId) && normCoreGameModId.Length > 2)
            {
                if (normCoreGameMod.Contains(normCoreGameModId, StringComparison.OrdinalIgnoreCase) ||
                    normCoreGameModId.Contains(normCoreGameMod, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // 5. Match core game mod phrase against def.Name description
            string cleanDefNameAlpha = definition.NormalizedName;
            if (normCoreGameMod.Length > 3 && cleanDefNameAlpha.Contains(normCoreGameMod, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private readonly List<ItemSlot> stashHits = new();

        private void DrawSnapshot(ItemSource source)
        {
            bool stash = source == ItemSource.Stash;
            if (stash) stashHits.Clear();
            foreach (var slot in Core.ItemData.GetVisiblePanel(source).Slots)
            {
                if (slot.Position is Vector2 pos && slot.Size is Vector2 size &&
                    EvaluateAndHighlightItem(slot.Item, pos, size) && stash)
                    stashHits.Add(slot);
            }
            if (stash) StashHighlights.Publish(stashHits);
        }

        private bool EvaluateAndHighlightItem(ItemSnapshot item, Vector2 pos, Vector2 size)
        {
            var name = item.Name;
            var path = item.Path;
            var internalNameStr = item.BaseId;

            bool isWaystone = (!string.IsNullOrEmpty(name) && name.Contains("Waystone")) || path.Contains("MapKey", StringComparison.OrdinalIgnoreCase) || path.Contains("Waystone", StringComparison.OrdinalIgnoreCase);
            bool isTablet = (!string.IsNullOrEmpty(name) && name.Contains("Tablet")) || path.Contains("TowerAugment", StringComparison.OrdinalIgnoreCase) || path.Contains("Tablet", StringComparison.OrdinalIgnoreCase);
            bool isJewel = (!string.IsNullOrEmpty(name) && (name.Contains("Jewel") || name == "Sapphire" || name == "Ruby" || name == "Emerald" || name == "Diamond" || name.Contains("Time-Lost"))) || path.Contains("Metadata/Items/Jewels", StringComparison.OrdinalIgnoreCase) || path.Contains("Jewel", StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrEmpty(internalNameStr) && internalNameStr.Contains("Jewel", StringComparison.OrdinalIgnoreCase));

            bool isEquipment = IsEquipment(path);
            if (!isWaystone && !isTablet && !isJewel && !isEquipment) return false;

            if (isEquipment)
            {
                if (!Settings.EnableEquipmentAffixTierFilter || !this.equipmentAffixTiers.Ready ||
                    item.Rarity is not (Rarity.Magic or Rarity.Rare)) return false;

                var data = equipmentAffixTiers;
                if (equipmentEvaluator == null || !equipmentEvaluator.Uses(data))
                    equipmentEvaluator = new EquipmentEvaluator(data, Settings.MaxEquipmentAffixTier,
                        Settings.EnableEquipmentGreat ? Settings.EquipmentRules : null);
                var match = equipmentEvaluator.Evaluate(item);
                if (!match.Normal && !match.Great) return false;

                float equipmentScale = size.X / 52.0f;
                float thickness = Math.Max(1.5f, Settings.BorderThickness - 0.5f);
                float inset = Settings.BorderMargin * equipmentScale + thickness / 2.0f;
                AddStyledRect(ImGui.GetBackgroundDrawList(), pos + new Vector2(inset),
                    pos + size - new Vector2(inset), ImGuiHelper.Color(Settings.GoodColor), thickness, Settings.FrameStyleGood);
                if (match.Great)
                {
                    DrawGreatIndicator(pos, size, thickness, Settings.EquipmentGreatArrowColor, false);
                    if (ImGui.IsMouseHoveringRect(pos, pos + size, false))
                    {
                        ImGui.BeginTooltip();
                        ImGui.TextUnformatted("GREAT");
                        foreach (var (rule, value) in match.Hits)
                            ImGui.TextUnformatted(EquipmentModTypeName(rule.Type) +
                                (rule.IsTotal ? $"  {value:0.#} / {rule.Threshold}" : $"  T{value} / T{rule.Threshold}"));
                        ImGui.EndTooltip();
                    }
                }
                return true;
            }

            if (isWaystone && !Settings.EnableWaystoneManager) return false;
            if (isTablet && !Settings.EnableTabletManager) return false;
            if (isJewel && !Settings.EnableJewelManager) return false;

            var rarity = item.Rarity ?? Rarity.Normal;

            if (isWaystone && Settings.HideNormalWaystones && rarity == GameHelper.RemoteEnums.Rarity.Normal) return false;

            int tier = 0;
            if (isWaystone)
            {
                // Prefer the stable metadata ID, including MapKeyTier15 on non-English clients.
                var match = System.Text.RegularExpressions.Regex.Match(path ?? "",
                    @"(?i)(?:MapKey|Waystone)(?:Tier)?(\d+)$");
                if (!match.Success)
                    match = System.Text.RegularExpressions.Regex.Match(name ?? "", @"(?i)(?:Tier|階級)\s*(\d+)");
                int.TryParse(match.Groups[1].Value, out tier);

                if (tier < Settings.MinTier) return false;
            }

            bool isBad = false;
            bool isGood = false;
            bool isGreat = false;
            bool isGod = false;

            int sumRarity = 0;
            int sumPackSize = 0;
            int sumMonstRarity = 0;
            int sumEffect = 0;
            int sumDropChance = 0;
            int revives = 5;
            int explicitModsCount = 0;

            int tabletGoodCount = 0;
            int jewelGoodCount = 0;

            if (item.Rarity.HasValue)
            {
                explicitModsCount = item.ExplicitMods.Count;
                revives = Math.Clamp(6 - explicitModsCount, 0, 5);
                var stats = item.Waystone;
                bool hasMemoryStats = stats?.HasStats == true;
                sumDropChance = (stats?.DropChance ?? 0) + (stats?.Quality ?? 0);
                sumRarity = stats?.Rarity ?? 0;
                sumPackSize = stats?.PackSize ?? 0;
                sumMonstRarity = stats?.MonsterRarity ?? 0;
                sumEffect = stats?.Effectiveness ?? 0;
                var allRawMods = item.ImplicitMods.Concat(item.ExplicitMods).Concat(item.EnchantMods)
                    .Select(mod => (name: mod.Name, vals: (v0: mod.First, v1: mod.Second)));

                var matchedJewelPatternIds = new HashSet<string>();

                foreach (var mod in allRawMods)
                {
                    if (string.IsNullOrEmpty(mod.name)) continue;

                    string lowerName = mod.name.ToLowerInvariant();
                    float rawVal = float.IsNaN(mod.vals.v0) ? 0f : mod.vals.v0;
                    if (rawVal == 0f) rawVal = float.IsNaN(mod.vals.v1) ? 0f : mod.vals.v1;
                    int intVal = (int)rawVal;

                    if (lowerName.Contains("revive"))
                    {
                        revives = intVal;
                    }
                    else if (!hasMemoryStats && sumPackSize == 0 && (lowerName.Contains("packsize") || lowerName.Contains("pack_size")) && Data.ModDatabase.Waystone(mod.name) == null)
                    {
                        sumPackSize = intVal;
                    }

                    if (isWaystone)
                    {
                        var def = Data.ModDatabase.Waystone(mod.name);

                        if (def != null)
                        {
                            if (!hasMemoryStats)
                            {
                                sumRarity += def.ItemRarity;
                                sumPackSize += def.PackSize;
                                sumMonstRarity += def.MonsterRarity;
                                sumEffect += def.MonsterEffectiveness;
                                sumDropChance += def.WaystoneDropChance;
                            }

                            if (Settings.BadModPatterns.Contains(def.Id))
                            {
                                isBad = true;
                            }
                            if (Settings.GoodModPatterns.Contains(def.Id))
                            {
                                isGood = true;
                            }
                        }
                    }
                    else if (isTablet)
                    {
                        string tabletType = "Breach Tablet";
                        if (!string.IsNullOrEmpty(name))
                        {
                            if (name.Contains("Breach")) tabletType = "Breach Tablet";
                            else if (name.Contains("Expedition")) tabletType = "Expedition Tablet";
                            else if (name.Contains("Delirium")) tabletType = "Delirium Tablet";
                            else if (name.Contains("Ritual")) tabletType = "Ritual Tablet";
                            else if (name.Contains("Irradiated")) tabletType = "Irradiated Tablet";
                            else if (name.Contains("Overseer")) tabletType = "Overseer Tablet";
                            else if (name.Contains("Abyss")) tabletType = "Abyss Tablet";
                            else if (name.Contains("Temple") || name.Contains("Incursion")) tabletType = "Temple Tablet";
                            else
                            {
                                if (path.Contains("BreachAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Breach Tablet";
                                else if (path.Contains("ExpeditionAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Expedition Tablet";
                                else if (path.Contains("DeliriumAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Delirium Tablet";
                                else if (path.Contains("RitualAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Ritual Tablet";
                                else if (path.Contains("GenericAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Irradiated Tablet";
                                else if (path.Contains("MapBossAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Overseer Tablet";
                                else if (path.Contains("AbyssAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Abyss Tablet";
                                else if (path.Contains("IncursionAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Temple Tablet";
                            }
                        }
                        else
                        {
                            if (path.Contains("BreachAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Breach Tablet";
                            else if (path.Contains("ExpeditionAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Expedition Tablet";
                            else if (path.Contains("DeliriumAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Delirium Tablet";
                            else if (path.Contains("RitualAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Ritual Tablet";
                            else if (path.Contains("GenericAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Irradiated Tablet";
                            else if (path.Contains("MapBossAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Overseer Tablet";
                            else if (path.Contains("AbyssAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Abyss Tablet";
                            else if (path.Contains("IncursionAugment", StringComparison.OrdinalIgnoreCase)) tabletType = "Temple Tablet";
                        }

                        if (Settings.TabletProfiles != null && Settings.TabletProfiles.TryGetValue(tabletType, out var profile))
                        {
                            var def = Data.ModDatabase.Tablet(mod.name);

                            if (def != null)
                            {
                                bool passesRollCheck = true;
                                if (def.MinRoll != def.MaxRoll && profile.ModRequiredMinRolls.TryGetValue(def.Id, out float reqMin))
                                {
                                    float val0 = float.IsNaN(mod.vals.v0) ? 0f : mod.vals.v0;
                                    float val1 = float.IsNaN(mod.vals.v1) ? 0f : mod.vals.v1;
                                    float val = Math.Abs(val0 != 0f ? val0 : val1);
                                    if (val > 0 && val < reqMin)
                                    {
                                        passesRollCheck = false;
                                    }
                                }

                                if (profile.GodModPatterns.Contains(def.Id) && passesRollCheck)
                                {
                                    isGod = true;
                                }
                                if (profile.BadModPatterns.Contains(def.Id))
                                {
                                    isBad = true;
                                }
                                if (profile.GoodModPatterns.Contains(def.Id) && passesRollCheck)
                                {
                                    isGood = true;
                                    tabletGoodCount++;
                                }
                            }
                        }
                    }
                    else if (isJewel)
                    {
                        // Profile Groups evaluation is handled after raw mods scan
                    }
                }

                if (isWaystone)
                {
                    bool candidate = true;
                    int activeFilters = 0;

                    if (Settings.FilterGreatRarity) { activeFilters++; if (sumRarity < Settings.MinGreatRarity) candidate = false; }
                    if (Settings.FilterGreatPackSize) { activeFilters++; if (sumPackSize < Settings.MinGreatPackSize) candidate = false; }
                    if (Settings.FilterGreatMonstRarity) { activeFilters++; if (sumMonstRarity < Settings.MinGreatMonstRarity) candidate = false; }
                    if (Settings.FilterGreatEffect) { activeFilters++; if (sumEffect < Settings.MinGreatEffect) candidate = false; }
                    if (Settings.FilterGreatDropChance) { activeFilters++; if (sumDropChance < Settings.MinGreatDropChance) candidate = false; }
                    if (Settings.FilterGreatExplicitMods) { activeFilters++; if (explicitModsCount < Settings.MinGreatExplicitMods) candidate = false; }
                    if (Settings.FilterGreatMaxExplicitMods) { activeFilters++; if (explicitModsCount > Settings.MaxGreatExplicitMods) candidate = false; }

                    isGreat = activeFilters > 0 && candidate;
                }
                else if (isTablet)
                {
                    if (isGod || tabletGoodCount >= Settings.MinGoodModsToIgnoreBad)
                    {
                        isBad = false;
                        isGood = true;
                    }

                    if (!isGod && tabletGoodCount < Settings.MinTabletGoodModsToHighlight)
                    {
                        isGood = false;
                    }

                    if (Settings.FilterTabletGreat)
                    {
                        isGreat = isGod || tabletGoodCount >= Settings.MinTabletGoodMods;
                    }
                }
                else if (isJewel)
                {
                    string itemPath = path ?? "";
                    string itemName = name ?? "";
                    string combinedInfo = $"{itemName} {internalNameStr} {itemPath}";

                    bool isTimeLost = combinedInfo.Contains("Time-Lost", StringComparison.OrdinalIgnoreCase) || combinedInfo.Contains("TimeLost", StringComparison.OrdinalIgnoreCase);

                    string categoryKey = "Sapphire";
                    if (combinedInfo.Contains("Emerald", StringComparison.OrdinalIgnoreCase) || combinedInfo.Contains("JewelDex", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryKey = isTimeLost ? "Time-Lost Emerald" : "Emerald";
                    }
                    else if (combinedInfo.Contains("Ruby", StringComparison.OrdinalIgnoreCase) || combinedInfo.Contains("JewelStr", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryKey = isTimeLost ? "Time-Lost Ruby" : "Ruby";
                    }
                    else if (combinedInfo.Contains("Sapphire", StringComparison.OrdinalIgnoreCase) || combinedInfo.Contains("JewelInt", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryKey = isTimeLost ? "Time-Lost Sapphire" : "Sapphire";
                    }
                    else if (combinedInfo.Contains("Diamond", StringComparison.OrdinalIgnoreCase) || combinedInfo.Contains("JewelStat", StringComparison.OrdinalIgnoreCase) || combinedInfo.Contains("JewelAll", StringComparison.OrdinalIgnoreCase))
                    {
                        categoryKey = isTimeLost ? "Time-Lost Diamond" : "Diamond";
                    }

                    bool satisfiesAnyGroup = false;

                    if (Settings.JewelCategoryGroups.TryGetValue(categoryKey, out var groupList) && groupList != null && groupList.Count > 0)
                    {
                        foreach (var group in groupList)
                        {
                            if (group.ModPatternIds == null || group.ModPatternIds.Count == 0) continue;

                            int groupMatchCount = 0;
                            var matchedGroupPatternIds = new HashSet<string>();

                            foreach (var mod in allRawMods)
                            {
                                if (string.IsNullOrEmpty(mod.name)) continue;

                                foreach (var patternId in group.ModPatternIds)
                                {
                                    if (matchedGroupPatternIds.Contains(patternId)) continue;

                                    var def = Data.ModDatabase.Jewel(patternId);
                                    if (def == null) continue;

                                    if (IsJewelModMatch(mod.name, def))
                                    {
                                        bool passesRollCheck = true;
                                        if (def.MinRoll != def.MaxRoll && group.ModRequiredMinRolls != null && group.ModRequiredMinRolls.TryGetValue(def.Id, out float reqMin))
                                        {
                                            float val0 = float.IsNaN(mod.vals.v0) ? 0f : mod.vals.v0;
                                            float val1 = float.IsNaN(mod.vals.v1) ? 0f : mod.vals.v1;
                                            float val = Math.Abs(val0 != 0f ? val0 : val1);
                                            if (val > 0 && val < reqMin) passesRollCheck = false;
                                        }

                                        if (passesRollCheck)
                                        {
                                            matchedGroupPatternIds.Add(patternId);
                                            groupMatchCount++;
                                            break;
                                        }
                                    }
                                }
                            }

                            if (groupMatchCount >= group.MinMatchCount)
                            {
                                satisfiesAnyGroup = true;
                                jewelGoodCount = Math.Max(jewelGoodCount, groupMatchCount);
                                break;
                            }
                        }
                    }
                    else
                    {
                        if (jewelGoodCount >= Settings.MinJewelGoodModsToHighlight)
                        {
                            satisfiesAnyGroup = true;
                        }
                    }

                    isGood = satisfiesAnyGroup;

                    if (Settings.FilterJewelGreat)
                    {
                        isGreat = jewelGoodCount >= Settings.MinJewelGoodMods;
                    }
                }
            }

            // Check whether a value satisfies the enabled minimum and maximum bounds.
            static bool MatchRange(
                int value,
                bool useMin, int min,
                bool useMax, int max)
            {
                return (useMin || useMax)
                    && (!useMin || value >= min)
                    && (!useMax || value <= max);
            }

            // Normal filtering uses OR logic across different attributes.
            bool normalMatch = false;

            if (isWaystone)
            {
                normalMatch =
                    MatchRange(
                        sumRarity,
                        Settings.FilterMinItemRarity, Settings.MinItemRarity,
                        Settings.FilterMaxItemRarity, Settings.MaxItemRarity)

                    || MatchRange(
                        sumPackSize,
                        Settings.FilterMinPackSize, Settings.MinPackSize,
                        Settings.FilterMaxPackSize, Settings.MaxPackSize)

                    || MatchRange(
                        sumMonstRarity,
                        Settings.FilterMinMonsterRarity, Settings.MinMonsterRarity,
                        Settings.FilterMaxMonsterRarity, Settings.MaxMonsterRarity)

                    || MatchRange(
                        sumEffect,
                        Settings.FilterMinMonsterEffectiveness,
                        Settings.MinMonsterEffectiveness,
                        Settings.FilterMaxMonsterEffectiveness,
                        Settings.MaxMonsterEffectiveness)

                    || MatchRange(
                        sumDropChance,
                        Settings.FilterMinWaystoneDropChance,
                        Settings.MinWaystoneDropChance,
                        Settings.FilterMaxWaystoneDropChance,
                        Settings.MaxWaystoneDropChance)

                    || MatchRange(
                        explicitModsCount,
                        Settings.FilterMinExplicitMods, Settings.MinExplicitMods,
                        Settings.FilterMaxExplicitMods, Settings.MaxExplicitMods);

                // Revive count is a shared constraint for both normal and great filters.
                if (Settings.FilterMaxRevives &&
                    revives > Settings.MaxRevivesAvailable)
                {
                    normalMatch = false;
                    isGreat = false;
                }
            }

            // Evaluate normal and great filters independently
            if (isWaystone)
            {
                bool numericMatched = normalMatch || isGreat;

                // Preserve optional bad-mod filtering.
                if (Settings.FilterBadModsOnlyOnHighlighted &&
                    isBad && !numericMatched)
                {
                    isBad = false;
                }

                // Skip rendering when neither numeric nor mod-based criteria match.
                if (!numericMatched && !isGood && !isBad)
                {
                    return false;
                }
            }
            else if ((isTablet || isJewel) && !isBad && !isGood)
            {
                return false;
            }

            float scale = size.X / 52.0f;
            float margin = Settings.BorderMargin * scale; // Adaptive margin for 4K scaling where bounding boxes overlap
            float activeBorderThickness = 0f;

            bool showModBorder = (isWaystone && Settings.ShowModBorder) || (isTablet && Settings.ShowTabletModBorder) || (isJewel && Settings.EnableJewelManager);

            if (isTablet && isBad && Settings.DisableBadTabletHighlight)
            {
                return false;
            }

            bool shouldDrawModBorder = isWaystone
                ? (normalMatch || isGood || isBad)
                : (isBad || isGood);

            if (showModBorder && shouldDrawModBorder)
            {
                Vector4 borderCol = isJewel
                    ? (isBad ? Settings.JewelBadColor : Settings.JewelGoodColor)
                    : (isTablet
                        ? (isBad ? Settings.TabletBadColor : Settings.TabletGoodColor)
                        : (isBad ? Settings.BadColor : Settings.GoodColor));
                float thickness = isBad ? Settings.BorderThickness : Math.Max(1.5f, Settings.BorderThickness - 0.5f);
                int style = isBad ? Settings.FrameStyleBad : Settings.FrameStyleGood;

                activeBorderThickness = thickness;
                float halfThickness = thickness / 2.0f;
                float inset = margin + halfThickness;

                AddStyledRect(ImGui.GetBackgroundDrawList(), pos + new Vector2(inset, inset), pos + size - new Vector2(inset, inset), ImGuiHelper.Color(borderCol), thickness, style);
            }

            if ((isWaystone || isTablet || isJewel) && Settings.ShowRarityBorder)
            {
                Vector4 rarityCol = rarity switch
                {
                    GameHelper.RemoteEnums.Rarity.Normal => Settings.NormalRarityColor,
                    GameHelper.RemoteEnums.Rarity.Magic => Settings.MagicRarityColor,
                    GameHelper.RemoteEnums.Rarity.Rare => Settings.RareRarityColor,
                    GameHelper.RemoteEnums.Rarity.Unique => new Vector4(1f, 0.5f, 0f, 1f),
                    _ => Settings.NormalRarityColor
                };

                float offset = margin + activeBorderThickness;
                float sizeVal = Settings.RarityIndicatorSize;
                var p0 = pos + new Vector2(size.X - offset - sizeVal, offset);
                var p1 = pos + new Vector2(size.X - offset, offset);
                var p2 = pos + new Vector2(size.X - offset, offset + sizeVal);
                ImGui.GetBackgroundDrawList().AddTriangleFilled(p0, p1, p2, ImGuiHelper.Color(rarityCol));
            }

            if (isGreat)
            {
                Vector4 arrowCol = isJewel ? Settings.JewelColorGreat : (isTablet ? Settings.TabletColorGreat : Settings.ColorGreat);
                DrawGreatIndicator(pos, size, activeBorderThickness, arrowCol, Settings.ShowRarityBorder);
            }
            // Negative warnings and rarity corners alone are not withdrawal targets.
            return !isBad && (isGreat || (showModBorder && shouldDrawModBorder));
        }

        private void DrawGreatIndicator(Vector2 pos, Vector2 size, float borderThickness, Vector4 color, bool showRarityCorner)
        {
            float scale = size.X / 52.0f;
            float arrowSize = Settings.GreatIndicatorSize * scale;
            bool drawSword = Settings.GreatStyle == 2 && this.greatSwordTexture != IntPtr.Zero;
            // UV bounds fit the bundled sword, excluding the wide transparent margins.
            var swordUvMin = new Vector2(0.43f, 0.015f);
            var swordUvMax = new Vector2(0.57f, 0.985f);
            float markerHeight = drawSword ? arrowSize * 3f : arrowSize;
            float markerWidth = drawSword
                ? markerHeight * this.greatSwordAspect * (swordUvMax.X - swordUvMin.X) / (swordUvMax.Y - swordUvMin.Y)
                : arrowSize;
            float padding = Settings.BorderMargin * scale + Math.Max(0f, borderThickness) + 4.0f * scale;
            Vector2 topTip = Settings.GreatIndicatorPosition switch
            {
                0 => pos + new Vector2(padding + markerWidth / 2, padding),
                1 => pos + new Vector2(size.X - padding - markerWidth / 2, padding + (showRarityCorner ? Settings.RarityIndicatorSize : 0f)),
                2 => pos + new Vector2(padding + markerWidth / 2, size.Y - padding - markerHeight),
                3 => pos + new Vector2(size.X - padding - markerWidth / 2, size.Y - padding - markerHeight),
                _ => pos + new Vector2(padding + markerWidth / 2, padding)
            };
            var dl = ImGui.GetBackgroundDrawList();
            if (drawSword)
            {
                var swordSize = new Vector2(markerWidth, markerHeight);
                Vector2 swordMin = topTip - new Vector2(swordSize.X / 2, 0);
                dl.AddImage(this.greatSwordTexture, swordMin, swordMin + swordSize, swordUvMin, swordUvMax, 0xFFFFFFFF);
                return;
            }
            if (Settings.GreatStyle == 1 && this.greatCoinTexture != IntPtr.Zero)
            {
                Vector2 coinMin = topTip - new Vector2(arrowSize / 2, 0);
                dl.AddImage(this.greatCoinTexture, coinMin, coinMin + new Vector2(arrowSize), Vector2.Zero, Vector2.One, 0xFFFFFFFF);
                return;
            }
            dl.AddTriangleFilled(topTip, topTip + new Vector2(-arrowSize / 2, arrowSize), topTip + new Vector2(arrowSize / 2, arrowSize), ImGuiHelper.Color(color));
            dl.AddTriangle(topTip, topTip + new Vector2(-arrowSize / 2, arrowSize), topTip + new Vector2(arrowSize / 2, arrowSize), 0xFF000000, Math.Max(1.0f, 1.5f * scale));
        }

        private static bool IsEquipment(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.StartsWith("Metadata/Items/Weapons/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Metadata/Items/Armours/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Metadata/Items/Rings/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Metadata/Items/Amulets/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Metadata/Items/Belts/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Metadata/Items/Quivers/", StringComparison.OrdinalIgnoreCase);
        }

        private void AddStyledRect(ImDrawListPtr dl, Vector2 min, Vector2 max, uint color, float thickness, int style)
        {
            if (style == 0)
            {
                dl.AddRect(min, max, color, 3.0f, ImDrawFlags.RoundCornersAll, thickness);
                return;
            }

            float step = (style == 1) ? 10.0f : 4.0f;
            float space = (style == 1) ? 5.0f : 4.0f;

            DrawDashedLine(dl, new Vector2(min.X, min.Y), new Vector2(max.X, min.Y), color, thickness, step, space);
            DrawDashedLine(dl, new Vector2(max.X, min.Y), new Vector2(max.X, max.Y), color, thickness, step, space);
            DrawDashedLine(dl, new Vector2(max.X, max.Y), new Vector2(min.X, max.Y), color, thickness, step, space);
            DrawDashedLine(dl, new Vector2(min.X, max.Y), new Vector2(min.X, min.Y), color, thickness, step, space);
        }

        private void DrawDashedLine(ImDrawListPtr dl, Vector2 start, Vector2 end, uint color, float thickness, float step, float space)
        {
            Vector2 diff = end - start;
            float fullLen = diff.Length();
            if (fullLen <= 0) return;
            Vector2 dir = diff / fullLen;

            float currentLen = 0;
            while (currentLen < fullLen)
            {
                float lineLen = Math.Min(step, fullLen - currentLen);
                dl.AddLine(start + dir * currentLen, start + dir * (currentLen + lineLen), color, thickness);
                currentLen += lineLen + space;
            }
        }

        private void DrawModListUI(string title, List<string> currentList, List<string> targetList, Vector4 color, bool isCurrentlyBad)
        {
            ImGui.TextColored(color, title);
            if (currentList.Count == 0) ImGui.TextDisabled(PluginText.T("stashutility.list_empty", "   (List empty)"));

            for (int i = 0; i < currentList.Count; i++)
            {
                string id = currentList[i];
                var defW = Data.ModDatabase.AllWaystoneMods.FirstOrDefault(m => m.Id == id);
                var defT = Data.ModDatabase.AllTabletMods.FirstOrDefault(m => m.Id == id);
                string name = defW?.Name ?? defT?.Name ?? id;

                ImGui.PushID(title + id);
                if (ImGui.Button("X"))
                {
                    currentList.RemoveAt(i);
                    SaveSettings();
                    ImGui.PopID();
                    break;
                }
                ImGui.SameLine();
                ImGui.TextUnformatted(name);
                ImGui.SameLine();

                string moveLabel = isCurrentlyBad
                    ? PluginText.T("stashutility.set_good", "Set GOOD")
                    : PluginText.T("stashutility.set_bad", "Set BAD");
                if (ImGui.SmallButton(moveLabel))
                {
                    targetList.Add(id);
                    currentList.RemoveAt(i);
                    SaveSettings();
                    ImGui.PopID();
                    break;
                }
                ImGui.PopID();
            }
        }

        private static readonly System.Text.RegularExpressions.Regex RangeRegex =
            new System.Text.RegularExpressions.Regex(@"\([^)]*\)", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex DigitsRegex =
            new System.Text.RegularExpressions.Regex(@"\d+", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex CleanRegex =
            new System.Text.RegularExpressions.Regex(@"[^a-zA-Z%\s]", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static readonly System.Text.RegularExpressions.Regex SpacesRegex =
            new System.Text.RegularExpressions.Regex(@"\s+", System.Text.RegularExpressions.RegexOptions.Compiled);

        private string NormalizeForMatching(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;

            // Remove ranges in parentheses like (36-40) or (-8--6)
            var result = RangeRegex.Replace(input, "");

            // Remove digits
            result = DigitsRegex.Replace(result, "");

            // Remove everything except letters, % and whitespace
            result = CleanRegex.Replace(result, "");

            // Normalize spaces to single spaces and lowercase
            result = SpacesRegex.Replace(result, " ").Trim().ToLowerInvariant();

            return result;
        }

        private static bool IsGeneralMod(Data.TabletMod m)
        {
            return !m.Id.Contains("Breach", StringComparison.OrdinalIgnoreCase)
                && !m.Id.Contains("Expedition", StringComparison.OrdinalIgnoreCase)
                && !m.Id.Contains("Delirium", StringComparison.OrdinalIgnoreCase)
                && !m.Id.Contains("Abyss", StringComparison.OrdinalIgnoreCase)
                && !m.Id.Contains("Incursion", StringComparison.OrdinalIgnoreCase)
                && !m.Id.Contains("Ritual", StringComparison.OrdinalIgnoreCase)
                && !m.Id.Contains("Irradiated", StringComparison.OrdinalIgnoreCase);
        }

        private void DrawModConfigRow(TabletProfile profile, string tabId, Data.TabletMod mod)
        {
            bool isGood = profile.GoodModPatterns.Contains(mod.Id);
            bool isBad = profile.BadModPatterns.Contains(mod.Id);
            bool isGod = profile.GodModPatterns.Contains(mod.Id);

            ImGui.TextWrapped(mod.Name.Replace("%", "%%"));

            if (ImGui.Checkbox(PluginText.Label("stashutility.tablet.good", "Good", $"g_{tabId}_{mod.Id}"), ref isGood))
            {
                if (isGood) { profile.GoodModPatterns.Add(mod.Id); profile.BadModPatterns.Remove(mod.Id); profile.GodModPatterns.Remove(mod.Id); }
                else { profile.GoodModPatterns.Remove(mod.Id); }
                SaveSettings();
            }
            ImGui.SameLine(100f);
            if (ImGui.Checkbox(PluginText.Label("stashutility.tablet.bad", "Bad", $"b_{tabId}_{mod.Id}"), ref isBad))
            {
                if (isBad) { profile.BadModPatterns.Add(mod.Id); profile.GoodModPatterns.Remove(mod.Id); profile.GodModPatterns.Remove(mod.Id); }
                else { profile.BadModPatterns.Remove(mod.Id); }
                SaveSettings();
            }
            ImGui.SameLine(190f);
            if (ImGui.Checkbox(PluginText.Label("stashutility.tablet.god", "God", $"god_{tabId}_{mod.Id}"), ref isGod))
            {
                if (isGod) { profile.GodModPatterns.Add(mod.Id); profile.GoodModPatterns.Remove(mod.Id); profile.BadModPatterns.Remove(mod.Id); }
                else { profile.GodModPatterns.Remove(mod.Id); }
                SaveSettings();
            }
            ImGuiHelper.ToolTip(PluginText.T("stashutility.tablet.god_tooltip", "A God mod immediately flags the tablet as Good/Great, ignoring any Bad mods."));

            if ((isGood || isGod) && mod.MinRoll != mod.MaxRoll)
            {
                if (!profile.ModRequiredMinRolls.ContainsKey(mod.Id))
                    profile.ModRequiredMinRolls[mod.Id] = mod.MinRoll;
                float requiredRoll = profile.ModRequiredMinRolls[mod.Id];
                ImGui.Indent(20f);
                int intRoll = (int)requiredRoll;
                ImGui.SetNextItemWidth(150f);
                string formatStr = mod.Name.Contains("%") ? "%d%%" : "%d";
                if (ImGui.SliderInt($"Req. Min Roll##min_{tabId}_{mod.Id}", ref intRoll, (int)mod.MinRoll, (int)mod.MaxRoll, formatStr))
                {
                    profile.ModRequiredMinRolls[mod.Id] = (float)intRoll;
                    SaveSettings();
                }
                ImGui.Unindent(20f);
            }
            ImGui.Separator();
        }
    }
}
