using System;
using System.Collections.Generic;
using System.Globalization;
using GameHelper.Plugin;

namespace LootValue
{
    internal static class ItemModHelper
    {
        public static List<string> GetModLines(ItemSnapshot item)
        {
            var lines = new List<string>();
            AddModGroup(lines, item.ImplicitMods);
            AddModGroup(lines, item.ExplicitMods);
            AddModGroup(lines, item.EnchantMods);
            AddModGroup(lines, item.MagicMods);
            return lines;
        }

        private static void AddModGroup(List<string> lines, IReadOnlyList<ItemModifier> mods)
        {
            foreach (var mod in mods)
            {
                var formatted = FormatModLine(mod.Name, (mod.First, mod.Second));
                if (!string.IsNullOrWhiteSpace(formatted)) lines.Add(formatted);
            }
        }

        private static string FormatModLine(string template, (float value0, float value1) values)
        {
            if (string.IsNullOrWhiteSpace(template)) return string.Empty;

            var line = template;
            if (!float.IsNaN(values.value0))
            {
                line = line.Replace("{0}", FormatNumber(values.value0), StringComparison.Ordinal);
                if (!float.IsNaN(values.value1))
                    line = line.Replace("{1}", FormatNumber(values.value1), StringComparison.Ordinal);
            }

            return line.Trim();
        }

        private static string FormatNumber(float value)
        {
            if (Math.Abs(value - MathF.Round(value)) < 0.001f)
                return ((int)MathF.Round(value)).ToString(CultureInfo.InvariantCulture);
            return value.ToString("0.##", CultureInfo.InvariantCulture);
        }
    }
}
