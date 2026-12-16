using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Coroutine;
using GameHelper.CoroutineEvents;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace GameHelper.GameData;

public sealed record ModStat(string Id, int Min, int Max, string Description);
public sealed record ModInfo(int Domain, string Type, string Name, ModStat[] Stats);

/// <summary>Shared, read-only game data. A failed generation never replaces a published snapshot.</summary>
public static class ModDatabase
{
    private static readonly string Seed = Path.Combine(AppContext.BaseDirectory, "GameData", "Seed");
    private static readonly string Tools = Path.Combine(AppContext.BaseDirectory, "GameData", "Tools");
    private static readonly string Cache = Path.Combine(AppContext.BaseDirectory, "configs", "GameData");
    private static readonly string[] Files = ["Waystone.json", "Tablet.json", "jewel_mod_ranges.json", "equipment_affix_tiers.json", "Mods.json"];
    private sealed record Snapshot(WaystoneMod[] Maps, TabletMod[] Tablets, JewelMod[] Jewels,
        EquipmentAffixTiers Tiers, Dictionary<string, ModInfo> Mods, string Version)
    {
        public readonly Dictionary<string, WaystoneMod> MapKeys = Index(Maps, m => m.GameIds);
        public readonly Dictionary<string, TabletMod> TabletKeys = Index(Tablets, m => m.GameIds);
        public readonly Dictionary<string, JewelMod> JewelKeys = Jewels.ToDictionary(x => x.Id);
    }

    private static Dictionary<string, T> Index<T>(T[] rows, Func<T,string[]> keys)
    {
        var result = new Dictionary<string,T>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
            foreach (var key in keys(row)) result.Add(key, row);
        return result;
    }

    private static volatile Snapshot current = Restore();
    private static readonly object UpdateLock = new();
    private static Task pending = Task.CompletedTask;
    public static string Status { get; private set; } = "Local";
    public static string Version => current.Version;
    public static EquipmentAffixTiers Equipment => current.Tiers;
    public static IReadOnlyList<WaystoneMod> AllWaystoneMods => current.Maps;
    public static IReadOnlyList<TabletMod> AllTabletMods => current.Tablets;
    public static IReadOnlyList<JewelMod> AllJewelMods => current.Jewels;
    public static ModInfo? Find(string id) => current.Mods.GetValueOrDefault(id);
    public static IEnumerable<string> Unresolved(IEnumerable<string> filters, int domain)
    {
        var db = current;
        if (db.Mods.Count == 0) return Array.Empty<string>();
        var resolved = domain switch
        {
            6 => db.Maps.Where(x => x.GameIds.Length != 0).Select(x => x.Id),
            34 => db.Tablets.Where(x => x.GameIds.Length != 0).Select(x => x.Id),
            11 => db.Jewels.Where(x => x.GameIds.Length != 0).Select(x => x.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(domain)),
        };
        return filters.Except(resolved, StringComparer.OrdinalIgnoreCase);
    }
    public static JewelMod? Jewel(string id) => current.JewelKeys.GetValueOrDefault(id);

    public static WaystoneMod? Waystone(string id)
    {
        var db = current;
        return db.MapKeys.GetValueOrDefault(id) ?? db.Maps.FirstOrDefault(m =>
            m.GameIds.Length == 0 && id.Contains(m.Id, StringComparison.OrdinalIgnoreCase));
    }

    public static TabletMod? Tablet(string id)
    {
        var db = current;
        return db.TabletKeys.GetValueOrDefault(id) ?? db.Tablets.FirstOrDefault(m =>
            m.GameIds.Length == 0 && (id.Contains(m.Id, StringComparison.OrdinalIgnoreCase) ||
            (m.Id.StartsWith("Tower", StringComparison.OrdinalIgnoreCase) && id.Contains(m.Id[5..], StringComparison.OrdinalIgnoreCase))));
    }

    private static T Read<T>(string path) where T : class =>
        JsonConvert.DeserializeObject<T>(File.ReadAllText(path)) ?? throw new InvalidDataException(path);
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static Snapshot Load(string dir, string version, bool seed = false)
    {
        var maps = Read<WaystoneMod[]>(Path.Combine(dir, Files[0]));
        var tablets = Read<TabletMod[]>(Path.Combine(dir, Files[1]));
        var jewels = Read<JewelMod[]>(Path.Combine(dir, Files[2]));
        var tiers = new EquipmentAffixTiers();
        tiers.Load(Path.Combine(dir, Files[3]));
        var mods = seed ? new Dictionary<string, ModInfo>() : Read<Dictionary<string, ModInfo>>(Path.Combine(dir, Files[4]));
        if (!tiers.Ready || !tiers.TypesReady || tiers.BaseCount < 100 ||
            !seed && (tiers.SourceVersion != version || mods.Count < 500 ||
                maps.Sum(x => x.GameIds.Length) < 20 || tablets.Sum(x => x.GameIds.Length) < 15 ||
                jewels.Sum(x => x.GameIds.Length) < 50) ||
            maps.Length < 20 || tablets.Length < 15 || jewels.Length < 50 ||
            maps.Any(x => string.IsNullOrWhiteSpace(x.Id)) || tablets.Any(x => string.IsNullOrWhiteSpace(x.Id)) ||
            maps.Select(x => x.Id).Distinct().Count() != maps.Length ||
            tablets.Select(x => x.Id).Distinct().Count() != tablets.Length)
            throw new InvalidDataException("Incomplete game data " + tiers.Error);
        return new(maps.OrderByDescending(m => m.Id.Length).ToArray(),
            tablets.OrderByDescending(m => m.Id.Length).ToArray(), jewels, tiers, mods, version);
    }

    private static Snapshot Restore()
    {
        foreach (var filename in new[] { "current", "previous" })
        {
            try
            {
                var pointer = Path.Combine(Cache, filename);
                if (!File.Exists(pointer)) continue;
                var dir = Path.Combine(Cache, Guid.ParseExact(File.ReadAllText(pointer), "N").ToString("N"));
                var hashes = Read<Dictionary<string,string>>(Path.Combine(dir, "manifest.json"));
                if (Files.All(f => Hash(Path.Combine(dir,f)) == hashes[f]))
                    return Load(dir, hashes["version"]);
            }
            catch (Exception e) { Console.WriteLine($"[GameData] {e.Message}"); }
        }
        return Load(Seed, "Bundled", true);
    }

    // Without an explicit offline source the first successful attachment is the startup check.
    internal static IEnumerator<Wait> WatchConnections()
    {
        var offline = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GH_POE2_DATA"));
        if (offline) QueueUpdate(false);
        while (true)
        {
            yield return new Wait(GameHelperEvents.OnOpened);
            if (!offline) QueueUpdate(false);
            offline = false;
        }
    }

    public static void Reload() => QueueUpdate(true);

    private static void QueueUpdate(bool force)
    {
        // Preserve a reconnect that arrives while an earlier extraction is still running.
        lock (UpdateLock)
        {
            if (force && !pending.IsCompleted) return;
            pending = pending.ContinueWith(_ => CheckAsync(force), TaskScheduler.Default).Unwrap();
        }
    }

    private static async Task CheckAsync(bool force)
    {
        try
        {
            var source = Environment.GetEnvironmentVariable("GH_POE2_DATA");
            if (string.IsNullOrWhiteSpace(source))
            {
                var exe = Core.Process.Information?.MainModule?.FileName;
                if (exe == null) { Status = "Waiting for game"; return; }
                var root = Path.GetDirectoryName(exe)!;
                var index = Path.Combine(root, "Bundles2", "_.index.bin");
                source = File.Exists(index) ? index : Path.Combine(root, "Content.ggpk");
            }
            await Update(Path.GetFullPath(source), force);
        }
        catch (Exception ex)
        {
            Status = "Using previous data: " + ex.Message;
            Console.WriteLine("[GameData] " + Status);
        }
    }

    private static string Fingerprint(string path)
    {
        var file = new FileInfo(path);
        return $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
    }

    private static async Task Update(string source, bool force)
    {
        string Stamp() => Directory.Exists(source)
            ? string.Join("|", Directory.GetFiles(source).Where(f => f.EndsWith(".json") || f.EndsWith(".csd")).Order().Select(Fingerprint))
            : Fingerprint(source);
        var stamp = Stamp();
        var version = "v1-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stamp)))[..16];
        if (!force && Version == version) { Status = "Current"; return; }
        Status = "Building game data";
        Directory.CreateDirectory(Cache);
        var id = Guid.NewGuid().ToString("N");
        var dir = Path.Combine(Cache, id);
        if (File.Exists(source) && !File.Exists(Path.Combine(Tools, "node_modules", "pathofexile-dat", "package.json")))
            throw new FileNotFoundException("Missing decoder. Run npm ci in GameData/Tools.");
        var start = new ProcessStartInfo("py.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Tools,
            RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var arg in new[] { "-3", "-B", Path.Combine(Tools,"generate.py"), source, Seed, dir, version })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Python");
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        var log = (await errors).Trim();
        Console.WriteLine("[GameData] " + await output + log);
        if (process.ExitCode != 0) throw new InvalidDataException(log.Split('\n').LastOrDefault() ?? "Extraction failed");
        if (stamp != Stamp()) throw new IOException("Game files changed during extraction");
        var candidate = Load(dir, version);
        var manifest = Files.ToDictionary(f => f, f => Hash(Path.Combine(dir, f)));
        manifest["version"] = version;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonConvert.SerializeObject(manifest));
        var pointer = Path.Combine(Cache, "current");
        var temp = Path.Combine(dir, "pointer");
        File.WriteAllText(temp, id);
        if (File.Exists(pointer)) File.Replace(temp, pointer, Path.Combine(Cache,"previous"));
        else File.Move(temp, pointer);
        current = candidate;
        Status = "Updated";
    }
}
