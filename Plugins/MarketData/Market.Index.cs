using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;

namespace MarketData;

public enum PriceSyncStatus { Idle, Syncing, Ready, Error }

public static partial class Market
{
    public static bool TryGetExaltedPrice(string itemName, out double value)
    {
        lock (Gate)
        {
            var price = GetPrice(itemName);
            value = price != null && chaosPerExalted > 0 ? price.PriceChaos / chaosPerExalted : 0;
            return value > 0;
        }
    }

    public static bool TryGetNameByArtId(string artId, out string name)
    {
        lock (Gate) return pathBasenameToItemName.TryGetValue(NormalizeKey(artId), out name!);
    }

    public static bool TryGetPriceByArtId(string artId, out double value)
    {
        lock (Gate)
        {
            value = 0;
            return TryGetNameByArtId(artId, out var name) && TryGetExaltedPrice(name, out value);
        }
    }

    private static Dictionary<string, string> IndexArt(JObject parsed, Dictionary<string, string> aggregatedArtNames)
    {
        var nameById = new Dictionary<string, string>(StringComparer.Ordinal);
        // {ninjaId → bare art-id} and {ninjaId → grade}, plus {bare art → set of grades}
        // so we can tell a shared-icon tier family from a per-tier-icon family AFTER
        // seeing every item in this type (the grade suffix is only valid for the former).
        var bareArtById = new Dictionary<string, string>(StringComparer.Ordinal);
        var gradeById = new Dictionary<string, int>(StringComparer.Ordinal);
        var gradesPerArt = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        // {ninjaId → art-id + level}. Leveled items (UncutGems / Thaumaturgic Flux)
        // reuse ONE icon across all levels; poe.ninja encodes the level as a trailing
        // "-<n>" in its id. Pairing art + level gives each level its own key, matched
        // game-side by dds-art + the level parsed from BaseItemType.Id "…Level<n>".
        var levelKeyById = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parsed["items"] is JArray itemsArr)
        {
            foreach (var it in itemsArr)
            {
                var id = it["id"]?.Value<string>();
                if (string.IsNullOrEmpty(id)) continue;
                var name = it["name"]?.Value<string>();
                var level = TrailingLevel(id);
                if (level >= 0 && !string.IsNullOrWhiteSpace(name) &&
                    !name.Contains(level.ToString(), StringComparison.Ordinal))
                    name += " " + level;
                if (!string.IsNullOrEmpty(name)) nameById[id!] = name!;
                // image filename (no extension) is the game's internal art id, e.g.
                // ".../CurrencyUpgradeToRare.png" → "CurrencyUpgradeToRare".
                var art = ExtractArtId(it["image"]?.Value<string>() ?? it["icon"]?.Value<string>());
                if (string.IsNullOrEmpty(art)) continue;
                var grade = DetectCurrencyGrade(id!);
                bareArtById[id!] = art!;
                gradeById[id!] = grade;
                if (!gradesPerArt.TryGetValue(art!, out var grades))
                {
                    grades = new HashSet<int>();
                    gradesPerArt[art!] = grades;
                }
                grades.Add(grade);

                if (level >= 0) levelKeyById[id!] = art! + level.ToString();
            }
        }

        // The game's BaseItemType.Id (our lookup key) equals the art-asset name, EXCEPT
        // for shared-icon tier families (base / Greater / Perfect reuse ONE icon, e.g.
        // Chaos = "CurrencyRerollRare", Greater = "…2", Perfect = "…3"). There the game
        // appends a tier digit, so we mirror it. When each tier has its OWN icon
        // (essences, soul cores — poe.ninja still prefixes the id "greater-"/"perfect-"
        // but the art already encodes the tier), appending a digit invents a key that
        // matches nothing. We detect a shared icon as one art that carries >1 grade.
        var artById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in bareArtById)
        {
            var art = kv.Value;
            var grade = gradeById[kv.Key];
            var shared = gradesPerArt[art].Count > 1;
            var artKey = (shared && grade > 1) ? art + grade.ToString() : art;
            artById[kv.Key] = artKey;
            // art-id → English name for ALL items (priced or not), so the overlay can
            // show a readable label regardless of client language.
            if (nameById.TryGetValue(kv.Key, out var nm))
            {
                var nk = NormalizeKey(artKey);
                if (nk.Length > 0) aggregatedArtNames[nk] = nm;
                if (levelKeyById.TryGetValue(kv.Key, out var lvl))
                {
                    var lnk = NormalizeKey(lvl);
                    if (lnk.Length > 0) aggregatedArtNames[lnk] = nm;
                }
            }
        }
        return nameById;
    }

    internal static void ReadRates(JObject parsed, out double baseToEx, out double divToEx)
    {
        var core = parsed["core"];
        var rates = core?["rates"];
        var primary = core?["primary"]?.Value<string>() ?? string.Empty;

        // Units of `ccy` per one base unit. The base currency is implicitly 1 and never listed.
        double Per(string ccy) => string.Equals(primary, ccy, StringComparison.OrdinalIgnoreCase)
            ? 1.0
            : rates?[ccy]?.Value<double>() ?? 0;

        baseToEx = Per("exalted");
        var divPerBase = Per("divine");
        divToEx = divPerBase > 0 ? baseToEx / divPerBase : 0;
    }

    // poe.ninja id slug → trailing "-<n>" level (e.g. "thaumaturgic-flux-9" → 9), or -1 if none.
    // Requires the digits be preceded by '-' so "greater-regal-orb" / "perfect-flux" stay -1.
    private static int TrailingLevel(string id)
    {
        if (string.IsNullOrEmpty(id)) return -1;
        int i = id.Length;
        while (i > 0 && char.IsDigit(id[i - 1])) i--;
        if (i == id.Length || i == 0 || id[i - 1] != '-') return -1;
        return int.TryParse(id.AsSpan(i), out var n) ? n : -1;
    }

    // Tier of a poe.ninja currency id slug: base=1, "greater-…"=2, "perfect-…"=3. Only meaningful
    // for shared-icon tier families (see the artById build above) — a per-tier-icon family carries
    // the tier in the art name itself and ignores this.
    public static int DetectCurrencyGrade(string ninjaId)
    {
        if (string.IsNullOrEmpty(ninjaId)) return 1;
        if (ninjaId.StartsWith("perfect-", StringComparison.Ordinal)) return 3;
        if (ninjaId.StartsWith("greater-", StringComparison.Ordinal)) return 2;
        return 1;
    }

    // poe.ninja image URLs end with the item's art asset, e.g.
    //   "/gen/image/<base64>/<hash>/CurrencyUpgradeToRare.png"
    // The filename (without extension) is the game's language-independent internal art id.
    public static string ExtractArtId(string? imageUrl)
    {
        if (string.IsNullOrEmpty(imageUrl)) return string.Empty;
        var s = imageUrl;
        int q = s.IndexOf('?');
        if (q >= 0) s = s.Substring(0, q);
        int slash = s.LastIndexOf('/');
        if (slash >= 0) s = s.Substring(slash + 1);
        int dot = s.LastIndexOf('.');
        if (dot > 0) s = s.Substring(0, dot);
        return s;
    }
}
