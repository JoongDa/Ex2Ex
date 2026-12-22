"""Build a candidate snapshot from read-only local game tables. Publication belongs to the host."""
import argparse
import json
import re
import subprocess
import tempfile
from pathlib import Path
from generate_affix_tiers import generate

ROOT = Path(__file__).resolve().parent
JEWELS = {"strjewel":"Ruby", "dexjewel":"Emerald", "intjewel":"Sapphire",
          "str_radius_jewel":"Time-Lost Ruby", "dex_radius_jewel":"Time-Lost Emerald",
          "int_radius_jewel":"Time-Lost Sapphire"}
TABLETS = {"map_boss":"Overseer", "incursion":"Temple"}


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def descriptions(directory):
    result = {}
    for path in sorted(directory.glob("*.csd"), reverse=True):
        text = path.read_text(encoding="utf-16-le").lstrip("\ufeff")
        for block in re.split(r"(?m)^\s*description[ \t]*\r?$", text):
            match = re.match(r'\s*1\s+(\S+)\s+\d+\s+[^"\n]*"([^"]+)"', block)
            if match:
                label = re.sub(r"\{[^}]*\}", "#", match[2])
                result[match[1]] = re.sub(r"\[(?:[^|\]]*\|)?([^\]]+)\]", r"\1", label)
    return result


def implicit_types(tables, tiers):
    """Match whole stat vectors within this patch, never cross-version row numbers."""
    supported = {"FireResistance", "ColdResistance", "LightningResistance", "ChaosResistance",
                 "AllResistances", "Strength", "Dexterity", "Intelligence", "AllAttributes",
                 "PhysicalDamage", "ColdDamage", "FireDamage", "LightningDamage",
                 "LocalPhysicalDamage", "LocalColdDamage", "LocalFireDamage", "LocalLightningDamage"}
    special = {
        "RingImplicitFireColdResistance": "DualResistance",
        "RingImplicitFireLightningResistance": "DualResistance",
        "RingImplicitColdLightningResistance": "DualResistance",
        "QuarterstaffImplicitBaseLightningDamage1": "LocalLightningDamage",
        "BowImplicitBaseChaosDamage1": "LocalChaosDamage",
    }
    mods = tables["Mods"]
    def signature(row):
        return tuple(row[f"Stat{i}"] for i in range(1, 9))

    vectors = {}
    for row in mods:
        kind = special.get(row["Id"], tiers["ModTypes"].get(row["Id"]))
        if kind not in supported and kind not in special.values():
            continue
        key = signature(row)
        if key[0] is None or vectors.setdefault(key, kind) != kind:
            raise ValueError(f"Ambiguous implicit stat vector for {row['Id']}")

    result = {}
    for base in tables["BaseItemTypes"]:
        if base["Id"] not in tiers["Bases"]:
            continue
        for index in base.get("Implicit_Mods") or []:
            row = mods[index]
            kind = vectors.get(signature(row))
            if kind:
                result[row["Id"]] = kind
    return dict(sorted(result.items()))


def build(directory, seed, out, version):
    tables = {k:load(directory / (k + ".json")) for k in
              ("Tags","Mods","ModType","ItemClasses","BaseItemTypes")}
    stats = load(directory / "Stats.json")
    labels = descriptions(directory)
    if not stats or not labels:
        raise ValueError("Missing stat metadata or unsupported stat descriptions")
    tiers = generate(tables, version)
    implicit = implicit_types(tables, tiers)
    if implicit:
        tiers["ImplicitTypes"] = implicit
    data = {name:load(seed / (name + ".json")) for name in ("Waystone","Tablet","jewel_mod_ranges")}
    indexes = {name:{row["Id"]:row for row in rows} for name,rows in data.items()}
    raw = {}
    counts = {6:0, 11:0, 34:0}
    for row in tables["Mods"]:
        domain, gen, key = row["Domain"], row["GenerationType"], row["Id"]
        if domain not in (1,6,11,34) or gen not in (1,2):
            continue
        values = []
        for i in range(1,9):
            stat = row.get(f"Stat{i}")
            if stat is None:
                continue
            name = stats[stat]["Id"]
            low, high = row[f"Stat{i}Value"]
            values.append(dict(Id=name, Min=low, Max=high, Description=labels.get(name, "")))
        kind = "Prefix" if gen == 1 else "Suffix"
        if not key or key in raw:
            raise ValueError(f"Duplicate or empty mod ID: {key}")
        raw[key] = dict(Domain=domain, Type=kind, Name=row["Name"], Stats=values)
        if domain == 1:
            continue
        counts[domain] += 1
        tags = [tables["Tags"][ref]["Id"] for ref,weight in
                zip(row["SpawnWeight_Tags"],row["SpawnWeight_Values"],strict=True) if weight > 0]
        label = next((s["Description"] for s in values if s["Description"]), "") or row["Name"] or key
        if domain == 11:
            if not row["Name"]:
                continue
            categories = {JEWELS[tag] for tag in tags if tag in JEWELS}
            if any(cat in categories for cat in ("Ruby","Emerald","Sapphire")):
                categories.add("Diamond")
            if "radius_jewel" in tags:
                categories.update(v for v in JEWELS.values() if v.startswith("Time-Lost"))
            if any(cat.startswith("Time-Lost") for cat in categories):
                categories.add("Time-Lost Diamond")
            for cat in sorted(categories):
                ident = ("Jewel_" + cat + "_" + row["Name"] + "_" + kind).replace(" ", "_")
                if cat.endswith("Diamond") and ident not in indexes["jewel_mod_ranges"]:
                    continue  # Only attach aliases to existing cross-colour Diamond definitions.
                mod = indexes["jewel_mod_ranges"].setdefault(ident, dict(Id=ident, Name=label,
                    Type=kind, Category=cat, GameModId=key))
                mod.setdefault("GameIds", []).append(key)
                if values and len(mod["GameIds"]) == 1:
                    mod.update(MinRoll=values[0]["Min"], MaxRoll=values[0]["Max"])
                    if values[0]["Description"]:
                        mod["Name"] = row["Name"] + " (" + kind + "): " + values[0]["Description"]
            continue
        family = "Waystone" if domain == 6 else "Tablet"
        pool = indexes[family]
        base = re.sub(r"\d+$", "", key)
        ident = key if key in pool else base
        mod = pool.setdefault(ident, dict(Id=ident, Name=label))
        mod.setdefault("GameIds", []).append(key)
        if domain == 34:
            tag = next((t[14:] for t in tags if t.startswith("tower_augment_")), "general")
            mod.setdefault("Category", TABLETS.get(tag,tag.title()))
            mod["Affix"] = kind.lower()
            if values:
                lo,hi = values[0]["Min"],values[0]["Max"]
                if len(mod["GameIds"]) == 1:
                    mod.update(MinRoll=lo, MaxRoll=hi)
                else:
                    mod.update(MinRoll=min(lo,mod["MinRoll"]),MaxRoll=max(hi,mod["MaxRoll"]))
    if counts[6]<20 or counts[11]<50 or counts[34]<15 or len(tiers["Bases"])<100:
        raise ValueError(f"Incomplete game data: {counts}")
    out.mkdir(parents=True, exist_ok=True)
    docs = {k:list(v.values()) for k,v in indexes.items()}
    docs.update(equipment_affix_tiers=tiers, Mods=raw)
    for key,doc in docs.items():
        (out / (key+".json")).write_text(json.dumps(doc,ensure_ascii=False,separators=(",",":")),encoding="utf8")
    print(version,counts,len(raw),len(labels))


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("source",type=Path)
    p.add_argument("seed",type=Path)
    p.add_argument("out",type=Path)
    p.add_argument("version")
    args = p.parse_args()
    if args.source.is_dir():
        build(args.source,args.seed,args.out,args.version)
    else:
        with tempfile.TemporaryDirectory() as temp:
            subprocess.run(["node",str(ROOT/"extract.mjs"),str(args.source),temp],check=True,timeout=150)
            build(Path(temp),args.seed,args.out,args.version)
