namespace HighlightedItems;

using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using GameHelper;
using GameHelper.Plugin;
using GameHelper.RemoteEnums;
using ImGuiNET;
using Newtonsoft.Json;

public sealed partial class HighlightedItemsCore : PCore<HighlightedItemsSettings>
{
    private readonly Filter bag = new(), stash = new();
    private readonly Queue<ItemSlot> queue = new();
    private string Config => Path.Combine(DllDirectory, "config", "settings.json");
    private string T(string key) => PluginText.T(key, key);
    private string status = "idle";
    private int columns, rows;
    private bool takeHeld, putHeld, open, taking;
    private Point origin;
    private bool moved;
    private long deadline;
    private enum Phase { Idle, ReleaseLeft, Wait, Aim, Down, Up, Next, Restore }
    private Phase phase;
    private int sentCount, failedCount, skippedCount;
    private readonly bool?[] buttonState = new bool?[2];
    private static long Now => Environment.TickCount64;

    public override void OnEnable(bool isGameOpened)
    {
        if (File.Exists(Config))
            Settings = JsonConvert.DeserializeObject<HighlightedItemsSettings>(File.ReadAllText(Config)) ?? new();
        Settings.Reserved ??= new();
        Settings.Saved ??= new();
        Settings.Idle = Math.Clamp(Settings.Idle, 0, 1000);
        Settings.Delay = Math.Clamp(Settings.Delay, 0, 100);
    }

    public override void SaveSettings()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Config));
        File.WriteAllText(Config, JsonConvert.SerializeObject(Settings, Formatting.Indented));
    }

    public override void OnDisable()
    {
        Stop("idle", false);
        ClosePanels();
        ReleaseIcons();
    }

    private void ClosePanels()
    {
        if (open && Settings.Reset) bag.Query = stash.Query = "";
        open = false;
    }

    internal static int Cell(int x, int y) => (y << 16) | x;
    private bool Eligible(ItemSlot slot, bool take)
    {
        if (slot.Position == null || slot.Size is not Vector2 size || size.X <= 0 || size.Y <= 0) return false;
        if (take) return Settings.UseCustomFilter
            ? stash.Valid && !stash.Empty && stash.Matches(slot.Item) != Settings.Invert
            : StashHighlights.Contains(slot);
        if (slot.GridPosition is not Vector2 p || p.X < 0 || p.Y < 0 || p.X >= columns || p.Y >= rows ||
            Settings.Reserved.Contains(Cell((int)p.X, (int)p.Y))) return false;
        return bag.Valid && (bag.Empty || bag.Matches(slot.Item));
    }

    private static bool Press(int key, ref bool held)
    {
        bool down = key > 6 && KeyHeld(key);
        bool pressed = !held && down;
        held = down;
        return pressed;
    }

    public override void DrawUI()
    {
        try { Update(); }
        catch { Stop("failed", true); throw; }
    }

    private void Update()
    {
        bool put = Press((int)Settings.DepositKey, ref putHeld);
        bool take = Press((int)Settings.TakeKey, ref takeHeld);
        // Clicking an ImGui text field activates the overlay. Keep both editors alive
        // while it owns focus, but never start a transfer from the overlay.
        if (!Core.Process.Foreground && !GameFocused())
        {
            put = take = false;
            if (GetWindowThreadProcessId(GetForegroundWindow(), out uint owner) == 0 ||
                owner != Environment.ProcessId)
            {
                if (phase != Phase.Idle) Stop("closed", true);
                Array.Clear(buttonState);
                ClosePanels();
                return;
            }
        }
        if (Core.GHSettings.EnableControllerMode ||
            Core.States.GameCurrentState != GameStateTypes.InGameState ||
            !Core.States.InGameStateObject.GameUi.LeftPanel.IsVisible ||
            !Core.States.InGameStateObject.GameUi.RightPanel.IsVisible)
        {
            if (phase != Phase.Idle) Stop("closed", true);
            Array.Clear(buttonState);
            ClosePanels();
            return;
        }
        if (phase != Phase.Idle)
        {
            Advance();
            return;
        }
        if (!Core.ItemData.TryGetGridRect(ItemSource.Backpack, out var bp, out var bs) ||
            !Core.ItemData.TryGetGridRect(ItemSource.Stash, out var sp, out var ss))
        {
            Array.Clear(buttonState);
            status = "panel";
            return;
        }
        open = true;
        if (ImGui.GetIO().WantTextInput || ImGui.IsAnyItemActive()) put = take = false;
        if (Settings.UseCustomFilter && Settings.ReuseKey && take && stash.Empty) { take = false; put = true; }
        DrawControls(bp, bs, sp, ss, ref put, ref take);
        if ((!put && !take) || !GameFocused() || KeyHeld(17)) return;
        bool highlights = take && !Settings.UseCustomFilter;
        if (!Core.ItemData.TryGetBagSize(out columns, out rows)) { status = "bagMissing"; return; }
        var source = take ? Core.ItemData.GetLiveStash() : Core.ItemData.GetLiveBackpack();
        if (!source.IsVisible) { status = "panel"; return; }
        sentCount = failedCount = skippedCount = 0;
        IEnumerable<ItemSlot> candidates;
        if (highlights)
        {
            var window = Core.Process.WindowArea;
            int left = Math.Max(0, (int)sp.X - 4), top = Math.Max(0, (int)sp.Y - 4);
            int width = Math.Min((int)window.Width, (int)Math.Ceiling(sp.X + ss.X) + 4) - left;
            int height = Math.Min((int)window.Height, (int)Math.Ceiling(sp.Y + ss.Y) + 4) - top;
            var pixels = SearchOutline.Capture(window.Left + left, window.Top + top, width, height);
            if (!GameFocused()) { status = "closed"; return; }
            int Pixel(int x, int y) => (uint)x < width && (uint)y < height ? pixels[y * width + x] : 0;
            candidates = source.Slots.Where(slot => slot.Position is Vector2 pos && slot.Size is Vector2 size &&
                (StashHighlights.Contains(slot) || (pixels != null &&
                    SearchOutline.Matches(Pixel, pos.X - left, pos.Y - top, size.X, size.Y))));
        }
        else candidates = source.Slots.Where(x => Eligible(x, take));
        foreach (var slot in candidates
            .OrderBy(x => take ? x.Position.Value.X : x.GridPosition.Value.X)
            .ThenBy(x => take ? x.Position.Value.Y : x.GridPosition.Value.Y))
            queue.Enqueue(slot);
        if (queue.Count == 0) { status = highlights ? "noOutline" : "empty"; return; }
        taking = take;
        status = "running";
        phase = Phase.ReleaseLeft;
        Array.Clear(buttonState);
        Advance();
    }

    private void Stop(string reason, bool restore)
    {
        bool released = buttons.Release();
        if (restore && Settings.Restore && moved && GameFocused())
            SetCursorPos(origin.X, origin.Y);
        moved = false;
        phase = Phase.Idle;
        queue.Clear();
        status = released ? reason : "failed";
    }

    private void Finish(string reason)
    {
        if (!buttons.Release()) { Stop("failed", false); return; }
        status = reason;
        phase = Phase.Restore;
        deadline = Now + 10;
    }

    private bool Wait(Phase next, int milliseconds)
    {
        phase = next;
        if (Settings.UseThreadSleep)
        {
            System.Threading.Thread.Sleep(milliseconds);
            return false;
        }
        deadline = Now + milliseconds;
        return true;
    }

    private void Advance()
    {
        if (!GameFocused()) { Stop("closed", false); return; }
        if (phase == Phase.Restore)
        {
            if (Now >= deadline) Stop(status, true);
            return;
        }
        if (KeyHeld(27) || Settings.CancelRight && KeyHeld(2))
        { Finish("cancel"); return; }
        if (phase is Phase.ReleaseLeft or Phase.Wait)
        {
            if (KeyHeld(1)) { phase = Phase.ReleaseLeft; return; }
            if (!GetCursorPos(out var cursor)) { Stop("failed", false); return; }
            if (phase == Phase.ReleaseLeft || cursor != origin)
            {
                origin = cursor;
                phase = Phase.Wait;
                deadline = Now + Settings.Idle;
            }
            if (Now < deadline) return;
            if (KeyHeld(17) || !buttons.Set(true, true)) { Stop("failed", false); return; }
            if (Wait(Phase.Aim, 10)) return;
        }
        if (moved)
            foreach (var slot in queue) Frame(slot, ReferenceEquals(slot, queue.Peek()));
        if (!Settings.UseThreadSleep && Now < deadline) return;

        // One generation-one transfer per iteration. Always yield between items in sleep mode.
        while (true)
        {
            if (!GameFocused() || !buttons.Active()) { Stop("cancel", false); return; }
            if (KeyHeld(27) || Settings.CancelRight && KeyHeld(2)) { Finish("cancel"); return; }
            switch (phase)
            {
                case Phase.Aim:
                    if (!Core.ItemData.TryGetGridRect(ItemSource.Stash, out _, out _))
                    { Finish("closed"); return; }
                    if (taking && Core.ItemData.TryGetBackpackFull(out bool full) && full) { Finish("full"); return; }
                    var item = queue.Peek();
                    // Both sources share one snapshot. A game-only hit need not have a plugin border.
                    if (taking && !Settings.UseCustomFilter &&
                        !Core.ItemData.GetVisiblePanel(ItemSource.Stash).Slots.Any(
                            live => live.Position == item.Position && live.Size == item.Size && live.SameInventoryItem(item)))
                    { Finish("changed"); return; }
                    var window = Core.Process.WindowArea;
                    var center = item.Position.Value + item.Size.Value / 2;
                    if (!(center.X > 0 && center.Y > 0 && center.X < window.Width && center.Y < window.Height))
                    { skippedCount++; Finish("changed"); return; }
                    if (!SetCursorPos(window.Left + (int)center.X, window.Top + (int)center.Y))
                    { failedCount++; Finish("failed"); return; }
                    moved = true;
                    if (Wait(Phase.Down, 20)) return;
                    break;
                case Phase.Down:
                    if (!GetCursorPos(out var pos) || WindowFromPoint(pos) != GetForegroundWindow() ||
                        !buttons.Set(false, true))
                    { failedCount++; Finish("failed"); return; }
                    if (Wait(Phase.Up, 25 + Settings.Delay)) return;
                    break;
                case Phase.Up:
                    if (!buttons.Set(false, false)) { failedCount++; Finish("failed"); return; }
                    sentCount++;
                    if (Wait(Phase.Next, 5)) return;
                    break;
                case Phase.Next:
                    queue.Dequeue();
                    if (queue.Count == 0) { Finish("done"); return; }
                    phase = Phase.Aim;
                    if (Settings.UseThreadSleep) return;
                    break;
                default:
                    Stop("failed", true);
                    return;
            }
        }
    }
}
