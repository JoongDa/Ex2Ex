// <copyright file="GameItemData.Ui.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Plugin
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Numerics;
    using System.Text.RegularExpressions;
    using GameHelper.RemoteObjects.UiElement;
    using GameOffsets.Objects.UiElement;

    public sealed record ExchangeRow(string Name, long Amount, Vector2 Position, Vector2 Size);

    public sealed partial class GameItemData
    {
        private IntPtr experienceBar;
        private IntPtr experienceRoot;

        public bool TryGetExperienceBarRect(out Vector2 position, out Vector2 size)
        {
            position = size = default;
            var root = Core.States.InGameStateObject.GameUi.Address;
            if (root == IntPtr.Zero) return false;
            if (root != experienceRoot || !Matches(experienceBar, 0x004426F3))
            {
                experienceRoot = root;
                experienceBar = FindExperienceBar(root);
            }
            return experienceBar != IntPtr.Zero &&
                PluginUiElementReflection.TryGetAbsoluteRect(experienceBar, out position, out size);
        }

        private static bool Matches(IntPtr address, uint expected)
        {
            const uint visible = 0x800;
            return address != IntPtr.Zero &&
                Core.Process.Handle.TryReadMemory<UiElementBaseOffset>(address, out var node) &&
                node.Self == address && (node.Flags & ~visible) == (expected & ~visible);
        }

        private static IntPtr FindExperienceBar(IntPtr root)
        {
            if (!TryChildren(root, out var parents, out _)) return IntPtr.Zero;
            foreach (var parent in parents)
            {
                if (!Matches(parent, 0x005026F1) || !VisibleChildren(parent, out var children)) continue;
                foreach (var child in children)
                {
                    if (Matches(child, 0x004426F3) &&
                        PluginUiElementReflection.TryGetAbsoluteRect(child, out _, out _)) return child;
                }
            }
            return IntPtr.Zero;
        }

        private static bool VisibleChildren(IntPtr node, out IntPtr[] children)
            => TryChildren(node, out children, out var visible) && visible;

        public IEnumerable<(IntPtr Label, string Text)> GroundLabelCandidates()
        {
            var ui = Core.States.InGameStateObject.GameUi;
            var queue = new Queue<IntPtr>();
            var visited = new HashSet<IntPtr>();
            queue.Enqueue(ui.Address);
            while (visited.Count < 20000 && queue.TryDequeue(out var node))
            {
                if (node == IntPtr.Zero || node == ui.LeftPanel.Address || node == ui.RightPanel.Address ||
                    !visited.Add(node) || !TryChildren(node, out var children, out var visible) ||
                    (node != ui.Address && !visible)) continue;
                foreach (var child in children) queue.Enqueue(child);
                var text = UiElementBase.ReadLabelText(node);
                if (text.Length >= 3) yield return (node, text);
            }
        }

        public IEnumerable<ExchangeRow> ExchangeRows()
        {
            var root = Follow(Core.States.InGameStateObject.GameUi.Address, 114, 20, 6);
            if (root == IntPtr.Zero || !VisibleChildren(root, out var rootChildren) || rootChildren.Length <= 1) yield break;

            // [114][20][6][1] is the complete item list. Its visibility is the reliable signal that
            // Currency Exchange is open; only categories enabled by the selected tab are visible below it.
            var listAddress = rootChildren[1];
            if (!VisibleChildren(listAddress, out var categoryAddresses)) yield break;
            if (!PluginUiElementReflection.TryGetAbsoluteRect(root, out var viewportPosition, out var viewportSize)) yield break;
            var viewportMax = viewportPosition + viewportSize;

            foreach (var categoryAddress in categoryAddresses)
            {
                if (!VisibleChildren(categoryAddress, out var groupAddresses)) continue;
                foreach (var groupAddress in groupAddresses)
                {
                    if (!VisibleChildren(groupAddress, out var rowAddresses)) continue;

                    // Child 0 is the group headline. Every following populated child is an item row:
                    // [0] name, [1] icon container, [1][0] owned amount.
                    for (var rowIndex = 1; rowIndex < rowAddresses.Length; rowIndex++)
                    {
                        var rowAddress = rowAddresses[rowIndex];
                        if (!VisibleChildren(rowAddress, out var rowChildren) || rowChildren.Length <= 1) continue;
                        var nameAddress = rowChildren[0];
                        var iconAddress = rowChildren[1];
                        if (!VisibleChildren(iconAddress, out var iconChildren) || iconChildren.Length == 0) continue;

                        var name = UiElementBase.ReadLabelText(nameAddress).Split('\n')[0].Trim();
                        var amountText = UiElementBase.ReadLabelText(iconChildren[0]);
                        if (name.Length < 2 || !TryParseOwnedAmount(amountText, out var amount) || amount <= 0) continue;
                        if (!PluginUiElementReflection.TryGetAbsoluteRect(iconAddress, out var iconPosition, out var iconSize)) continue;

                        var center = iconPosition + (iconSize * 0.5f);
                        if (center.X < viewportPosition.X || center.X > viewportMax.X ||
                            center.Y < viewportPosition.Y || center.Y > viewportMax.Y) continue;

                        yield return new ExchangeRow(name, amount, iconPosition, iconSize);
                    }
                }
            }
        }

        private static bool TryParseOwnedAmount(string text, out long amount)
        {
            amount = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var digits = Regex.Replace(text, @"[^0-9]", string.Empty);
            return digits.Length > 0 && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out amount);
        }
    }
}
