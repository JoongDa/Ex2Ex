namespace HighlightedItems
{
    using System;
    using System.Runtime.InteropServices;
    using GameHelper;

    public sealed partial class HighlightedItemsCore
    {
        private readonly HeldButtons buttons = new(Send);

        private static bool Send(bool ctrl, bool down)
        {
            var input = ctrl
                ? new Input { Type = 1, Key = 0xA2, KeyFlags = down ? 0u : 2u }
                : new Input { MouseFlags = down ? 2u : 4u };
            return SendInput(1, new[] { input }, Marshal.SizeOf<Input>()) == 1;
        }

        // The render loop can pause without calling OnDisable. Never leave a drag or Ctrl active.
        internal sealed class HeldButtons(Func<bool, bool, bool> send)
        {
            private readonly object gate = new();
            private System.Threading.Timer timeout;
            private bool ctrl, mouse;
            private long expires;

            internal bool Set(bool control, bool down)
            {
                lock (gate)
                {
                    if (!control && down && !ctrl) return false;
                    ref bool held = ref (control ? ref ctrl : ref mouse);
                    if (held == down) return true;
                    if (!send(control, down)) return false;
                    held = down;
                    Arm();
                    return true;
                }
            }

            internal bool Active()
            {
                lock (gate)
                {
                    if (ctrl) Arm();
                    return ctrl;
                }
            }

            private void Arm()
            {
                if (!ctrl && !mouse)
                {
                    timeout?.Dispose();
                    timeout = null;
                    return;
                }
                expires = Environment.TickCount64 + 500;
                timeout ??= new System.Threading.Timer(_ =>
                {
                    lock (gate)
                    {
                        if (Environment.TickCount64 >= expires) Release();
                    }
                });
                timeout.Change(500, System.Threading.Timeout.Infinite);
            }

            internal bool Release()
            {
                lock (gate)
                {
                    bool ok = Set(false, false) & Set(true, false);
                    if (!ok) Arm();
                    return ok;
                }
            }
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
