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
using Newtonsoft.Json.Linq;

public sealed partial class HighlightedItemsCore : PCore<HighlightedItemsSettings>
{
    private readonly Filter bag = new(), stash = new();
    private readonly Queue<ItemSlot> queue = new();
    private string Config => Path.Combine(DllDirectory, "config", "settings.json");
    private string T(string key) => PluginText.T(key, key);
    private string status = "idle";
    private int columns, rows;
    private bool takeHeld, putHeld, open, taking;
    private Point origin, target;
    private bool moved;
    private long deadline;
    private enum Phase { Idle, Wait, Aim, Hover, Confirm }
    private Phase phase;

    public override void OnEnable(bool isGameOpened)
    {
        var legacy = Path.Combine(DllDirectory, "..", "QuickStash", "config", "settings.json");
        if (File.Exists(Config))
            Settings = JsonConvert.DeserializeObject<HighlightedItemsSettings>(File.ReadAllText(Config)) ?? new();
        else if (File.Exists(legacy))
        {
            var json = JObject.Parse(File.ReadAllText(legacy));
            foreach (int cell in json["ReservedCells"]?.ToObject<int[]>() ?? Array.Empty<int>())
                if (cell is >= 0 and < 60) Settings.Reserved.Add(Cell(cell % 12, cell / 12));
            Settings.DepositKey = (ClickableTransparentOverlay.Win32.VK)(json.Value<int?>("Hotkey") ?? 0);
            Settings.Restore = json.Value<bool?>("RestoreCursor") ?? true;
            SaveSettings();
        }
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
        if (take) return stash.Valid && !stash.Empty && stash.Matches(slot.Item) != Settings.Invert;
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
        if (!Core.Process.Foreground || Core.GHSettings.EnableControllerMode ||
            Core.States.GameCurrentState != GameStateTypes.InGameState ||
            !Core.States.InGameStateObject.GameUi.LeftPanel.IsVisible ||
            !Core.States.InGameStateObject.GameUi.RightPanel.IsVisible)
        {
            if (phase != Phase.Idle) Stop("closed", true);
            ClosePanels();
            return;
        }
        if (!Core.ItemData.TryGetGridRect(ItemSource.Backpack, out var bp, out var bs) ||
            !Core.ItemData.TryGetGridRect(ItemSource.Stash, out var sp, out var ss))
        {
            Stop("panel", true);
            return;
        }
        open = true;
        long now = Environment.TickCount64;
        if (phase != Phase.Idle)
        {
            Advance(now, put || take);
            return;
        }
        if (ImGui.GetIO().WantTextInput || ImGui.IsAnyItemActive()) put = take = false;
        if (Settings.ReuseKey && take && stash.Empty) { take = false; put = true; }
        DrawControls(bp, bs, sp, ss, ref put, ref take);
        if ((!put && !take) || !GameFocused() || !GetCursorPos(out origin)) return;
        if (take && stash.Empty) { status = "needFilter"; return; }
        taking = take;
        phase = Phase.Wait;
        deadline = now + Settings.Idle;
    }

    private void Stop(string reason, bool restore)
    {
        if (restore && Settings.Restore && moved &&
            GameFocused() && GetCursorPos(out var p) && Near(p, target))
            SetCursorPos(origin.X, origin.Y);
        moved = false;
        phase = Phase.Idle;
        queue.Clear();
        status = reason;
    }

    private static bool Near(Point a, Point b) => Math.Abs(a.X - b.X) <= 3 && Math.Abs(a.Y - b.Y) <= 3;
    private ItemResult Source() => taking ? Core.ItemData.GetLiveStash() : Core.ItemData.GetLiveBackpack();

    private void Advance(long now, bool cancel)
    {
        if (cancel || !GameFocused() || KeyHeld(27) || (Settings.CancelRight && KeyHeld(2)) ||
            KeyHeld(16) || KeyHeld(17) || KeyHeld(18) || !GetCursorPos(out var cursor))
        { Stop("cancel", true); return; }
        if (phase == Phase.Wait)
        {
            if (KeyHeld(1) || KeyHeld(2) || cursor != origin)
            {
                origin = cursor;
                deadline = now + Settings.Idle;
                return;
            }
            if (now < deadline) return;
            if (!Core.ItemData.TryGetBagSize(out columns, out rows)) { Stop("bagMissing", false); return; }
            var source = Source();
            if (!source.IsVisible) { Stop("panel", false); return; }
            foreach (var slot in source.Slots.Where(x => Eligible(x, taking))
                .OrderBy(x => x.Position.Value.X).ThenBy(x => x.Position.Value.Y))
                queue.Enqueue(slot);
            if (queue.Count == 0) { Stop("empty", false); return; }
            phase = Phase.Aim;
        }
        if (KeyHeld(2)) return;
        if (KeyHeld(1) || phase != Phase.Aim && !Near(cursor, target))
        { Stop("cancel", false); return; }
        if (phase is Phase.Hover or Phase.Confirm && now < nextRead) return;
        var result = Source();
        if (!result.IsVisible) { Stop("panel", true); return; }
        var current = result.Slots.FirstOrDefault(queue.Peek().SameInventoryItem);
        if (phase == Phase.Confirm)
        {
            if (current != null || result.Status != ItemReadStatus.Ready)
            {
                if (now >= deadline) Stop("noChange", true);
                nextRead = now + 50;
                return;
            }
            queue.Dequeue();
            if (queue.Count == 0) { Stop("done", true); return; }
            current = result.Slots.FirstOrDefault(queue.Peek().SameInventoryItem);
            phase = Phase.Aim;
        }
        if (current == null || !Eligible(current, taking))
        { Stop("changed", true); return; }
        var window = Core.Process.WindowArea;
        var center = current.Position.Value + current.Size.Value / 2;
        if (!(center.X > 0 && center.Y > 0 && center.X < window.Width && center.Y < window.Height))
        { Stop("changed", true); return; }
        var point = new Point(window.Left + (int)center.X, window.Top + (int)center.Y);
        foreach (var item in queue) Frame(item, item == queue.Peek());
        if (phase == Phase.Aim)
        {
            if (taking)
            {
                var inventory = Core.ItemData.GetLiveBackpack();
                if (inventory.Status != ItemReadStatus.Ready || inventory.Slots.Sum(s =>
                    (s.GridEnd.Value.X - s.GridPosition.Value.X) * (s.GridEnd.Value.Y - s.GridPosition.Value.Y)) >= columns * rows)
                { Stop("full", true); return; }
            }
            if (!SetCursorPos(point.X, point.Y)) { Stop("failed", false); return; }
            target = point;
            moved = true;
            phase = Phase.Hover;
            deadline = now + 650;
            nextRead = now + Settings.Delay;
            return;
        }
        if (point != target || WindowFromPoint(cursor) != GetForegroundWindow() ||
            !Core.ItemData.IsInventorySlotHovered(current))
        {
            if (now >= deadline) Stop("hover", true);
            return;
        }
        if (!GameFocused() || !Click()) { Stop("failed", true); return; }
        phase = Phase.Confirm;
        nextRead = now + 45 + Settings.Delay;
        deadline = now + 1500;
    }

    private long nextRead;
}