// <copyright file="GameItemData.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Plugin
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Numerics;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameOffsets.Objects.States.InGameState;
    using GameOffsets.Objects.UiElement;
    using ImGuiNET;

    public enum ItemSource { Backpack = 0, Stash = 2, Merchant, Ritual, Hovered, BackpackPanel, Spoils }
    public enum ItemReadStatus { Unavailable, Ready, Closed, Unsupported, Partial }

    public sealed record ItemModifier(string Name, float First, float Second);

    public sealed record ItemSnapshot(
        string Path, string BaseId, string Name, string Icon, int Quantity, Rarity? Rarity,
        IReadOnlyList<ItemModifier> ExplicitMods, IReadOnlyList<ItemModifier> ImplicitMods,
        IReadOnlyList<ItemModifier> EnchantMods, IReadOnlyList<ItemModifier> HellscapeMods)
    {
        public IReadOnlyList<ItemModifier> MagicMods { get; init; } = Array.Empty<ItemModifier>();
        public WaystoneStats? Waystone { get; init; }
    }

    public sealed record WaystoneStats(int Rarity, int PackSize, int MonsterRarity,
        int Effectiveness, int DropChance, int Quality, bool HasStats);

    /// <summary>Position and size are screen pixels for visible cells. Backpack uses grid coordinates.</summary>
    public sealed record ItemSlot(ItemSnapshot Item, Vector2? Position, Vector2? Size, Vector2? GridPosition)
    {
        public Vector2? GridEnd { get; init; }
        internal IntPtr ItemPointer { get; init; }
        public bool SameInventoryItem(ItemSlot other) =>
            ItemPointer != IntPtr.Zero && ItemPointer == other.ItemPointer &&
            GridPosition == other.GridPosition && GridEnd == other.GridEnd &&
            Item.Path == other.Item.Path && Item.Quantity == other.Item.Quantity;
    }

    /// <summary>Only Ready with zero slots means a successfully read empty container.</summary>
    public sealed record ItemResult(ItemReadStatus Status, IReadOnlyList<ItemSlot> Slots)
    {
        /// <summary>Backpack content remains usable even when its UI is closed or unavailable.</summary>
        public ItemReadStatus PanelStatus { get; init; } = Status;
        public long HoveredKey { get; init; }
        public int HoveredDistance { get; init; }
        public bool IsVisible => PanelStatus is ItemReadStatus.Ready or ItemReadStatus.Partial;
    }

    /// <summary>Call from DrawUI on the overlay thread. Results contain no live memory objects.</summary>
    public sealed partial class GameItemData
    {
        internal const int TileItemOffset = 0x4E0;
        private readonly Dictionary<ItemSource, ItemResult> results = new();
        private readonly Dictionary<IntPtr, ItemSnapshot?> items = new();
        private (int Frame, IntPtr Root, IntPtr Area, string Hash, bool Controller) context;

        private readonly record struct Identity(IntPtr Details, IntPtr Components, IntPtr End, IntPtr VTable, uint Owner, IntPtr Wrapper);
        private readonly record struct Entry(Identity Identity, ItemSnapshot Value, long Until);
        private readonly Dictionary<(ItemSource Source, IntPtr Address), Entry> content = new();
        private readonly Queue<(IntPtr Node, float Scroll)> scanQueue = new();
        private readonly HashSet<IntPtr> scanVisited = new(), scanSeen = new();
        private (long Pid, IntPtr Root, IntPtr Area, string Hash, bool Controller, IntPtr Player) session;
        private const int VisibleLifetime = 150;
        private const int ClosedLifetime = 500;
        private readonly record struct BackpackKey(IntPtr Inventory, int Revision, IntPtr First, IntPtr Last,
            IntPtr Panel, bool Visible);
        private sealed record BackpackContent(ItemSlot[] Slots, Dictionary<IntPtr, ItemSnapshot> ByAddress,
            Dictionary<ItemSnapshot, int> Index);
        private readonly FrameMemo<BackpackKey, BackpackContent> openBag = new(VisibleLifetime);
        private readonly FrameMemo<BackpackKey, BackpackContent> closedBag = new(ClosedLifetime);
        private bool backpackReadThisFrame;
        private IntPtr[] stashCells = Array.Empty<IntPtr>();
        private readonly Dictionary<IntPtr, (IntPtr Pointer, ItemSnapshot? Item)> stashTiles = new();
        private long stashUntil;
        private readonly Dictionary<IntPtr, (Vector2 Position, UiElementBaseOffset Data)> parents = new();
        private long pruneAt;
        private readonly Dictionary<ItemSource, (IntPtr Root, int Frame)> panels = new();
        private readonly HashSet<IntPtr> inventoryPointers = new();

        internal GameItemData() { }

        public ItemResult Get(ItemSource source) => Get(source, false);

        // Boundary snapshots bypass cross-frame reuse without invalidating other panels.
        public ItemResult GetLiveBackpack() => Get(ItemSource.Backpack, true);

        // Resolve the hovered UI tile only when an interaction needs confirmation.
        public bool IsInventorySlotHovered(ItemSlot slot) =>
            slot.ItemPointer != IntPtr.Zero && TryGetHoveredTile(out _, out var item) && item == slot.ItemPointer;

        private (int Frame, IntPtr Ui, uint Pid) hoverKey;
        private IntPtr hoveredOwner;
        private IntPtr hoveredItem;

        internal bool TryGetHoveredTile(out IntPtr owner, out IntPtr item)
        {
            const int uiContextOffset = 0x90;
            const int hoverOwnerOffset = 0x770;
            var ui = Core.States.InGameStateObject.GameUi.Address;
            var key = (ImGui.GetFrameCount(), ui, Core.Process.Pid);
            if (hoverKey != key)
            {
                hoverKey = key;
                hoveredOwner = hoveredItem = IntPtr.Zero;
                if (ui != IntPtr.Zero &&
                    Core.Process.TryRead(ui + uiContextOffset, out IntPtr contextPtr) && contextPtr != IntPtr.Zero &&
                    Core.Process.TryRead(contextPtr + hoverOwnerOffset, out IntPtr tile) && tile != IntPtr.Zero &&
                    Core.Process.TryRead(tile + TileItemOffset, out IntPtr entity))
                {
                    hoveredOwner = tile;
                    hoveredItem = entity;
                }
            }
            owner = hoveredOwner;
            item = hoveredItem;
            return item != IntPtr.Zero;
        }

        private ItemResult Get(ItemSource source, bool live)
        {
            using var sample = new DataPerformance.Sample(source switch
            {
                ItemSource.Backpack or ItemSource.BackpackPanel => DataPerformance.Metric.Backpack,
                ItemSource.Stash => DataPerformance.Metric.Stash,
                ItemSource.Merchant => DataPerformance.Metric.Merchant,
                ItemSource.Spoils => DataPerformance.Metric.Spoils,
                ItemSource.Ritual => DataPerformance.Metric.Ritual,
                _ => DataPerformance.Metric.Hovered
            });
            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                ResetContent();
                results.Clear();
                items.Clear();
                return Empty(ItemReadStatus.Unavailable);
            }

            BeginFrame();
            var state = Core.States.InGameStateObject;
            var area = state.CurrentAreaInstance;
            var ui = state.GameUi;
            if (live && (source == ItemSource.Stash || !backpackReadThisFrame))
            {
                Invalidate(source);
            }
            else if (results.TryGetValue(source, out var cached))
            {
                sample.Hit();
                return cached;
            }
            var result = source switch
            {
                ItemSource.Backpack => ReadBackpack(area.ServerDataObject, ui),
                ItemSource.Hovered => ReadHovered(state.MouseOverEntity),
                _ when Core.GHSettings.EnableControllerMode => Empty(ItemReadStatus.Unsupported),
                _ when ui.Address == IntPtr.Zero => Empty(ItemReadStatus.Unavailable),
                _ => ReadPanel(source, ui)
            };
            if (source != ItemSource.Hovered && result.Status != ItemReadStatus.Ready)
                Invalidate(source);
            results[source] = result;
            return result;
        }

        private void ResetContent()
        {
            openBag.Clear();
            closedBag.Clear();
            stashUntil = 0;
            stashTiles.Clear();
            stashCells = Array.Empty<IntPtr>();
            panels.Clear();
            content.Clear();
        }

        private void Invalidate(ItemSource source)
        {
            if (source == ItemSource.Backpack)
            {
                openBag.Clear();
                closedBag.Clear();
            }
            if (source == ItemSource.Stash)
            {
                stashUntil = 0;
                stashTiles.Clear();
                stashCells = Array.Empty<IntPtr>();
            }
            if (source is ItemSource.Backpack or ItemSource.Stash) return;
            // Removing during enumeration is supported on .NET Core 3+.
            foreach (var key in content.Keys)
                if (key.Source == source) content.Remove(key);
        }

        private void BeginFrame()
        {
            var state = Core.States.InGameStateObject;
            var area = state.CurrentAreaInstance;
            var key = (ImGui.GetFrameCount(), state.GameUi.Address, area.Address, area.AreaHash, Core.GHSettings.EnableControllerMode);
            var current = ((long)Core.Process.Pid, state.GameUi.Address, area.Address, area.AreaHash,
                Core.GHSettings.EnableControllerMode, area.Player?.Address ?? IntPtr.Zero);
            if (key == context && current == session) return;
            var now = Environment.TickCount64;
            if (current != session || !DataPerformance.Enabled || content.Count > 4096)
                ResetContent();
            else if (now >= pruneAt)
            {
                foreach (var entry in content)
                    if (entry.Value.Until <= now) content.Remove(entry.Key);
                pruneAt = now + 500;
            }
            session = current;
            context = key;
            backpackReadThisFrame = false;
            parents.Clear();
            results.Clear();
            items.Clear();
        }

        // The hover and loot overlays reference the same ground wrapper and inner item.
        // Only the immutable item details are reused. Distance is evaluated at the cursor every frame.
        public ItemSnapshot? GetGroundItem(Entity entity)
        {
            if (!entity.IsValid || !entity.TryGetComponent<WorldItem>(out var world) ||
                world.ItemEntityAddress == IntPtr.Zero) return null;
            BeginFrame();
            return ReadItem(world.ItemEntityAddress, ItemSource.Hovered, entity);
        }

        private static ItemResult Empty(ItemReadStatus status) => new(status, Array.Empty<ItemSlot>());

        private static IReadOnlyList<ItemModifier> CopyMods(
            List<(string name, (float value0, float value1) values)>? mods)
        {
            if (mods == null || mods.Count == 0) return Array.Empty<ItemModifier>();
            return mods.ConvertAll(m => new ItemModifier(m.name, m.values.value0, m.values.value1)).AsReadOnly();
        }

        private ItemSnapshot? ReadItem(IntPtr address, ItemSource? source = null, Entity? ground = null)
        {
            using var sample = new DataPerformance.Sample(DataPerformance.Metric.Item);
            if (items.TryGetValue(address, out var cached))
            {
                sample.Hit();
                return cached;
            }
            var key = (source.GetValueOrDefault(), address);
            var reuse = (ground != null || source is ItemSource.Ritual or ItemSource.Spoils or ItemSource.Merchant) && DataPerformance.Enabled;
            Identity identity = default;
            items[address] = null;
            if (!Core.Process.Handle.TryReadMemory<ItemStruct>(address, out var header))
            {
                if (reuse) content.Remove(key);
                return null;
            }
            if (reuse)
            {
                identity = new(header.EntityDetailsPtr, header.ComponentListPtr.First, header.ComponentListPtr.Last, header.VTablePtr,
                    ground?.Id ?? 0, ground?.Address ?? IntPtr.Zero);
                if (content.TryGetValue(key, out var entry))
                {
                    if (entry.Until > Environment.TickCount64 && entry.Identity == identity)
                    {
                        sample.Hit();
                        return items[address] = entry.Value;
                    }
                    content.Remove(key);
                }
            }
            if (!PluginUiElementReflection.TryValidateItemHeader(header, out var path, out _)) return null;
            var item = new Item(address);
            if (!item.IsValid || item.Path != path) return null;
            var snapshot = Snapshot(item);
            if (snapshot.Quantity <= 0) return null;
            if (reuse)
                content[key] = new(identity, snapshot, Environment.TickCount64 + (ground != null ? 500 : source == ItemSource.Merchant ? 250 : 200));
            items[address] = snapshot;
            return snapshot;
        }

        public static ItemSnapshot Snapshot(Item item)
        {
            var path = item.Path;
            item.TryGetComponent<Base>(out var type);
            item.TryGetComponent<RenderItem>(out var art);
            item.TryGetComponent<Mods>(out var mods);
            item.TryGetComponent<ObjectMagicProperties>(out var magic);
            var count = item.TryGetComponent<Stack>(out var stack) ? stack.Count : 1;
            return new ItemSnapshot(path, type?.InternalName ?? "", type?.BaseItemName ?? "",
                art?.ResourcePath ?? "", count, mods?.Rarity, CopyMods(mods?.ExplicitMods),
                CopyMods(mods?.ImplicitMods), CopyMods(mods?.EnchantMods), CopyMods(mods?.HellscapeMods))
            {
                MagicMods = CopyMods(magic?.Mods),
                Waystone = mods != null && (path.Contains("MapKey", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("Waystone", StringComparison.OrdinalIgnoreCase) ||
                    type?.BaseItemName.Contains("Waystone") == true) ? ReadWaystone(item, mods) : null
            };
        }

        private static WaystoneStats ReadWaystone(Item item, Mods mods)
        {
            var reader = Core.Process.Handle;
            int quality = 0;
            foreach (var pair in item.GetComponentAddressPairs())
            {
                if (pair.Key == "Quality" && pair.Value != IntPtr.Zero)
                    reader.TryReadMemory<int>(pair.Value + 0x18, out quality);
            }
            var stats = new Dictionary<GameStats, int>();
            if (reader.TryReadMemory<GameOffsets.Objects.Components.ModsOffsets>(mods.Address, out var data))
            {
                foreach (var stat in reader.ReadStdVector<GameOffsets.Objects.Components.StatArrayStruct>(data.Details0.StatsFromMods))
                    stats[(GameStats)stat.key] = stat.value;
            }
            return new(
                stats.GetValueOrDefault(GameStats.map_item_drop_rarity_positive_percentage_final_from_map),
                stats.GetValueOrDefault(GameStats.map_pack_size_positive_percentage_final_from_map),
                stats.GetValueOrDefault(GameStats.map_number_of_magic_and_rare_packs_positive_percentage_final_and_rare_monster_modifiers_chance_positive_percentage_final_from_map),
                stats.GetValueOrDefault(GameStats.map_monster_potency_positive_percentage_final_from_map),
                stats.GetValueOrDefault(GameStats.map_map_item_drop_chance_positive_percentage_final_from_map),
                quality, stats.ContainsKey(GameStats.map_item_drop_rarity_positive_percentage_final_from_map) ||
                stats.ContainsKey(GameStats.map_pack_size_positive_percentage_final_from_map) ||
                stats.ContainsKey(GameStats.map_number_of_magic_and_rare_packs_positive_percentage_final_and_rare_monster_modifiers_chance_positive_percentage_final_from_map) ||
                stats.ContainsKey(GameStats.map_monster_potency_positive_percentage_final_from_map) ||
                stats.ContainsKey(GameStats.map_map_item_drop_chance_positive_percentage_final_from_map));
        }

        private ItemResult ReadHovered(Entity hovered)
        {
            if (hovered == null || !hovered.IsValid) return Empty(ItemReadStatus.Ready);
            var address = hovered.Address;
            ItemSnapshot? item;
            if (hovered.TryGetComponent<WorldItem>(out var world) && world.ItemEntityAddress != IntPtr.Zero)
            {
                address = world.ItemEntityAddress;
                item = ReadItem(address, ItemSource.Hovered, hovered);
            }
            else
            {
                if (!hovered.TryGetComponent<Base>(out _)) return Empty(ItemReadStatus.Ready);
                item = ReadItem(address);
            }
            if (item == null) return Empty(ItemReadStatus.Unavailable);
            var player = Core.States.InGameStateObject.CurrentAreaInstance.Player;
            return new(ItemReadStatus.Ready, Array.AsReadOnly(new[] { new ItemSlot(item, null, null, null) }))
            {
                HoveredKey = hovered.Id != 0 ? hovered.Id : address.ToInt64(),
                HoveredDistance = player.IsValid ? player.DistanceFrom(hovered) : 0
            };
        }

        private ItemResult ReadBackpack(ServerData server, ImportantUiElements ui)
        {
            var reader = Core.Process.Handle;
            if (server.Address == IntPtr.Zero ||
                !server.PlayerInventories.TryGetValue(InventoryName.MainInventory1, out var address) ||
                !reader.TryReadMemory<InventoryStruct>(address, out var inventory))
                return Empty(ItemReadStatus.Unavailable);

            var count = (long)inventory.TotalBoxes.X * inventory.TotalBoxes.Y;
            if (inventory.TotalBoxes.X <= 0 || inventory.TotalBoxes.Y <= 0 || count > 4096 ||
                inventory.ItemList.Last - inventory.ItemList.First != count * IntPtr.Size)
                return Empty(ItemReadStatus.Unavailable);
            var rightPanel = ui.Address == IntPtr.Zero ? IntPtr.Zero : ui.RightPanel.Address;
            var visible = !Core.GHSettings.EnableControllerMode && rightPanel != IntPtr.Zero && ui.RightPanel.IsVisible;
            var key = new BackpackKey(address, inventory.ServerRequestCounter, inventory.ItemList.First,
                inventory.ItemList.Last, rightPanel, visible);
            var memo = visible ? openBag : closedBag;
            (visible ? closedBag : openBag).Clear();
            var now = Environment.TickCount64;
            // A closed bag can be queried at sparse intervals without a continuous UI frame sequence.
            var frame = visible ? context.Frame : 0;
            if (!memo.TryGet(key, frame, now, out var bag))
            {
                var pointers = reader.ReadStdVector<IntPtr>(inventory.ItemList);
                if (pointers.Length != count) return Empty(ItemReadStatus.Unavailable);
                var grid = new List<ItemSlot>();
                var byAddress = new Dictionary<IntPtr, ItemSnapshot>();
                var index = new Dictionary<ItemSnapshot, int>(ReferenceEqualityComparer.Instance);
                inventoryPointers.Clear();
                foreach (var pointer in pointers)
                {
                    if (pointer == IntPtr.Zero || !inventoryPointers.Add(pointer)) continue;
                    if (!reader.TryReadMemory<InventoryItemStruct>(pointer, out var entry) ||
                        ReadItem(entry.Item, ItemSource.Backpack) is not { } item)
                        return Empty(ItemReadStatus.Unavailable);
                    if (!byAddress.TryAdd(entry.Item, item)) continue;
                    index.Add(item, grid.Count);
                    grid.Add(new(item, null, null, new Vector2(entry.SlotStart.X, entry.SlotStart.Y))
                    {
                        GridEnd = new Vector2(entry.SlotEnd.X, entry.SlotEnd.Y),
                        ItemPointer = entry.Item
                    });
                }
                bag = new(grid.ToArray(), byAddress, index);
                if (DataPerformance.Enabled) memo.Store(key, frame, now, bag);
                backpackReadThisFrame = true;
            }

            var slots = new List<ItemSlot>(bag.Slots);
            var indexByItem = bag.Index;
            var panel = Core.GHSettings.EnableControllerMode ? Empty(ItemReadStatus.Unsupported)
                : ui.Address == IntPtr.Zero ? Empty(ItemReadStatus.Unavailable)
                : !visible ? Empty(ItemReadStatus.Closed)
                : ReadPanel(ItemSource.Backpack, ui, bag.ByAddress);
            foreach (var cell in panel.Slots)
            {
                var index = indexByItem[cell.Item];
                slots[index] = slots[index] with { Position = cell.Position, Size = cell.Size };
            }

            if (!reader.TryReadMemory<InventoryStruct>(address, out var after) ||
                after.ServerRequestCounter != inventory.ServerRequestCounter ||
                after.ItemList.First != inventory.ItemList.First || after.ItemList.Last != inventory.ItemList.Last)
                return Empty(ItemReadStatus.Unavailable);
            var panelStatus = panel.Status;
            if (panelStatus == ItemReadStatus.Ready && panel.Slots.Count != slots.Count)
                panelStatus = ItemReadStatus.Partial;
            return new(ItemReadStatus.Ready, slots.AsReadOnly()) { PanelStatus = panelStatus };
        }

        internal static bool TryChildren(IntPtr address, out IntPtr[] children, out bool visible)
        {
            children = Array.Empty<IntPtr>();
            visible = false;
            var reader = Core.Process.Handle;
            if (address == IntPtr.Zero || !reader.TryReadMemory<UiElementBaseOffset>(address, out var node) ||
                (node.Self != IntPtr.Zero && node.Self != address)) return false;
            visible = UiElementBaseFuncs.IsVisibleChecker(node.Flags);
            var bytes = node.ChildrensPtr.Last.ToInt64() - node.ChildrensPtr.First.ToInt64();
            if (bytes < 0 || bytes > 5000 * IntPtr.Size || bytes % IntPtr.Size != 0) return false;
            children = reader.ReadStdVector<IntPtr>(node.ChildrensPtr);
            return children.Length == bytes / IntPtr.Size;
        }

        private static IntPtr Follow(IntPtr node, params int[] indices)
        {
            foreach (var index in indices)
            {
                if (!TryChildren(node, out var children, out _) || index >= children.Length) return IntPtr.Zero;
                node = children[index];
            }
            return node;
        }

        private static IntPtr RitualRoot(ImportantUiElements ui)
        {
            var panel = Follow(ui.Address, 80);
            return TryChildren(panel, out var children, out var visible) && visible && children.Length > 13
                ? children[13]
                : IntPtr.Zero;
        }

        public bool IsRitualVisible()
        {
            var ui = Core.States.InGameStateObject.GameUi;
            return !Core.GHSettings.EnableControllerMode &&
                TryChildren(RitualRoot(ui), out var cells, out var visible) && visible && cells.Length <= 32;
        }

        // Overlay consumers need visible tiles even if the inventory snapshot is
        // incomplete. Never feed this partial view into inventory accounting.
        public ItemResult GetVisiblePanel(ItemSource source) =>
            Get(source == ItemSource.Backpack ? ItemSource.BackpackPanel : source);

        public ItemResult GetLiveStash() => Get(ItemSource.Stash, true);

        public bool TryGetBagSize(out int columns, out int rows) =>
            TryGetBagGrid(out columns, out rows, out _);

        // One pointer per cell. Item details and UI labels can lag behind a transfer.
        public bool TryGetBackpackFull(out bool full)
        {
            full = false;
            if (!TryGetBagGrid(out int width, out int height, out var bag)) return false;
            var cells = Core.Process.Handle.ReadStdVector<IntPtr>(bag.ItemList);
            if (cells.Length != width * height) return false;
            full = Array.IndexOf(cells, IntPtr.Zero) < 0;
            return true;
        }

        private bool TryGetBagGrid(out int columns, out int rows, out InventoryStruct bag)
        {
            bag = default;
            columns = rows = 0;
            if (Core.States.GameCurrentState != GameStateTypes.InGameState) return false;
            var server = Core.States.InGameStateObject.CurrentAreaInstance.ServerDataObject;
            if (server.Address == IntPtr.Zero ||
                !server.PlayerInventories.TryGetValue(InventoryName.MainInventory1, out var address) ||
                !Core.Process.Handle.TryReadMemory<InventoryStruct>(address, out bag)) return false;
            var (x, y) = (bag.TotalBoxes.X, bag.TotalBoxes.Y);
            if (x is < 1 or > 64 || y is < 1 or > 64 ||
                bag.ItemList.Last - bag.ItemList.First != x * y * IntPtr.Size) return false;
            columns = x;
            rows = y;
            return true;
        }

        private IntPtr StashGrid(IntPtr left)
        {
            var root = Follow(left, 2, 0, 0, 0, 1, 1);
            return root != IntPtr.Zero ? root : Follow(left, 2, 0, 0, 0, 0, 1, 1);
        }

        public bool TryGetGridRect(ItemSource source, out Vector2 origin, out Vector2 size)
        {
            origin = size = default;
            if (Core.States.GameCurrentState != GameStateTypes.InGameState || Core.GHSettings.EnableControllerMode) return false;
            var ui = Core.States.InGameStateObject.GameUi;
            var root = source switch
            {
                ItemSource.Backpack when ui.RightPanel.IsVisible => BackpackGrid(ui.RightPanel.Address),
                ItemSource.Stash when ui.LeftPanel.IsVisible => StashGrid(ui.LeftPanel.Address),
                _ => IntPtr.Zero
            };
            return root != IntPtr.Zero && TryChildren(root, out _, out var shown) && shown &&
                PluginUiElementReflection.TryGetAbsoluteRect(root, out origin, out size) &&
                size.X > 0 && size.Y > 0;
        }

        private IntPtr BackpackGrid(IntPtr rightPanel)
        {
            var panel = Follow(rightPanel, 5);
            if (!TryChildren(panel, out var nodes, out var visible) || !visible) return IntPtr.Zero;
            // Prefer the known child. If indices shifted, select the largest
            // visible main grid, not a similarly shaped button.
            var known = nodes.Length > 36 ? nodes[36] : IntPtr.Zero;
            if (!TryGetBagSize(out int columns, out int rows)) return known;
            var best = known;
            float width = 0;
            foreach (var node in nodes.Prepend(known))
            {
                if (node == IntPtr.Zero ||
                    !PluginUiElementReflection.TryGetAbsoluteRect(node, DataPerformance.Enabled ? parents : null,
                        out _, out var size) || size.Y <= 0 || size.X <= width ||
                    Math.Abs(size.X / size.Y - (float)columns / rows) > 0.06f ||
                    !TryChildren(node, out _, out var shown) || !shown) continue;
                if (node == known) return known;
                best = node;
                width = size.X;
            }
            return best;
        }

        private ItemResult ReadPanel(ItemSource source, ImportantUiElements ui,
            Dictionary<IntPtr, ItemSnapshot>? inventory = null)
        {
            IntPtr root;
            switch (source)
            {
                case ItemSource.BackpackPanel:
                case ItemSource.Backpack:
                    if (!ui.RightPanel.IsVisible) return Empty(ItemReadStatus.Closed);
                    root = BackpackGrid(ui.RightPanel.Address);
                    break;
                case ItemSource.Stash:
                    if (!ui.LeftPanel.IsVisible) return Empty(ItemReadStatus.Closed);
                    root = StashGrid(ui.LeftPanel.Address);
                    break;
                case ItemSource.Merchant:
                    var parent = Follow(ui.Address, 80, 8, 1);
                    if (!TryChildren(parent, out var tabs, out var open)) return Empty(ItemReadStatus.Unavailable);
                    if (!open) return Empty(ItemReadStatus.Closed);
                    var active = tabs.FirstOrDefault(tab => TryChildren(tab, out _, out var shown) && shown);
                    root = Follow(active, 0);
                    break;
                case ItemSource.Spoils:
                    var container = ui.GenericItemContainer;
                    if (container.Address == IntPtr.Zero || !container.IsVisible) return Empty(ItemReadStatus.Closed);
                    var rewards = Follow(container.Address, 3);
                    if (!TryChildren(rewards, out var parts, out var showing) || parts.Length <= 2)
                        return Empty(ItemReadStatus.Unavailable);
                    if (!showing) return Empty(ItemReadStatus.Closed);
                    root = parts[2];
                    break;
                case ItemSource.Ritual:
                    root = RitualRoot(ui);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(source));
            }

            if (!TryChildren(root, out var cells, out var visible)) return Empty(ItemReadStatus.Unavailable);
            if (!visible) return Empty(ItemReadStatus.Closed);
            if (source == ItemSource.Ritual && cells.Length > 32) return Empty(ItemReadStatus.Unavailable);
            if (!PluginUiElementReflection.TryGetAbsoluteRect(root, DataPerformance.Enabled ? parents : null, out var origin, out var size))
                return Empty(ItemReadStatus.Unavailable);
            // Never carry displayed contents across a panel rebuild or a missed render frame.
            if (source != ItemSource.Backpack)
            {
                if (panels.TryGetValue(source, out var previous) &&
                    (previous.Root != root || context.Frame - previous.Frame > 1))
                    Invalidate(source);
                panels[source] = (root, context.Frame);
            }
            if (source == ItemSource.Stash) PrepareStash(cells, Environment.TickCount64);
            return Scan(cells, source, origin, origin + size, inventory);
        }

        // A new tab can reuse the panel root while replacing the cell array.
        private void PrepareStash(IntPtr[] cells, long now)
        {
            if (now < stashUntil && cells.AsSpan().SequenceEqual(stashCells)) return;
            stashTiles.Clear();
            stashCells = cells;
            stashUntil = now + VisibleLifetime;
        }

        // Same scrollbar geometry as LootValue. Only the content child moves with the thumb.
        private float ScrollOffset(IntPtr[] children)
        {
            if (children.Length < 3 || !TryChildren(children[2], out var parts, out var visible) ||
                !visible || parts.Length == 0 ||
                !PluginUiElementReflection.TryGetAbsoluteRect(children[1], DataPerformance.Enabled ? parents : null, out var content, out var extent) ||
                !PluginUiElementReflection.TryGetAbsoluteRect(children[2], DataPerformance.Enabled ? parents : null, out var track, out var trackSize) ||
                !PluginUiElementReflection.TryGetAbsoluteRect(parts[0], DataPerformance.Enabled ? parents : null, out var thumb, out var thumbSize) ||
                trackSize.X is < 4 or > 64 || trackSize.Y < 40 || thumbSize.X < 2 ||
                thumbSize.X > trackSize.X * 1.5f || thumbSize.Y < 8 || thumbSize.Y >= trackSize.Y ||
                extent.Y <= trackSize.Y + 1 || track.X < content.X || thumb.Y < track.Y - 2 ||
                thumb.Y + thumbSize.Y > track.Y + trackSize.Y + 2) return 0;
            var progress = Math.Clamp((thumb.Y - track.Y) / (trackSize.Y - thumbSize.Y), 0, 1);
            return progress * (extent.Y - trackSize.Y);
        }

        private ItemResult Scan(IntPtr[] cells, ItemSource source, Vector2 min, Vector2 max,
            Dictionary<IntPtr, ItemSnapshot>? inventory)
        {
            bool directOnly = source is ItemSource.Ritual or ItemSource.Spoils;
            var queue = scanQueue;
            queue.Clear();
            foreach (var cell in cells) queue.Enqueue((cell, 0));
            var visited = scanVisited;
            var seen = scanSeen;
            visited.Clear();
            seen.Clear();
            var slots = new List<ItemSlot>();
            var status = ItemReadStatus.Ready;
            while (queue.TryDequeue(out var next))
            {
                var (node, scroll) = next;
                if (node == IntPtr.Zero || !visited.Add(node)) continue;
                if (visited.Count > 5000) return new(ItemReadStatus.Partial, slots.AsReadOnly());
                if (!TryChildren(node, out var children, out var visible))
                {
                    status = ItemReadStatus.Partial;
                    continue;
                }
                if (!visible) continue;
                if (!directOnly)
                {
                    if (queue.Count + children.Length > 5000) return new(ItemReadStatus.Partial, slots.AsReadOnly());
                    var offset = ScrollOffset(children);
                    for (var i = 0; i < children.Length; i++)
                        queue.Enqueue((children[i], i == 1 ? scroll + offset : scroll));
                }
                if (!Core.Process.Handle.TryReadMemory<IntPtr>(node + TileItemOffset, out var pointer))
                {
                    status = ItemReadStatus.Partial;
                    continue;
                }
                if (pointer == IntPtr.Zero)
                {
                    if (source == ItemSource.Stash) stashTiles.Remove(node);
                    continue;
                }
                if (seen.Contains(pointer)) continue;
                ItemSnapshot? item;
                if (inventory != null)
                {
                    if (!inventory.TryGetValue(pointer, out item)) continue;
                }
                else if (source == ItemSource.Stash && stashTiles.TryGetValue(node, out var tile) &&
                         tile.Pointer == pointer)
                {
                    item = tile.Item;
                }
                else
                {
                    item = ReadItem(pointer, source);
                    if (source == ItemSource.Stash && DataPerformance.Enabled)
                        stashTiles[node] = (pointer, item);
                }
                if (item == null)
                {
                    // Ordinary UI nodes can contain unrelated bookkeeping values at the tile field.
                    if (directOnly) status = ItemReadStatus.Partial;
                    continue;
                }
                if (!PluginUiElementReflection.TryGetAbsoluteRect(node, DataPerformance.Enabled ? parents : null, out var position, out var size))
                {
                    status = ItemReadStatus.Partial;
                    continue;
                }
                position.Y -= scroll;
                var center = position + size * 0.5f;
                if (center.X < min.X || center.Y < min.Y || center.X > max.X || center.Y > max.Y) continue;
                seen.Add(pointer);
                slots.Add(new ItemSlot(item, position, size, null) { ItemPointer = pointer });
            }
            return new(status, slots.AsReadOnly());
        }
    }
}
