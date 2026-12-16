using MarketData;
namespace LootTracker
{
    using System;
    using System.Collections.Generic;
    using GameHelper;
    using GameHelper.Plugin;
    using ImGuiNET;

    public sealed partial class LootTrackerCore
    {
        // Game-UI scale factor applied to the bars' font and fixed metrics: the auto factor
        // (DisplaySize.Y / 1600 — the game's own UI height-scale base) times the manual UiScale knob,
        // so the overlay shrinks/grows with the HUD across resolutions instead of clipping its content.
        private float UiScaleFactor()
        {
            float auto = ImGui.GetIO().DisplaySize.Y / 1600f;
            return Math.Clamp(auto * this.Settings.UiScale, 0.5f, 3f);
        }

        // True when overlay values should be shown in Divine only: the user opted in AND a live
        // Divine→Exalted rate exists to convert by. While the rate is unknown we keep Exalted so the
        // numbers never blank out.
        private bool DivineOnly =>
            this.Settings.ShowPricesInDivineOnly && Market.DivineToExaltedRate > 0;

        // ── Map strip ────────────────────────────────────────────────────
        // A slim, click-through line pinned to the bottom of the game window (right side by default),
        // shown while on a map so it doesn't block the run: "<map> · <timer> · <+X ex>". Sits just
        // above the experience bar via a manual offset (BarBottomOffset) — GameHelper doesn't expose
        // the XP element's scaled screen rect to plugins, so we anchor to the viewport bottom edge.
        private void DrawMapBar()
        {
            // Anchor the strip's bottom edge to the experience-bar element (its real scaled screen rect,
            // so it tracks resolution / UI scale), on the chosen side, then lift it by BarBottomOffset so
            // it clears the bar. Falls back to the viewport bottom if the element can't be resolved.
            float anchorX, anchorY;
            if (TryGetExperienceBarRect(out var xpPos, out var xpSize))
            {
                anchorY = xpPos.Y - this.Settings.BarBottomOffset;
                anchorX = this.Settings.BarOnRight ? xpPos.X + xpSize.X : xpPos.X;
            }
            else
            {
                var vp = ImGui.GetMainViewport();
                const float margin = 8f;
                anchorX = this.Settings.BarOnRight ? vp.Pos.X + vp.Size.X - margin : vp.Pos.X + margin;
                anchorY = vp.Pos.Y + vp.Size.Y - this.Settings.BarBottomOffset;
            }

            var pivot = new System.Numerics.Vector2(this.Settings.BarOnRight ? 1f : 0f, 1f);
            ImGui.SetNextWindowPos(new System.Numerics.Vector2(anchorX, anchorY), ImGuiCond.Always, pivot);
            ImGui.SetNextWindowBgAlpha(Math.Clamp(this.Settings.BarOpacity, 0f, 1f));
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs |
                ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize |
                ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoMove;
            if (!ImGui.Begin("##loottracker_bar", flags))
            {
                ImGui.End();
                return;
            }

            ImGui.SetWindowFontScale(this.UiScaleFactor());

            var gained = this.CurrentGainedLive();
            double ex = this.ValueOf(gained, out _, out _);
            string name = this.current?.Name ?? "—";
            var col = ex >= 0 ? GreenCol : RedCol;
            const float gap = 14f;   // space between segments
            const float pad = 5f;    // space between an icon and its value

            // [map] name
            if (this.DrawInlineIcon("Map")) ImGui.SameLine(0f, pad);
            ImGui.TextUnformatted(name);

            // [time] mm:ss
            ImGui.SameLine(0f, gap);
            if (this.DrawInlineIcon("Time")) ImGui.SameLine(0f, pad);
            ImGui.TextUnformatted(FormatDuration(this.CurrentLiveTime()));

            var rate = Market.DivineToExaltedRate;
            if (this.DivineOnly)
            {
                // +Y [divine] only — Exalted hidden by user choice.
                ImGui.SameLine(0f, gap);
                ImGui.TextColored(col, $"{ex / rate:+0.##;-0.##;0}");
                ImGui.SameLine(0f, pad);
                this.DrawInlineIcon("Divine");
            }
            else
            {
                // +X [exalt]
                ImGui.SameLine(0f, gap);
                ImGui.TextColored(col, $"{ex:+0;-0;0}");
                ImGui.SameLine(0f, pad);
                this.DrawInlineIcon("Exalt");

                // (+Y [divine])  — same profit converted to Divine, shown only when the rate is known
                if (rate > 0)
                {
                    var div = ex / rate;
                    ImGui.SameLine(0f, gap);
                    ImGui.TextColored(col, $"({div:+0.0;-0.0;0}");
                    ImGui.SameLine(0f, pad);
                    if (this.DrawInlineIcon("Divine")) ImGui.SameLine(0f, 1f);
                    ImGui.TextColored(col, ")");
                }
            }

            // <n>[normal] <n>[magic] <n>[rare] <n>[unique]  — monsters slain this run, by rarity.
            if (this.Settings.ShowKills && this.current != null)
            {
                var k = this.current.Kills;
                ImGui.SameLine(0f, gap);
                this.DrawKillStat("NormalMob", k[0]);
                ImGui.SameLine(0f, gap);
                this.DrawKillStat("MagicMob", k[1]);
                ImGui.SameLine(0f, gap);
                this.DrawKillStat("RareMob", k[2]);
                ImGui.SameLine(0f, gap);
                this.DrawKillStat("UniqueMob", k[3]);
            }

            ImGui.End();
        }

        // (Map-strip unpriced "+N?" hint intentionally omitted — too noisy while running.)

        // Renders "<count><icon>" inline (count then the rarity icon), the layout used for the
        // kill tallies on the strip. Falls back to count-only text when the icon isn't loaded.
        private void DrawKillStat(string iconKey, int count)
        {
            ImGui.TextUnformatted(count.ToString());
            if (this.iconHandles.TryGetValue(iconKey, out var handle) && handle != IntPtr.Zero)
            {
                ImGui.SameLine(0f, 4f);
                var s = ImGui.GetTextLineHeight();
                ImGui.Image(handle, new System.Numerics.Vector2(s, s));
            }
        }

        // ── Compact hideout bar ──────────────────────────────────────────
        // A session readout pinned into the empty band above the bottom HUD; the sole hideout/town UI.
        // Its bottom edge sits at the same viewport line as the map strip (BarBottomOffset up from the
        // window bottom) so it clears the HUD. Its width is the user-set CompactWidth but is always
        // clamped to the experience-bar width so it can't spill past it; once narrower than the bar it's
        // pinned to the chosen side of the XP bar via the same BarOnRight knob as the map strip. A pure
        // read-out (the New-session button lives in the plugin settings now).
        private void DrawCompactBar()
        {
            float h = Math.Clamp(this.Settings.CompactHeight, 60f, 400f);
            float reqW = Math.Max(this.Settings.CompactWidth, 200f);
            float x, y, w, pivotX;
            if (TryGetExperienceBarRect(out var xpPos, out var xpSize))
            {
                w = Math.Min(xpSize.X, reqW);
                y = xpPos.Y - this.Settings.BarBottomOffset; // bottom edge lifted off the XP bar
                // Capped narrower than the XP bar — pin it to the chosen side of the bar.
                x = this.Settings.BarOnRight ? xpPos.X + xpSize.X : xpPos.X;
                pivotX = this.Settings.BarOnRight ? 1f : 0f;
            }
            else
            {
                var vp = ImGui.GetMainViewport();
                const float margin = 8f;
                w = Math.Min(vp.Size.X - 220f, reqW);
                x = this.Settings.BarOnRight ? vp.Pos.X + vp.Size.X - margin : vp.Pos.X + margin;
                y = vp.Pos.Y + vp.Size.Y - this.Settings.BarBottomOffset;
                pivotX = this.Settings.BarOnRight ? 1f : 0f;
            }

            ImGui.SetNextWindowPos(new System.Numerics.Vector2(x, y), ImGuiCond.Always, new System.Numerics.Vector2(pivotX, 1f));
            ImGui.SetNextWindowSize(new System.Numerics.Vector2(w, h), ImGuiCond.Always);
            ImGui.SetNextWindowBgAlpha(Math.Clamp(this.Settings.BarOpacity, 0f, 1f));
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoNav |
                ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
                ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoScrollbar;
            if (!ImGui.Begin("##loottracker_compact", flags))
            {
                ImGui.End();
                return;
            }

            float s = this.UiScaleFactor();
            ImGui.SetWindowFontScale(s);

            this.SessionTotals(out var totalActive, out var totalEx);
            int maps = this.completed.Count;
            double perHour = totalActive.TotalHours > 0 ? totalEx / totalActive.TotalHours : 0;
            TimeSpan avgTime = maps > 0 ? totalActive / maps : TimeSpan.Zero;
            double avgProfit = maps > 0 ? totalEx / maps : 0;
            var rate = Market.DivineToExaltedRate;
            float colGap = 28f * s;

            // Column 1 — per-map aggregates (with icons). The New-session button now lives in the
            // plugin settings, so the bar is a pure read-out and the left band is freed for the table.
            ImGui.BeginGroup();
            if (this.DrawInlineIcon("Map")) ImGui.SameLine(0f, 5f);
            ImGui.Text(this.LF("lt.maps", "Maps: {0}", maps));
            if (this.DrawInlineIcon("Time")) ImGui.SameLine(0f, 5f);
            ImGui.Text(this.LF("lt.avg_time", "AVG Time: {0}", FormatDuration(avgTime)));
            if (this.DivineOnly)
            {
                if (this.DrawInlineIcon("Divine")) ImGui.SameLine(0f, 5f);
                ImGui.Text(this.LF("lt.avg_profit_div", "AVG Profit: {0:0.##} Div", avgProfit / rate));
            }
            else
            {
                if (this.DrawInlineIcon("Exalt")) ImGui.SameLine(0f, 5f);
                ImGui.Text(this.LF("lt.avg_profit_ex", "AVG Profit: {0:0} Ex", avgProfit));
            }

            ImGui.EndGroup();

            // Column 2 — totals in Divine + the session clock (kept narrow so the table gets the width).
            ImGui.SameLine(0f, colGap);
            ImGui.BeginGroup();
            var totalCol = totalEx >= 0 ? GreenCol : RedCol;
            var hourCol = perHour >= 0 ? GreenCol : RedCol;
            string totalDiv = rate > 0 ? $"{totalEx / rate:0.0}" : "—";
            string hourDiv = rate > 0 ? $"{perHour / rate:0.0}" : "—";

            // Total [div] <n>
            ImGui.TextColored(totalCol, this.L("lt.total", "Total"));
            ImGui.SameLine(0f, 5f);
            if (this.DrawInlineIcon("Divine")) ImGui.SameLine(0f, 4f);
            ImGui.TextColored(totalCol, totalDiv);

            // [div] <n> / hour
            if (this.DrawInlineIcon("Divine")) ImGui.SameLine(0f, 4f);
            ImGui.TextColored(hourCol, this.LF("lt.per_hour_short", "{0} / hour", hourDiv));

            // Session: <timer> (moved here from the old controls column so each band is 3 rows).
            if (this.DrawInlineIcon("Time")) ImGui.SameLine(0f, 5f);
            ImGui.Text(this.LF("lt.session_timer", "Session: {0}", FormatDuration(DateTime.UtcNow - this.sessionStartUtc)));
            ImGui.EndGroup();

            // Column 3 — completed-map table (newest first), filling the remaining width/height.
            ImGui.SameLine(0f, colGap);
            ImGui.BeginGroup();
            if (ImGui.BeginTable("compact_runs", 3,
                    ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY,
                    new System.Numerics.Vector2(0f, h - (24f * s))))
            {
                ImGui.TableSetupColumn(this.L("lt.col_map", "Map"));
                ImGui.TableSetupColumn(this.L("lt.col_time", "Time"), ImGuiTableColumnFlags.WidthFixed, 60f * s);
                ImGui.TableSetupColumn(this.L("lt.col_profit", "Profit"), ImGuiTableColumnFlags.WidthFixed, 90f * s);
                ImGui.TableHeadersRow();
                for (int i = this.completed.Count - 1; i >= 0; i--)
                {
                    var r = this.completed[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(FormatDuration(r.ActiveTime));
                    ImGui.TableNextColumn();
                    double ex = this.ValueOf(r.Gained, out _, out _);
                    ImGui.TextColored(ex >= 0 ? GreenCol : RedCol, this.DivineOnly
                        ? $"{ex / rate:+0.##;-0.##;0} div"
                        : $"{ex:+0.0;-0.0;0} ex");
                }

                ImGui.EndTable();
            }

            ImGui.EndGroup();

            ImGui.End();
        }

        // Draws a loaded icon (icons\<key>.png) inline at the current text-line height so it lines up
        // with adjacent text. Returns false (drawing nothing) if the icon isn't loaded, so callers can
        // skip the trailing spacing.
        private bool DrawInlineIcon(string key)
        {
            if (!this.iconHandles.TryGetValue(key, out var handle) || handle == IntPtr.Zero)
            {
                return false;
            }

            var s = ImGui.GetTextLineHeight();
            ImGui.Image(handle, new System.Numerics.Vector2(s, s));
            return true;
        }

        private static bool IsLargePanelOpen()
        {
            var ui = Core.States.InGameStateObject.GameUi;
            return ui.IsAnyLargePanelOpen || ui.Atlas.IsVisible || ui.WorldMapPanel.IsVisible;
        }

        private bool TryGetExperienceBarRect(out System.Numerics.Vector2 pos, out System.Numerics.Vector2 size)
            => Core.ItemData.TryGetExperienceBarRect(out pos, out size);

        private static readonly System.Numerics.Vector4 GreenCol = new(0.5f, 0.9f, 0.5f, 1f);
        private static readonly System.Numerics.Vector4 RedCol = new(0.9f, 0.5f, 0.5f, 1f);

        // ── Snapshot / delta ─────────────────────────────────────────────
        // Aggregated MainInventory1 contents: itemPath -> total count (stack-aware). False if unreadable.
        private bool TrySnapshotInventory(out Dictionary<string, long> snap, bool boundary = true)
        {
            snap = new Dictionary<string, long>(StringComparer.Ordinal);
            var backpack = boundary ? Core.ItemData.GetLiveBackpack() : Core.ItemData.Get(ItemSource.Backpack);
            if (backpack.Status != ItemReadStatus.Ready) return false;

            foreach (var slot in backpack.Slots)
            {
                var item = slot.Item;
                var key = BuildItemKey((int)(item.Rarity ?? GameHelper.RemoteEnums.Rarity.Normal),
                    item.Path, item.Rarity == GameHelper.RemoteEnums.Rarity.Unique ? ArtIdFromDdsPath(item.Icon) : string.Empty);
                snap.TryGetValue(key, out var previous);
                snap[key] = previous + item.Quantity;
            }

            return true;
        }

        // now - baseline, per item path; only non-zero deltas are kept.
        private static Dictionary<string, long> Diff(Dictionary<string, long> now, Dictionary<string, long> baseline)
        {
            var d = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var kv in now)
            {
                baseline.TryGetValue(kv.Key, out var b);
                long delta = kv.Value - b;
                if (delta != 0) d[kv.Key] = delta;
            }

            foreach (var kv in baseline)
            {
                if (!now.ContainsKey(kv.Key)) d[kv.Key] = -kv.Value;
            }

            return d;
        }

        private static void MergeInto(Dictionary<string, long> acc, Dictionary<string, long> delta)
        {
            foreach (var kv in delta)
            {
                acc.TryGetValue(kv.Key, out var c);
                long v = c + kv.Value;
                if (v == 0) acc.Remove(kv.Key);
                else acc[kv.Key] = v;
            }
        }

        private static string LastSegment(string path)
        {
            int i = path.LastIndexOf('/');
            return i >= 0 && i < path.Length - 1 ? path[(i + 1)..] : path;
        }

        // "Art/2DItems/.../PrecursorTabletDeliriumUnique1.dds" → "PrecursorTabletDeliriumUnique1" (the
        // language-independent art id poe.ninja keys by). Returns "" for an empty/odd path.
        private static string ArtIdFromDdsPath(string ddsPath)
        {
            if (string.IsNullOrEmpty(ddsPath)) return string.Empty;
            var seg = LastSegment(ddsPath);
            int dot = seg.LastIndexOf('.');
            return dot > 0 ? seg[..dot] : seg;
        }

        private static string FormatDuration(TimeSpan t)
        {
            if (t.TotalHours >= 1)
            {
                return $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}";
            }

            return $"{t.Minutes:D2}:{t.Seconds:D2}";
        }
    }
}
