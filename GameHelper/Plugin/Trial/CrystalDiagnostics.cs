#nullable disable
namespace GameHelper.Plugin.Trial
{
    using GameHelper;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.Utils;
    using ImGuiNET;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Numerics;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    public static class CrystalDiagnostics
    {
        public static void Dump(string filePath)
        {
            var inGame = Core.States.InGameStateObject;
            var area = inGame.CurrentAreaInstance;
            if (area == null)
                return;

            Vector2 pPos = default;
            if (area.Player != null && area.Player.TryGetComponent<Render>(out var pr))
                pPos = new Vector2(pr.GridPosition.X, pr.GridPosition.Y);

            int total = 0;
            var list = new List<Entity>();
            foreach (var kv in area.AwakeEntities)
            {
                total++;
                var e = kv.Value;
                if (e == null || string.IsNullOrEmpty(e.Path))
                    continue;
                if (e.Path.IndexOf("Hourglass", StringComparison.OrdinalIgnoreCase) < 0 &&
                    e.Path.IndexOf("Crystal", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                list.Add(e);
            }

            var addrToId = new Dictionary<long, uint>();
            foreach (var e in list)
            {
                long a = e.Address.ToInt64();
                if (a != 0)
                    addrToId[a] = e.Id;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"awake total={total}, hourglass/crystal matched={list.Count}");
            sb.AppendLine($"player grid=({pPos.X:F0},{pPos.Y:F0})");

            foreach (var e in list)
            {
                string grid = "(no-render)";
                float dist = -1f;
                if (e.TryGetComponent<Render>(out var r))
                {
                    var g = new Vector2(r.GridPosition.X, r.GridPosition.Y);
                    grid = $"({g.X:F0},{g.Y:F0})";
                    dist = Vector2.Distance(pPos, g);
                }

                bool targetable = e.TryGetComponent<Targetable>(out var t) && t.IsTargetable;
                string states = "(none)";
                IntPtr smAddr = IntPtr.Zero;
                if (e.TryGetComponent<StateMachine>(out var sm) && sm.States != null)
                {
                    smAddr = sm.Address;
                    var parts = new List<string>();
                    foreach (var s in sm.States)
                        parts.Add($"{s.Name}={s.Value}");
                    states = string.Join(", ", parts);
                }

                sb.AppendLine($"id={e.Id} addr=0x{e.Address.ToInt64():X} valid={e.IsValid} " +
                              $"state={e.EntityState} targetable={targetable} dist={dist:F0} grid={grid}");
                sb.AppendLine($"    SM=0x{smAddr.ToInt64():X} [{states}]");

                if (smAddr != IntPtr.Zero)
                {
                    var hits = new List<string>();
                    ScanForCrystalRefs(smAddr, 0x300, addrToId, e.Id, "SM", hits);

                    var first = Mem.Read<IntPtr>(smAddr + 0x20);
                    var last = Mem.Read<IntPtr>(smAddr + 0x28);
                    long lc = (first != IntPtr.Zero && last.ToInt64() > first.ToInt64())
                        ? (last.ToInt64() - first.ToInt64()) / 8 : 0;
                    sb.AppendLine($"    listeners={lc}");
                    for (long i = 0; i < lc && i < 32; i++)
                    {
                        var node = Mem.Read<IntPtr>(first + (int)(i * 8));
                        if (node == IntPtr.Zero)
                            continue;
                        ScanForCrystalRefs(node, 0x200, addrToId, e.Id, $"node[{i}]", hits);
                        var sub = Mem.Read<IntPtr>(node);
                        if (sub != IntPtr.Zero)
                            ScanForCrystalRefs(sub - 0x100, 0x200, addrToId, e.Id, $"*node[{i}]", hits);
                    }

                    sb.AppendLine(hits.Count > 0
                        ? $"    REFS-> {string.Join("; ", hits)}"
                        : "    REFS-> (none found in SM/listeners)");
                }
            }

            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(filePath, sb.ToString());
        }

        private static void ScanForCrystalRefs(
            IntPtr baseAddr, int len, Dictionary<long, uint> addrToId, uint selfId, string tag, List<string> hits)
        {
            if (baseAddr == IntPtr.Zero)
                return;
            var bytes = Mem.ReadBytes(baseAddr, len);
            for (int off = 0; off + 8 <= bytes.Length; off += 8)
            {
                long val = BitConverter.ToInt64(bytes, off);
                if (val == 0)
                    continue;
                if (addrToId.TryGetValue(val, out var id) && id != selfId)
                    hits.Add($"{tag}+0x{off:X}->id{id}");
            }
        }
    }
}
