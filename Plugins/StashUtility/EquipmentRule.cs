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

        internal static (bool Normal, bool Great) Evaluate(ItemSnapshot item, EquipmentAffixTiers data,
            int maxTier, List<EquipmentRule> rules, Action<EquipmentRule, float> report = null)
        {
            bool normal = false, great = false;
            float res = 0, chaos = 0, attr = 0, phys = 0, ele = 0, localPhys = 0, localEle = 0;
            foreach (var mod in item.ExplicitMods)
            {
                bool ranked = data.TryGet(item.BaseId, item.Path, mod.Name, out _, out int tier);
                normal |= ranked && tier <= Math.Clamp(maxTier, 1, 100);
                if (rules == null || !data.TryGetModType(mod.Name, out var type)) continue;
                type = EquipmentAffixTiers.NormalizeTargetType(type);
                if (ranked)
                {
                    foreach (var rule in rules)
                    {
                        if (!rule.Enabled || rule.Type != type || tier > rule.Threshold) continue;
                        great = true;
                        report?.Invoke(rule, tier);
                    }
                }

                AddValues(type, mod);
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

            if (rules != null)
            {
                // BaseItemTypes.Implicit_Mods + Mods.Stat1/Stat2, patch 0.5.5.4.2.
                // Use the rolled values on the item, never add a second copy from base data.
                float localChaos = 0;
                foreach (var mod in item.ImplicitMods ?? Array.Empty<ItemModifier>())
                {
                    string type = mod.Name switch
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
                    if (type == "LocalChaosDamage") localChaos += (mod.First + mod.Second) / 2f;
                    else if (type != null) AddValues(type, mod);
                }

                foreach (var rule in rules)
                {
                    if (!rule.Enabled) continue;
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
                        great = true;
                        report?.Invoke(rule, value);
                    }
                }
            }
            return (normal, great);
        }
    }
}
