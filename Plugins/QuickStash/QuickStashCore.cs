namespace QuickStash
{
    using GameHelper;
    using GameHelper.Plugin;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Numerics;
    using System.Runtime.InteropServices;

    using System.IO;
    using Newtonsoft.Json;
    using ClickableTransparentOverlay.Win32;
    using GameHelper.Utils;

    public sealed class QuickStashSettings : IPSettings
    {
        public HashSet<int> ReservedCells = new();
        public VK Hotkey;
        public int Delay = 80;
        public int Retries = 2;
        public bool RestoreCursor = true;
        public bool SecondProfile;
        public string Filter = "";
        public string AlternateFilter = "";
        public bool IgnoreAffinity;
    }

    public sealed class QuickStashCore : PCore<QuickStashSettings>
    {
        private string Config => Path.Combine(DllDirectory, "config", "settings.json");
        private readonly Queue<ItemSlot> pendingDeposits = new();
        private long nextDepositCheck;
        private long depositDeadline;
        private Point? aimedAt;
        private long hoverDeadline;
        private bool held;
        private int retries;
        private Point origin;
        private Point? lastTarget;

        public override void OnEnable(bool isGameOpened)
        {
            StopQuickStash();
            var legacy = Path.Combine(DllDirectory, "..", "StashUtility", "config", "settings.txt");
            if (File.Exists(Config))
                Settings = JsonConvert.DeserializeObject<QuickStashSettings>(File.ReadAllText(Config)) ?? new();
            else if (File.Exists(legacy))
                Settings.ReservedCells = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(legacy))["ReservedCells"]?.ToObject<HashSet<int>>() ?? new();
            Settings.ReservedCells ??= new();
            Settings.Delay = Math.Clamp(Settings.Delay, 30, 500);
            Settings.Retries = Math.Clamp(Settings.Retries, 0, 2);
            held = KeyHeld((int)Settings.Hotkey);
        }

        public override void OnDisable() => StopQuickStash();

        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Config));
            File.WriteAllText(Config, JsonConvert.SerializeObject(Settings, Formatting.Indented));
        }

        private string T(string key, string fallback) => PluginText.T(key, fallback);

        public override void DrawSettings()
        {
            bool changed = ImGuiHelper.NonContinuousEnumComboBox(T("key", "Start / stop"), ref Settings.Hotkey);
            changed |= ImGui.SliderInt(T("delay", "Click delay (ms)"), ref Settings.Delay, 30, 500);
            changed |= ImGui.SliderInt(T("retry", "Retries"), ref Settings.Retries, 0, 2);
            changed |= ImGui.Checkbox(T("restore", "Restore cursor on completion"), ref Settings.RestoreCursor);
            changed |= ImGui.Checkbox(T("affinity", "Ignore affinities (Ctrl + Shift)"), ref Settings.IgnoreAffinity);
            changed |= ImGui.Checkbox(T("second", "Use second filter"), ref Settings.SecondProfile);
            ref string filter = ref (Settings.SecondProfile ? ref Settings.AlternateFilter : ref Settings.Filter);
            filter ??= "";
            changed |= ImGui.InputText(T("filter", "Filter"), ref filter, 1024);
            ImGui.TextWrapped(T("hint", "Separate names, metadata paths or rarity with commas. Prefix exclusions with !. Empty matches all."));
            if (ImGui.Button(T("copy", "Reserve occupied cells")))
            {
                var bag = Core.ItemData.GetLiveBackpack();
                if (bag.PanelStatus == ItemReadStatus.Ready)
                {
                    var cells = new HashSet<int>();
                    var empty = new HashSet<int>();
                    foreach (var slot in bag.Slots)
                    {
                        if (!CanDeposit(slot, empty)) return;
                        var start = slot.GridPosition.Value;
                        var end = slot.GridEnd.Value;
                        for (int y = (int)start.Y; y < end.Y; y++)
                            for (int x = (int)start.X; x < end.X; x++) cells.Add(y * 12 + x);
                    }
                    Settings.ReservedCells = cells;
                    changed = true;
                }
            }
            ImGui.SameLine();
            if (ImGui.Button(T("clear", "Clear")))
            {
                Settings.ReservedCells.Clear();
                changed = true;
            }
            ImGui.TextUnformatted(T("keep", "Keep items touching selected backpack cells"));
            for (int cell = 0; cell < 60; cell++)
            {
                if (cell % 12 != 0) ImGui.SameLine();
                bool keep = Settings.ReservedCells.Contains(cell);
                if (!ImGui.Checkbox($"##reserved{cell}", ref keep)) continue;
                if (keep) Settings.ReservedCells.Add(cell);
                else Settings.ReservedCells.Remove(cell);
                changed = true;
            }
            if (changed)
            {
                StopQuickStash();
                SaveSettings();
            }
        }

        private static bool CanDeposit(ItemSlot slot, HashSet<int> reserved)
        {
            if (slot.GridPosition is not Vector2 start || slot.GridEnd is not Vector2 end ||
                start.X < 0 || start.Y < 0 || end.X > 12 || end.Y > 5 ||
                end.X <= start.X || end.Y <= start.Y || slot.Position == null || slot.Size == null)
                return false;
            for (int y = (int)start.Y; y < end.Y; y++)
                for (int x = (int)start.X; x < end.X; x++)
                    if (reserved.Contains(y * 12 + x)) return false;
            return true;
        }

        private void StopQuickStash()
        {
            pendingDeposits.Clear();
            retries = 0;
            lastTarget = null;
            aimedAt = null;
            depositDeadline = 0;
            nextDepositCheck = 0;
        }

        private static bool Matches(ItemSnapshot item, string[] rules)
        {
            bool include = false, required = false;
            foreach (var rule in rules)
            {
                bool exclude = rule.StartsWith('!');
                var term = exclude ? rule[1..].Trim() : rule;
                if (term.Length == 0) return false;
                bool match = item.Rarity?.ToString().Equals(term, StringComparison.OrdinalIgnoreCase) == true ||
                    item.Name?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                    item.BaseId?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                    item.Path?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
                if (exclude && match) return false;
                if (!exclude) { required = true; include |= match; }
            }
            return !required || include;
        }

        public override void DrawUI()
        {
            bool down = (int)Settings.Hotkey > 6 && KeyHeld((int)Settings.Hotkey);
            bool toggle = down && !held && !ImGui.GetIO().WantTextInput;
            held = down;
            if ((toggle && pendingDeposits.Count > 0) || Core.GHSettings.EnableControllerMode || !Core.Process.Foreground ||
                Core.States.GameCurrentState != GameHelper.RemoteEnums.GameStateTypes.InGameState ||
                !Core.States.InGameStateObject.GameUi.LeftPanel.IsVisible ||
                !Core.States.InGameStateObject.GameUi.RightPanel.IsVisible ||
                Core.ItemData.GetVisiblePanel(ItemSource.Stash).PanelStatus != ItemReadStatus.Ready)
            {
                if (pendingDeposits.Count > 0) StopQuickStash();
                return;
            }

            long now = Environment.TickCount64;
            if (pendingDeposits.Count == 0)
            {
                var screen = ImGui.GetIO().DisplaySize;
                ImGui.SetNextWindowPos(new Vector2(screen.X / 2, screen.Y * 0.12f), ImGuiCond.Always, new Vector2(0.5f, 0));
                bool visible = ImGui.Begin("##QuickStash", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground |
                    ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove);
                bool start = visible && ImGui.Button(PluginText.T("deposit", "Quick stash"));
                ImGui.End();
                if ((!start && !toggle) || !GameFocused() || !GetCursorPos(out origin)) return;
                var rules = ((Settings.SecondProfile ? Settings.AlternateFilter : Settings.Filter) ?? "")
                    .Split(new[] { ',', '，' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var bag = Core.ItemData.GetLiveBackpack();
                if (bag.PanelStatus != ItemReadStatus.Ready) return;
                foreach (var slot in bag.Slots)
                    if (CanDeposit(slot, Settings.ReservedCells) && Matches(slot.Item, rules)) pendingDeposits.Enqueue(slot);
                nextDepositCheck = now + 100;
                return;
            }

            if (lastTarget is Point last && (!GetCursorPos(out var cursor) || cursor != last))
            {
                StopQuickStash();
                return;
            }
            if (KeyHeld(0x1B) || KeyHeld(1) || KeyHeld(2))
            {
                StopQuickStash();
                return;
            }
            if (now < nextDepositCheck) return;
            nextDepositCheck = now + 16;
            if (!TryAdvanceDeposit(now)) StopQuickStash();
        }

        private bool TryAdvanceDeposit(long now)
        {
            if (!GameFocused() || KeyHeld(0x1B) || KeyHeld(1) || KeyHeld(2) ||
                KeyHeld(0x10) || KeyHeld(0x11) || KeyHeld(0x12)) return false;
            var bag = Core.ItemData.GetLiveBackpack();
            if (bag.PanelStatus != ItemReadStatus.Ready) return false;
            var expected = pendingDeposits.Peek();
            var current = bag.Slots.FirstOrDefault(s => s.GridPosition == expected.GridPosition);
            if (depositDeadline != 0)
            {
                if (current != null)
                {
                    if (!expected.SameInventoryItem(current)) return false;
                    if (now < depositDeadline) return true;
                    if (retries++ >= Settings.Retries) return false;
                }
                else
                {
                    pendingDeposits.Dequeue();
                    retries = 0;
                    if (pendingDeposits.Count == 0)
                    {
                        if (Settings.RestoreCursor && GameFocused() && GetCursorPos(out var pos) && pos == lastTarget)
                            SetCursorPos(origin.X, origin.Y);
                        return false;
                    }
                    expected = pendingDeposits.Peek();
                    current = bag.Slots.FirstOrDefault(s => s.GridPosition == expected.GridPosition);
                }
                depositDeadline = 0;
            }

            if (current == null || !expected.SameInventoryItem(current) ||
                !CanDeposit(current, Settings.ReservedCells)) return false;
            var window = Core.Process.WindowArea;
            var center = current.Position.Value + current.Size.Value / 2;
            if (!(center.X > 0 && center.Y > 0 && center.X < window.Width && center.Y < window.Height)) return false;
            var target = new Point(window.Left + (int)center.X, window.Top + (int)center.Y);
            if (aimedAt == null)
            {
                lastTarget = aimedAt = target;
                hoverDeadline = now + 450;
                return SetCursorPos(target.X, target.Y);
            }

            // Give the game a frame to update hover, then verify focus and position again.
            if (aimedAt != target || !GetCursorPos(out var actual) || actual != target ||
                WindowFromPoint(target) != GetForegroundWindow() || !GameFocused()) return false;
            if (!Core.ItemData.IsInventorySlotHovered(current)) return now < hoverDeadline;
            aimedAt = null;
            var inputs = new Input[]
            {
                new() { Type = 1, Key = 0x11 },
                new() { MouseFlags = 2 },
                new() { MouseFlags = 4 },
                new() { Type = 1, Key = 0x11, KeyFlags = 2 }
            };
            if (Settings.IgnoreAffinity)
                inputs = new Input[] { inputs[0], new() { Type = 1, Key = 0x10 }, inputs[1], inputs[2],
                    new() { Type = 1, Key = 0x10, KeyFlags = 2 }, inputs[3] };
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
            if (sent != inputs.Length)
            {
                var release = inputs[(inputs.Length / 2)..];
                if (sent > 0) SendInput((uint)release.Length, release, Marshal.SizeOf<Input>());
                return false;
            }
            depositDeadline = now + 1500;
            nextDepositCheck = now + Settings.Delay;
            return true;
        }

        private static bool GameFocused() =>
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid) != 0 && pid == Core.Process.Pid;
        private static bool KeyHeld(int key) => GetAsyncKeyState(key) < 0;

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Point(int X, int Y);

        // Win32 INPUT on the x64 overlay. Keyboard and mouse share the union at offset 8.
        [StructLayout(LayoutKind.Explicit, Size = 40)]
        private struct Input
        {
            [FieldOffset(0)] public uint Type;
            [FieldOffset(8)] public ushort Key;
            [FieldOffset(12)] public uint KeyFlags;
            [FieldOffset(20)] public uint MouseFlags;
        }

        [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    }
}
