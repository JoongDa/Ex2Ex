namespace HighlightedItems;

using System;
using System.Collections.Generic;
using System.Linq;
using GameHelper.Plugin;
using System.Numerics;
using ClickableTransparentOverlay.Win32;

public sealed class SavedFilter
{
    public string Name = "", Folder = "", Query = "";
}

public sealed class HighlightedItemsSettings : IPSettings
{
    public bool UseCustomFilter;
    public VK DepositKey, TakeKey = VK.F1;
    public bool DepositButton = true, Invert, ReuseKey, Counts, StackSizes = true;
    public bool Reset = true, ShowBag = true, ShowStash = true, Popup, CancelRight = true;
    public bool Restore = true, CustomBag, CustomStash;
    public Vector2 BagPos, StashPos;
    public Vector4 Color = new(0.85f, 0.4f, 1, 1);
    public float Thickness = 2, Radius, Inset = 8;
    public bool UseThreadSleep, VerifyButton = true;
    public int Idle = 200, Delay = 20;
    public HashSet<int> Reserved = new();
    public List<SavedFilter> Saved = new();
}

internal sealed class Filter
{
    public string Query = "";
    private string previous;
    private readonly List<List<Func<ItemSnapshot, bool>>> groups = new();
    public bool Valid { get; private set; }
    public bool Empty => string.IsNullOrWhiteSpace(Query);

    public void Compile()
    {
        if (previous == Query) return;
        previous = Query;
        groups.Clear();
        Valid = false;
        if (!Empty)
        {
            foreach (var clause in Query.Split('|'))
            {
                var group = new List<Func<ItemSnapshot, bool>>();
                foreach (var part in clause.Split('&'))
                {
                    var token = part.Trim();
                    bool negate = token.StartsWith('!');
                    if (negate) token = token[1..].Trim();
                    var pair = token.Split(':', 2, StringSplitOptions.TrimEntries);
                    var term = pair[^1];
                    if (term.Length == 0) return;
                    bool Has(string value) => value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
                    Func<ItemSnapshot, bool> test = (pair.Length == 1 ? "" : pair[0].ToLowerInvariant()) switch
                    {
                        "" => i => Has(i.Name) || Has(i.BaseId) || Has(i.Path),
                        "name" => i => Has(i.Name),
                        "path" => i => Has(i.Path),
                        "base" => i => Has(i.BaseId),
                        "mod" => i => i.ExplicitMods.Concat(i.ImplicitMods).Any(m => Has(m.Name)),
                        "rarity" when term.ToLowerInvariant() is "normal" or "magic" or "rare" or "unique"
                            => i => string.Equals(i.Rarity?.ToString(), term, StringComparison.OrdinalIgnoreCase),
                        "stack" when int.TryParse(term, out var n) && n > 0 => i => i.Quantity >= n,
                        _ => null
                    };
                    if (test == null) return;
                    group.Add(negate ? i => !test(i) : test);
                }
                groups.Add(group);
            }
        }
        Valid = true;
    }

    public bool Matches(ItemSnapshot item)
    {
        if (!Valid || Empty) return false;
        foreach (var group in groups)
        {
            bool match = true;
            foreach (var test in group)
                if (!test(item)) { match = false; break; }
            if (match) return true;
        }
        return false;
    }
}