using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MarketData;

public static partial class Market
{
    public const string DefaultLeague = "Conquerors of Wraeclast";
    internal static readonly string DirectoryPath = Path.Combine(AppContext.BaseDirectory, "configs", "MarketData");
    internal static string LeaguePath => Path.Combine(DirectoryPath, "leagues.json");
    private static string SettingsPath => Path.Combine(DirectoryPath, "settings.json");
    private static bool initialized;
    private static bool started;
    private static DateTime nextCheck;
    private static DateTime nextListAttempt;
    private static DateTime seenList;
    public static bool Automatic { get; private set; } = true;
    public static string League => configuredLeague;
    public static int Source => configuredSource;
    public static int RefreshMinutes => configuredRefreshMinutes;
    public static int Revision => generation;
    public static DateTime LastSyncUtc => LastFetchUtc;
    public static int PriceCount => LoadedItemCount;
    public static string LastError { get; private set; } = string.Empty;
    public static PriceSyncStatus Status => IsFetching ? PriceSyncStatus.Syncing :
        LastError.Length > 0 ? PriceSyncStatus.Error :
        LastFetchUtc == DateTime.MinValue ? PriceSyncStatus.Idle : PriceSyncStatus.Ready;

    private static void WriteJson(string path, object data)
    {
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(path + ".tmp", JsonConvert.SerializeObject(data, Formatting.Indented));
        File.Move(path + ".tmp", path, true);
    }

    private static JObject ReadSettings(string path)
    {
        try { if (File.Exists(path)) return JObject.Parse(File.ReadAllText(path)); }
        catch (Exception ex) { Console.WriteLine($"[Market] {ex.Message}"); }
        return new JObject();
    }

    private static void Save()
    {
        try { WriteJson(SettingsPath, new { Automatic, League, Source, RefreshMinutes }); }
        catch (Exception ex) { Console.WriteLine($"[Market] {ex.Message}"); }
    }

    public static void Initialize()
    {
        lock (Gate)
        {
            if (initialized) return;
            var settings = ReadSettings(SettingsPath);
            if (!settings.HasValues)
            {
                // A single migration independent of plugin enable order.
                foreach (var plugin in new[] { "LootValue", "LootTracker", "RunecraftHelper" })
                {
                    var old = ReadSettings(Path.Combine(AppContext.BaseDirectory, "Plugins", plugin, "config", "settings.txt"));
                    if (plugin == "LootValue")
                    {
                        settings["Source"] = old["PriceSource"];
                        settings["RefreshMinutes"] = old["RefreshIntervalMin"];
                    }
                    var saved = (string?)old["League"];
                    if (string.IsNullOrWhiteSpace(saved)) continue;
                    if ((bool?)old["LeaguePinned"] == true || (bool?)old["UseCustomLeague"] == true ||
                        (plugin == "LootValue" && saved != DefaultLeague && saved != "Runes of Aldur" && saved != "Forbidden Rites"))
                    {
                        settings["League"] = saved;
                        settings["Automatic"] = false;
                        break;
                    }
                }
            }
            Automatic = (bool?)settings["Automatic"] ?? true;
            configuredLeague = ((string?)settings["League"])?.Trim() ?? DefaultLeague;
            if (configuredLeague.Length == 0) configuredLeague = DefaultLeague;
            activeSource = configuredSource = (int?)settings["Source"] == SourcePoeNinja ? SourcePoeNinja : SourcePoe2Scout;
            configuredRefreshMinutes = Math.Clamp((int?)settings["RefreshMinutes"] ?? 5, 1, 120);
            initialized = true;
            Save();
            if (!NinjaLeagues.TryLoadFromDisk()) NinjaLeagues.StartRefresh();
            Tick();
        }
    }

    public static void Tick()
    {
        var now = DateTime.UtcNow;
        if (now < nextCheck && seenList == NinjaLeagues.FetchedUtc) return;
        lock (Gate)
        {
            nextCheck = now.AddSeconds(5);
            seenList = NinjaLeagues.FetchedUtc;
            if (NinjaLeagues.IsStale && now >= nextListAttempt && NinjaLeagues.Status != PriceSyncStatus.Syncing)
            {
                nextListAttempt = now.AddMinutes(5);
                NinjaLeagues.StartRefresh();
            }
            if (Automatic && NinjaLeagues.IsStale && NinjaLeagues.Status == PriceSyncStatus.Syncing) return;
            var league = Automatic && NinjaLeagues.TryPickDefault(out var current) ? current : League;
            if (!started || !string.Equals(league, League, StringComparison.OrdinalIgnoreCase))
                Select(Automatic ? null : league, Source, RefreshMinutes);
            else if (!IsFetching && now - lastFetchTime >= TimeSpan.FromMinutes(RefreshMinutes)) StartRefresh();
        }
    }

    // A null league follows the indexed softcore league. Manual choices survive list updates.
    public static void Select(string? league, int source, int minutes)
    {
        lock (Gate)
        {
            Automatic = string.IsNullOrWhiteSpace(league);
            var selected = Automatic ? (NinjaLeagues.TryPickDefault(out var current) ? current : League) : league!.Trim();
            configuredRefreshMinutes = Math.Clamp(minutes, 1, 120);
            source = source == SourcePoeNinja ? SourcePoeNinja : SourcePoe2Scout;
            if (started && source == Source && string.Equals(selected, League, StringComparison.OrdinalIgnoreCase))
            {
                Save();
                return;
            }
            var first = !started;
            started = true;
            generation++;
            if (!first) PoeNinjaRequests.ClearResponses();
            configuredLeague = selected;
            configuredSource = activeSource = source;
            flatPricesChaos.Clear();
            uniqueListingsByName.Clear();
            pathBasenameToItemName.Clear();
            LoadedItemCount = 0;
            lastFetchTime = DateTime.MinValue;
            chaosPerDivine = 12;
            chaosPerExalted = 0.1;
            DivineToExaltedRate = 0;
            Save();
            if (first && TryLoadCacheFromDisk() && !NeedsPathIndexRebuild() &&
                DateTime.UtcNow - lastFetchTime < TimeSpan.FromMinutes(RefreshMinutes)) return;
            DeleteCacheFromDisk();
            StartRefresh();
        }
    }

    public static void StartRefresh()
    {
        lock (Gate)
        {
            if (!started || IsFetching) return;
            nextCheck = DateTime.UtcNow.AddMinutes(1);
            StartFetch();
        }
    }
}
