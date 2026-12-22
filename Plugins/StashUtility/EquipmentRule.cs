namespace StashUtility
{
    using GameHelper.GameData;
    using GameHelper.Plugin;
    using System;
    using System.Collections.Generic;

    public sealed class EquipmentRule
    {
        public string Type;
        public int Threshold = 1;
        public bool Enabled = true;

        internal static readonly string[] Totals = { "sum.res", "sum.allres", "sum.attr", "sum.attack", "sum.phys", "sum.ele", "sum.local", "sum.localphys", "sum.localele" };
        internal bool IsTotal => Array.IndexOf(Totals, Type) >= 0;
        internal int Limit => IsTotal ? 9999 : 100;

        internal static List<EquipmentRule> Defaults() => new()
        {
            new() { Type = "MovementVelocity" },
            new() { Type = "BaseSpirit" },
            new() { Type = "GlobalIncreaseMeleeSkillGemLevel" },
            new() { Type = "GlobalIncreaseProjectileSkillGemLevel" },
            new() { Type = "GlobalIncreaseMinionSpellSkillGemLevel" },
            new() { Type = "GlobalIncreaseSpellSkillGemLevel" },
            new() { Type = "sum.res", Threshold = 90 },
            new() { Type = "sum.attr", Threshold = 80 },
            new() { Type = "sum.attack", Threshold = 50 },
            new() { Type = "sum.phys", Threshold = 25 },
        };

    }

    internal sealed class EquipmentEvaluator
    {
        private readonly EquipmentAffixTiers data;
        private readonly int maxTier;
        private readonly Dictionary<string, List<EquipmentRule>> byType = new(StringComparer.Ordinal);
        private readonly List<EquipmentRule> totals = new();
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ItemSnapshot, Result> cache = new();

        internal sealed class Result
        {
            internal bool Normal;
            internal List<(EquipmentRule Rule, float Value)> Hits;
            internal bool Great => Hits != null;

            internal void Add(EquipmentRule rule, float value) => (Hits ??= new()).Add((rule, value));
        }

        internal EquipmentEvaluator(EquipmentAffixTiers data, int tier, List<EquipmentRule> rules)
        {
            this.data = data;
            maxTier = Math.Clamp(tier, 1, 100);
            if (rules == null) return;
            foreach (var rule in rules)
            {
                if (!rule.Enabled) continue;
                if (rule.IsTotal)
                {
                    totals.Add(rule);
                    continue;
                }
                if (!byType.TryGetValue(rule.Type, out var group))
                    byType.Add(rule.Type, group = new());
                group.Add(rule);
            }
        }

        internal bool Uses(EquipmentAffixTiers current) => ReferenceEquals(data, current);

        internal Result Evaluate(ItemSnapshot item)
        {
            // Immutable snapshots are replaced when the host refreshes item contents.
            if (cache.TryGetValue(item, out var cached)) return cached;
            var result = Compute(item);
            cache.Add(item, result);
            return result;
        }

        private Result Compute(ItemSnapshot item)
        {
            var result = new Result();
            float res = 0, chaos = 0, attr = 0, phys = 0, ele = 0, localPhys = 0, localEle = 0;
            foreach (var mod in item.ExplicitMods)
            {
                bool ranked = data.TryGet(item.BaseId, item.Path, mod.Name, out _, out int tier);
                result.Normal |= ranked && tier <= maxTier;
                if (byType.Count == 0 && totals.Count == 0) continue;
                if (!data.TryGetModType(mod.Name, out var type)) continue;
                type = EquipmentAffixTiers.NormalizeTargetType(type);
                if (ranked && byType.TryGetValue(type, out var matching))
                {
                    foreach (var rule in matching)
                        if (tier <= rule.Threshold) result.Add(rule, tier);
                }
                if (totals.Count != 0) AddValues(type, mod);
            }

            void AddValues(string type, ItemModifier mod)
            {
                float average = (mod.First + mod.Second) / 2f;
                switch (type)
                {
                    case "FireResistance" or "ColdResistance" or "LightningResistance": res += mod.First; break;
                    case "DualResistance": res += 2 * mod.First; break;
                    case "AllResistances": res += 3 * mod.First; break;
                    case "ChaosResistance": chaos += mod.First; break;
                    case "Strength" or "Dexterity" or "Intelligence": attr += mod.First; break;
                    case "AllAttributes": attr += 3 * mod.First; break;
                    case "PhysicalDamage": phys += average; break;
                    case "ColdDamage" or "FireDamage" or "LightningDamage": ele += average; break;
                    case "LocalPhysicalDamage": localPhys += average; break;
                    case "LocalColdDamage" or "LocalFireDamage" or "LocalLightningDamage": localEle += average; break;
                }
            }

            if (totals.Count != 0)
            {
                // Use the rolled values on the item, never add a second copy from base data.
                float localChaos = 0;
                foreach (var mod in item.ImplicitMods ?? Array.Empty<ItemModifier>())
                {
                    string type = data.HasImplicitTypes ? data.ImplicitType(mod.Name) : LegacyImplicitType(mod.Name);
                    if (type == "LocalChaosDamage") localChaos += (mod.First + mod.Second) / 2f;
                    else if (type != null) AddValues(type, mod);
                }

                foreach (var rule in totals)
                {
                    float value = rule.Type switch
                    {
                        "sum.res" => res,
                        "sum.allres" => res + chaos,
                        "sum.attr" => attr,
                        "sum.attack" => phys + ele,
                        "sum.phys" => phys,
                        "sum.ele" => ele,
                        "sum.local" => localPhys + localEle + localChaos,
                        "sum.localphys" => localPhys,
                        "sum.localele" => localEle,
                        _ => 0,
                    };
                    if (value >= rule.Threshold)
                    {
                        result.Add(rule, value);
                    }
                }
            }
            return result;
        }

        // Bundled 0.5.5.4.2 snapshot and older external data.
        private static string LegacyImplicitType(string id) => id switch
        {
            "RingImplicitFireResistance1" or "BodyArmourImplicitFireResistance1" => "FireResistance",
            "RingImplicitColdResistance1" or "BodyArmourImplicitColdResistance1" => "ColdResistance",
            "RingImplicitLightningResistance1" or "BodyArmourImplicitLightningResistance1" => "LightningResistance",
            "RingImplicitChaosResistance1" or "BodyArmourImplicitChaosResistance1" or
                "ChaosResistDemigodsTorchImplicit" => "ChaosResistance",
            "RingImplicitFireColdResistance" or "RingImplicitFireLightningResistance" or
                "RingImplicitColdLightningResistance" => "DualResistance",
            "RingImplicitAllResistances1" or "AmuletImplicitAllElementalResistances" or
                "AllResistancesImplictBootsDemigods1" or "AllResistancesImplictHelmetDemigods1" or
                "AllResistancesDemigodsImplicit" => "AllResistances",
            "AmuletImplicitStrength1" or "BeltImplicitStrength1" => "Strength",
            "AmuletImplicitDexterity1" => "Dexterity",
            "AmuletImplicitIntelligence1" => "Intelligence",
            "AmuletImplicitAllAttributes1" or "AllAttributesImplicitWreath1" or
                "AllAttributesImplicitDemigodRing1" or "AllAttributesImplicitDemigodOneHandSword1" => "AllAttributes",
            "RingImplicitPhysicalDamage1" or "RingImplicitPhysicalDamage2" or
                "QuiverImplicitPhysicalDamage1" => "PhysicalDamage",
            "QuiverImplicitFireDamage1" => "FireDamage",
            "BeltImplicitLightningDamage1" => "LightningDamage",
            "StormBladeImplicitLocalLightningDamage_1" or "QuarterstaffImplicitBaseLightningDamage1" or
                "QuarterstaffImplicitBaseLightningDamage2" or "QuarterstaffImplicitBaseLightningDamage3" or
                "CrossbowImplicitLightningDamageUnique1" => "LocalLightningDamage",
            "BowImplicitBaseChaosDamage1" or "BowImplicitBaseChaosDamage2" or
                "BowImplicitBaseChaosDamage3" => "LocalChaosDamage",
            _ => null,
        };
    }
}
