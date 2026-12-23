namespace HighlightedItems
{
    using System;
    using System.Runtime.InteropServices;
    using GameHelper;

    public sealed partial class HighlightedItemsCore
    {
        private static bool Click(out bool canRetry)
        {
            var inputs = new Input[]
            {
                new() { Type = 1, Key = 0x11 },
                new() { MouseFlags = 2 },
                new() { MouseFlags = 4 },
                new() { Type = 1, Key = 0x11, KeyFlags = 2 }
            };
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
            canRetry = sent == 0;
            if (sent != inputs.Length)
            {
                var release = inputs[(inputs.Length / 2)..];
                if (sent > 0) SendInput((uint)release.Length, release, Marshal.SizeOf<Input>());
                return false;
            }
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
