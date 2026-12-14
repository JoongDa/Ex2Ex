namespace GameHelper.Plugin
{
    using System;
    using System.Collections.Generic;
    using System.Text.RegularExpressions;
    using GameHelper.RemoteObjects.UiElement;

    public sealed class HivebloodData
    {
        private const int MaxNodesPerScan = 6000;
        private const int MaxDepth = 22;
        private const int MaxLabelChildrenToMerge = 6;

        private static readonly Regex TreeTotalPattern = new(
            @"hiveblood\s*:\s*([0-9][0-9\s,.\u00A0\u202F\u2009]*)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex GainPattern = new(
            @"\+\s*([0-9][0-9\s,.\u00A0\u202F\u2009]*)\s*hiveblood",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex DigitsOnly = new(@"[^\d]", RegexOptions.Compiled);

        private readonly Queue<(IntPtr Addr, int Depth)> queue = new();
        private readonly HashSet<IntPtr> visited = new();
        private readonly List<string> textPartsScratch = new(MaxLabelChildrenToMerge + 1);
        internal HivebloodData() { }

        public bool TryScan(
            out long? treeTotal,
            List<long> gains)
        {
            using var sample = new DataPerformance.Sample(DataPerformance.Metric.Hiveblood);
            treeTotal = null;
            gains.Clear();
            var gameUiRoot = Core.States.InGameStateObject.GameUi.Address;
            if (gameUiRoot == IntPtr.Zero)
            {
                return false;
            }

            this.queue.Clear();
            this.visited.Clear();
            this.queue.Enqueue((gameUiRoot, 0));

            long bestTreeTotal = -1;
            var nodes = 0;
            while (this.queue.Count > 0 && nodes < MaxNodesPerScan)
            {
                var (addr, depth) = this.queue.Dequeue();
                if (addr == IntPtr.Zero || !this.visited.Add(addr))
                {
                    continue;
                }

                nodes++;
                if (!GameItemData.TryChildren(addr, out var children, out var visible)) continue;
                if (visible)
                {
                    foreach (var text in this.ReadCandidateTexts(addr, children))
                    {
                        if (text.Length < 8 ||
                            !text.Contains("hiveblood", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var treeMatch = TreeTotalPattern.Match(text);
                        if (treeMatch.Success && TryParseAmount(treeMatch.Groups[1].Value, out var total) && total > bestTreeTotal)
                        {
                            bestTreeTotal = total;
                        }

                        var gainMatch = GainPattern.Match(text);
                        if (gainMatch.Success && TryParseAmount(gainMatch.Groups[1].Value, out var gain) && gain > 0)
                        {
                            gains.Add(gain);
                        }
                    }
                }

                if (depth >= MaxDepth || children.Length > 500) continue;
                foreach (var child in children)
                {
                    if (child != IntPtr.Zero)
                    {
                        this.queue.Enqueue((child, depth + 1));
                    }
                }
            }

            if (bestTreeTotal >= 0)
            {
                treeTotal = bestTreeTotal;
            }

            return treeTotal != null || gains.Count > 0;
        }

        private IEnumerable<string> ReadCandidateTexts(IntPtr addr, IntPtr[] children)
        {
            this.textPartsScratch.Clear();
            var direct = UiElementBase.ReadLabelText(addr);
            if (!string.IsNullOrWhiteSpace(direct))
            {
                yield return direct;
                this.textPartsScratch.Add(direct);
            }

            var childCount = Math.Min(children.Length, MaxLabelChildrenToMerge);
            for (int i = 0; i < childCount; i++)
            {
                var child = children[i];
                if (child == IntPtr.Zero)
                {
                    continue;
                }

                var childText = UiElementBase.ReadLabelText(child);
                if (string.IsNullOrWhiteSpace(childText))
                {
                    continue;
                }

                yield return childText;
                this.textPartsScratch.Add(childText);
            }

            if (this.textPartsScratch.Count > 1)
            {
                yield return string.Concat(this.textPartsScratch);
            }
        }

        private static bool TryParseAmount(string raw, out long value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var digits = DigitsOnly.Replace(raw, string.Empty);
            return digits.Length > 0 && long.TryParse(digits, out value) && value >= 0;
        }
    }
}
