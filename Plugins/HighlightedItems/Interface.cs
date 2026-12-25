namespace HighlightedItems;

using System;
using System.IO;
using System.Linq;
using System.Numerics;
using GameHelper;
using GameHelper.Plugin;
using GameHelper.Utils;
using ImGuiNET;

public sealed partial class HighlightedItemsCore
{
    private readonly IntPtr[] icons = new IntPtr[2];
    private string ImagePath(int index) => Path.Combine(DllDirectory, "images", index == 0 ? "pickL.png" : "pick.png");
    private void ReleaseIcons()
    {
        for (int i = 0; i < icons.Length; i++)
            if (icons[i] != IntPtr.Zero)
            {
                Core.Overlay?.RemoveImage(ImagePath(i));
                icons[i] = IntPtr.Zero;
            }
    }

    private bool Button(int i, Vector2 pos)
    {
        pos = Vector2.Clamp(pos, Vector2.Zero, Vector2.Max(Vector2.Zero, ImGui.GetIO().DisplaySize - new Vector2(37)));
        if (icons[i] == IntPtr.Zero && File.Exists(ImagePath(i)))
            Core.Overlay.AddOrGetImagePointer(ImagePath(i), false, out icons[i], out _, out _);
        // Draw only. An interactive overlay window can take focus before GameFocused().
        var draw = ImGui.GetBackgroundDrawList();
        if (icons[i] != IntPtr.Zero)
            draw.AddImage(icons[i], pos, pos + new Vector2(37), Vector2.Zero, Vector2.One, 0xDEFFFFFFu);
        else draw.AddText(pos, 0xFFFFFFFF, i == 0 ? "<<" : ">>");

        bool? previous = buttonState[i];
        buttonState[i] = null;
        if (!GameFocused() || !GetCursorPos(out var cursor)) return false;
        var window = Core.Process.WindowArea;
        var offset = new Vector2(cursor.X - window.Left, cursor.Y - window.Top) - pos;
        if (offset.X < 0 || offset.Y < 0 || offset.X >= 37 || offset.Y >= 37) return false;
        bool pressed = KeyHeld(1) && !KeyHeld(2) &&
            (!Settings.VerifyButton || !ImGui.GetIO().WantCaptureMouse);
        buttonState[i] = pressed;
        return pressed && previous == false;
    }

    private void Frame(ItemSlot slot, bool first)
    {
        var size = slot.Size.Value;
        var inset = size * (Settings.Inset / 200);
        var p = slot.Position.Value;
        ImGui.GetBackgroundDrawList().AddRect(p + inset, p + size - inset,
            first ? 0xff00ff00u : ImGui.ColorConvertFloat4ToU32(Settings.Color),
            Settings.Radius, ImDrawFlags.None, Settings.Thickness);
    }

    private void DrawControls(Vector2 bp, Vector2 bs, Vector2 sp, Vector2 ss, ref bool put, ref bool take)
    {
        var putAt = Settings.CustomBag ? Settings.BagPos : bp + new Vector2(18, -37);
        var takeAt = Settings.CustomStash ? Settings.StashPos : sp + ss + new Vector2(-43, 10);
        if (Settings.DepositButton) put |= Button(0, putAt);
        take |= Button(1, takeAt);
        if (Settings.ShowStash) Editor(stash, "stashFilter", sp + new Vector2(0, ss.Y + 8));
        else stash.Query = "";
        if (Settings.ShowBag) Editor(bag, "bagFilter", bp + new Vector2(62, -142));
        else bag.Query = "";
        stash.Compile();
        bag.Compile();
        if (Settings.UseCustomFilter && !stash.Empty && stash.Valid)
        {
            int count = 0, total = 0;
            foreach (var slot in Core.ItemData.GetVisiblePanel(ItemSource.Stash).Slots)
            {
                if (!Eligible(slot, true)) continue;
                Frame(slot, false);
                count++;
                total += Math.Max(1, slot.Item.Quantity);
            }
            if (Settings.Counts) ImGui.GetForegroundDrawList().AddText(takeAt - new Vector2(80, -8),
                0xffffffff, Settings.StackSizes ? $"{total} / {count}" : count.ToString());
        }
        if (!bag.Empty && bag.Valid && Core.ItemData.TryGetBagSize(out columns, out rows))
            foreach (var slot in Core.ItemData.Get(ItemSource.Backpack).Slots)
                if (Eligible(slot, false)) Frame(slot, false);
    }

    private string name = "", folder = "", query = "";
    private SavedFilter editing;
    private bool ChooseSource()
    {
        if (!ImGui.Checkbox(T("customHits"), ref Settings.UseCustomFilter)) return false;
        status = "idle";
        return true;
    }

    private void Editor(Filter filter, string title, Vector2 at)
    {
        var limit = Vector2.Max(Vector2.Zero, ImGui.GetIO().DisplaySize - new Vector2(355, 135));
        ImGui.SetNextWindowPos(Vector2.Clamp(at, Vector2.Zero, limit), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(350, 0), ImGuiCond.Always);
        if (ImGui.Begin(T(title) + "###hi" + title, ImGuiWindowFlags.NoFocusOnAppearing))
        {
            if (filter == stash)
            {
                if (ChooseSource()) SaveSettings();
                if (!Settings.UseCustomFilter)
                {
                    ImGui.TextWrapped(T(status == "noOutline" ? "noOutline" : "needFilter"));
                    if (StashHighlights.Available)
                        ImGui.TextWrapped(string.Format(T("hitCount"),
                            Core.ItemData.GetVisiblePanel(ItemSource.Stash).Slots.Count(x => Eligible(x, true))));
                    ImGui.End();
                    return;
                }
            }
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##query", T("hint"), ref filter.Query, 1024);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("syntax"));
            filter.Compile();
            if (!filter.Valid) ImGui.TextWrapped(T("invalid"));
            if (filter == stash && filter.Empty) ImGui.TextWrapped(T("customHint"));
            if (ImGui.Button(T("clear"))) filter.Query = "";
            ImGui.SameLine();
            if (ImGui.Button(T("save")))
            {
                editing = null;
                name = folder = "";
                query = filter.Query;
                ImGui.OpenPopup("edit");
            }
            ImGui.SameLine();
            if (Settings.Popup)
            {
                if (ImGui.Button(T("saved"))) ImGui.OpenPopup("list");
                if (ImGui.BeginPopup("list")) { ListFilters(filter); ImGui.EndPopup(); }
            }
            else if (ImGui.TreeNode(T("saved"))) { ListFilters(filter); ImGui.TreePop(); }
            if (editingRequested)
            {
                editingRequested = false;
                ImGui.OpenPopup("edit");
            }
            if (ImGui.BeginPopup("edit"))
            {
                ImGui.InputText(T("name"), ref name, 100);
                ImGui.InputText(T("folder"), ref folder, 100);
                ImGui.InputText(T("query"), ref query, 1024);
                var test = new Filter { Query = query };
                test.Compile();
                if (!test.Valid || test.Empty) ImGui.TextWrapped(T("invalid"));
                else if (!string.IsNullOrWhiteSpace(name) && ImGui.Button(T("save")))
                {
                    if (editing == null) Settings.Saved.Add(editing = new SavedFilter());
                    editing.Name = name.Trim();
                    editing.Folder = folder.Trim();
                    editing.Query = filter.Query = query.Trim();
                    SaveSettings();
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndPopup();
            }
        }
        ImGui.End();
    }

    private bool editingRequested;
    private void ListFilters(Filter filter)
    {
        foreach (var group in Settings.Saved.GroupBy(x => x.Folder))
        {
            if (!ImGui.TreeNode(group.Key.Length == 0 ? T("default") : group.Key)) continue;
            if (ImGui.SmallButton(T("removeGroup"))) ImGui.OpenPopup("removeGroup");
            if (ImGui.BeginPopup("removeGroup"))
            {
                if (ImGui.Button(T("confirm")))
                {
                    Settings.Saved.RemoveAll(x => x.Folder == group.Key);
                    SaveSettings();
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndPopup();
            }
            foreach (var entry in group)
            {
                if (!Settings.Saved.Contains(entry)) continue;
                ImGui.PushID(Settings.Saved.IndexOf(entry));
                if (ImGui.SmallButton(T("load"))) filter.Query = entry.Query;
                ImGui.SameLine();
                if (ImGui.SmallButton(T("edit")))
                {
                    editing = entry;
                    name = entry.Name;
                    folder = entry.Folder;
                    query = entry.Query;
                    editingRequested = true;
                    if (Settings.Popup) ImGui.CloseCurrentPopup();
                }
                ImGui.SameLine();
                if (ImGui.SmallButton(T("delete"))) { Settings.Saved.Remove(entry); SaveSettings(); }
                ImGui.SameLine();
                ImGui.TextUnformatted(entry.Name);
                ImGui.PopID();
            }
            ImGui.TreePop();
        }
        if (Settings.Saved.Count > 0 && ImGui.Button(T("removeAll"))) ImGui.OpenPopup("confirm");
        if (ImGui.BeginPopup("confirm"))
        {
            if (ImGui.Button(T("confirm"))) { Settings.Saved.Clear(); SaveSettings(); ImGui.CloseCurrentPopup(); }
            ImGui.EndPopup();
        }
    }

    public override void DrawSettings()
    {
        bool dirty = false;
        void Check(string key, ref bool field) => dirty |= ImGui.Checkbox(T(key), ref field);
        Check("depositButton", ref Settings.DepositButton);
        dirty |= ImGuiHelper.NonContinuousEnumComboBox(T("take"), ref Settings.TakeKey);
        dirty |= ImGuiHelper.NonContinuousEnumComboBox(T("put"), ref Settings.DepositKey);
        dirty |= ChooseSource();
        if (Settings.UseCustomFilter)
        {
            Check("reuse", ref Settings.ReuseKey);
            Check("invert", ref Settings.Invert);
        }
        Check("right", ref Settings.CancelRight);
        Check("restore", ref Settings.Restore);
        Check("showBag", ref Settings.ShowBag);
        Check("showStash", ref Settings.ShowStash);
        Check("reset", ref Settings.Reset);
        Check("popup", ref Settings.Popup);
        ImGui.TextWrapped(T("syntax"));
        if (ImGui.TreeNode(T("keep")))
        {
            if (Core.ItemData.TryGetBagSize(out int width, out int height))
            {
                ImGui.TextUnformatted($"{width} × {height}");
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        if (x != 0) ImGui.SameLine();
                        int id = Cell(x, y);
                        bool keep = Settings.Reserved.Contains(id);
                        if (!ImGui.Checkbox($"##cell{id}", ref keep)) continue;
                        if (keep) Settings.Reserved.Add(id);
                        else Settings.Reserved.Remove(id);
                        dirty = true;
                    }
            }
            else ImGui.TextUnformatted(T("bagMissing"));
            ImGui.TreePop();
        }
        if (ImGui.TreeNode(T("appearance")))
        {
            Check("counts", ref Settings.Counts);
            Check("stack", ref Settings.StackSizes);
            dirty |= ImGui.ColorEdit4(T("color"), ref Settings.Color);
            dirty |= ImGui.SliderFloat(T("width"), ref Settings.Thickness, 1, 20);
            dirty |= ImGui.SliderFloat(T("radius"), ref Settings.Radius, 0, 25);
            dirty |= ImGui.SliderFloat(T("inset"), ref Settings.Inset, 0, 100);
            Check("customBag", ref Settings.CustomBag);
            if (Settings.CustomBag) dirty |= ImGui.DragFloat2(T("put"), ref Settings.BagPos);
            Check("customStash", ref Settings.CustomStash);
            if (Settings.CustomStash) dirty |= ImGui.DragFloat2(T("take"), ref Settings.StashPos);
            ImGui.TreePop();
        }
        Check("verifyButton", ref Settings.VerifyButton);
        Check("sleep", ref Settings.UseThreadSleep);
        dirty |= ImGui.SliderInt(T("delay"), ref Settings.Delay, 0, 100);
        dirty |= ImGui.SliderInt(T("wait"), ref Settings.Idle, 0, 1000);
        ImGui.TextWrapped(T(status));
        if (sentCount + failedCount + skippedCount > 0)
            ImGui.TextWrapped(string.Format(T("summary"), sentCount, failedCount, skippedCount));
        if (dirty) { Stop("idle", false); SaveSettings(); }
    }
}