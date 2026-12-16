using System;
using System.Collections.Generic;
using GameHelper.RemoteEnums.Entity;
using System.Collections.Concurrent;
using GameHelper.RemoteObjects.Components;
using GameHelper.RemoteObjects.States.InGameStateObjects;
using GameOffsets.Objects.States.InGameState;
using ImGuiNET;

namespace GameHelper.Plugin;

/// <summary>Lazy render-thread views. Consume during this frame only. Entity components remain live.</summary>
public sealed class EntityData
{
    private readonly List<KeyValuePair<EntityNodeKey, Entity>> awake = new();
    private readonly List<Entity> monsters = new();
    private readonly List<Entity> drops = new();
    private (int Frame, long Pid, IntPtr Address, string Hash) context;
    private bool ready, haveMonsters, haveDrops;

    internal EntityData() { }

    // The engine already keys the dictionary by entity ID. Do not build a second index.
    public Entity? Find(uint id)
    {
        return Lookup(Core.States.InGameStateObject.CurrentAreaInstance.AwakeEntities, id);
    }

    internal static Entity? Lookup(ConcurrentDictionary<EntityNodeKey, Entity> entities, uint id)
    {
        return entities.TryGetValue(new EntityNodeKey { id = id }, out var entity)
            && entity.Id == id ? entity : null;
    }

    private void Prepare()
    {
        var area = Core.States.InGameStateObject.CurrentAreaInstance;
        BeginFrame(ImGui.GetFrameCount(), Core.Process.Pid, area.Address, area.AreaHash, area.AwakeEntities);
    }

    internal void BeginFrame(int frame, long pid, IntPtr address, string hash,
        ConcurrentDictionary<EntityNodeKey, Entity> entities)
    {
        var key = (frame, pid, address, hash);
        if (ready && context == key) return;
        ready = haveMonsters = haveDrops = false;
        awake.Clear();
        monsters.Clear();
        drops.Clear();
        foreach (var entry in entities) awake.Add(entry);
        context = key;
        ready = true;
    }

    public IReadOnlyList<KeyValuePair<EntityNodeKey, Entity>> Awake
    {
        get { Prepare(); return awake; }
    }

    public IReadOnlyList<Entity> Monsters
    {
        get
        {
            Prepare();
            if (!haveMonsters)
            {
                // Include dead monsters for kill tracking. Consumers decide which states to draw.
                foreach (var entry in awake)
                    if (entry.Value.EntityType == EntityTypes.Monster) monsters.Add(entry.Value);
                haveMonsters = true;
            }
            return monsters;
        }
    }

    public IReadOnlyList<Entity> GroundItems
    {
        get
        {
            Prepare();
            if (!haveDrops)
            {
                foreach (var entry in awake)
                    if (entry.Value.IsValid && entry.Value.TryGetComponent<WorldItem>(out var world) &&
                        world.ItemEntityAddress != IntPtr.Zero) drops.Add(entry.Value);
                haveDrops = true;
            }
            return drops;
        }
    }
}
