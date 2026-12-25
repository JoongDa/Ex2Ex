namespace GameHelper.Plugin;

using System;
using System.Collections.Generic;
using ImGuiNET;

// Render-thread only. Keep core records, never references to reloadable plugins.
public static class StashHighlights
{
    private static readonly Dictionary<IntPtr, ItemSlot> Matches = new();
    private static int frame = -1;

    public static void Clear()
    {
        frame = -1;
        Matches.Clear();
    }

    public static void Publish(List<ItemSlot> slots)
    {
        Clear();
        foreach (var slot in slots)
            if (slot.ItemPointer != IntPtr.Zero) Matches[slot.ItemPointer] = slot;
        frame = ImGui.GetFrameCount();
    }

    // Either plugin may draw first. Live slot identity and bounds must still agree.
    public static bool Available => frame >= 0 && (uint)(ImGui.GetFrameCount() - frame) <= 1;
    public static bool Contains(ItemSlot slot) => Available &&
        Matches.TryGetValue(slot.ItemPointer, out var hit) && hit.SameInventoryItem(slot) &&
        hit.Position == slot.Position && hit.Size == slot.Size;
}
