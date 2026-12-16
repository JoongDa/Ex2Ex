# 插件游戏数据依赖清单

基线为本地 main 的 15696fe（已移除 RitualHelper）和 Gordin/GameHelper2 的 2ae6c4e（3.0.5）。范围为 [GameOverlay.sln](./GameOverlay.sln) 中的 17 个插件。第一阶段按源码核对调用与依赖，运行时读取次数和旧 DLL 兼容性待测。表中的扩展项均为设计需求。

## 维护边界

Gordin 继续负责上游核心和 GameOffsets。跟进上游时复用其公开模型、更新事件和缓存。本地新增能力集中在独立的核心扩展文件中，只有访问现有内部数据或接入生命周期时才需要连接上游实现。插件通过公开接口获取游戏事实。外部行情、赛季列表、价格缓存、筛选、预测、路线、绘制和提醒由插件负责。

当前基线下 GameOffsets 与上游一致。GameHelper 的差异集中在项目文件、版本说明、本地化和设置窗口。同步时保留这些本地改动，复查 [同步基线](./core-sync.json) 和上游随附插件的变更，避免重新引入已迁移的读取逻辑。

## 核心已经提供什么

| 数据 | 可复用入口 | 使用限制 |
|---|---|---|
| 游戏状态、区域、实体 | [Core.States](./GameHelper/Core.cs)、InGameStateObject、CurrentAreaInstance、MouseOverEntity | 用公开组件取值。检查属性和动画常量是否随游戏重新编号。 |
| 面板、地图、图集 | [GameUi](./GameHelper/RemoteObjects/States/InGameStateObjects/ImportantUiElements.cs) 的左右面板、GenericItemContainer、CurrencyExchangePanel、SekhemasTrialMapPanel、AtlasMaps | 面板可见不代表已能取得全部业务数据。GenericItemContainer 在手柄模式下地址为零。 |
| UI 子元素、标签 | [UiElementBase](./GameHelper/RemoteObjects/UiElement/UiElementBase.cs) 的索引器和 ReadLabelText | 子元素对象会缓存，更新子节点地址后缓存重建。标签读取仍可能访问进程。 |
| 库存和物品 | [ServerData](./GameHelper/RemoteObjects/States/InGameStateObjects/ServerData.cs)、[Inventory.Items](./GameHelper/RemoteObjects/States/InGameStateObjects/Inventory.cs)、[Item](./GameHelper/RemoteObjects/States/InGameStateObjects/Item.cs) | FlaskInventory 公开。PlayerInventories、SelectedInv、Inventory 和 Item 构造函数为内部成员。扩展应输出可用物品数据，避免插件依赖内部成员。 |
| 技能冷却 | [Actor.CooldownSkillRows 和 TryGetSkillCooldown](./GameHelper/RemoteObjects/Components/Actor.cs) | 可沿用这种由核心返回有明确含义的数据、插件决定表现的接口。 |

## 逐插件依赖

插件名链接到对应源码。优先级按共享程度和版本依赖划分。仅引用 GameOffsets 命名空间不足以证明插件直接读内存。

| 插件 | 依赖及目前的获取方式 | 核心侧处理 | 插件保留 |
|---|---|---|---|
| [LootValue](./Plugins/LootValue/LootValueCore.cs) | 使用核心物品格、地面物品、标签和通货交易数据 | 验证祭祀重开、切页、滚动和缩放 | 估价、价格排版 |
| [LootTracker](./Plugins/LootTracker/LootTrackerCore.Inventory.cs) | 使用核心背包快照和经验条位置 | 核对关窗后堆叠变化和暗金图标，读取失败时跳过统计 | 收益归因、击杀统计、会话记录 |
| [StashUtility](./Plugins/StashUtility/StashUtilityCore.cs) | 常规模式使用核心背包、仓库、商人物品和词缀 | 已移除手柄双人布局及调试探针，验证键鼠布局 | 词缀分级、筛选和高亮 |
| [PickupHelper](./Plugins/PickupHelper/PickupHelperCore.cs) | 使用 Core.ItemData.Get(ItemSource.Hovered) | 验证拾取距离、重复点击冷却和物品识别 | 拾取条件和交互 |
| [Hiveblood](./Plugins/Hiveblood/HivebloodUiScanner.cs) | 使用 Core.Hiveblood.TryScan 读取界面总量和增量数值 | 核对重复提示和分段文本，事件去重仍归插件 | 会话累计、估算、上限提醒 |
| [SekhemaHelper](./Plugins/SekhemaHelper/FloorReader.cs) | [试炼数据](./GameHelper/Plugin/Trial/TrialData.cs) 和 [楼层](./GameHelper/Plugin/Trial/SekhemaModel.cs) | 核对地图开关、房间连线、圣水、钥匙和荣誉 | 权重、路线和建议 |
| [RunecraftHelper](./Plugins/RunecraftHelper/RunecraftHelperCore.cs) | [配方](./GameHelper/Plugin/Runecraft/RunecraftData.cs)、[远征](./GameHelper/Plugin/Runecraft/RunecraftData.Expedition.cs) 和 [巨石插槽](./GameHelper/Plugin/Runecraft/RunecraftData.Station.cs) | 验证插槽、锁定奖励、滚动和远征计数 | 候选配方、外部估价和规划 |
| [Atlas2](./Plugins/Atlas2/RitualFeatures.cs) | [祭祀图集数据](./GameHelper/Plugin/Atlas/AtlasRitualData.cs) | 核对悬停预测和真实已选节点的隔离 | 奖励预测、权重和路线 |
| [Radar](./Plugins/Radar/Radar.cs) | 区域、地形、地图和实体，使用 GameStats.is_hidden_monster | 复用地图模型，隔离易变的隐藏状态 ID | 地标、路线、图标 |
| [PlayerBuffBar](./Plugins/PlayerBuffBar/PlayerBuffBarCore.cs) | Buff、图腾、技能冷却及充能球属性 | 复用冷却接口，隔离资源统计 ID | 栏目、图标和计时展示 |
| [AutoHotKeyTrigger](./Plugins/AutoHotKeyTrigger/ProfileManager/DynamicConditions/FlaskInfo.cs) | 药剂、角色状态、属性 ID 和动画条件 | 复核会编译进 DLL 的枚举及旧配置里的数字 ID | 条件表达式和动作 |
| [Autopot](./Plugins/Autopot/AutopotCore.cs) | Life、Buffs、聊天焦点和区域状态 | 沿用组件接口，检查 VitalsSnapshot 的类型兼容性 | 阈值和行为 |
| [HealthBars](./Plugins/HealthBars/HealthBars.cs) | 区域实体、生命、世界投影、面板遮挡 | 沿用公开接口 | 血条样式和显示条件 |
| [PreloadAlert](./Plugins/PreloadAlert/PreloadAlert.cs) | CurrentAreaLoadedFiles、区域及面板状态 | 沿用公开接口 | 文件匹配规则和提醒 |
| [AmanamuVoidAlert](./Plugins/AmanamuVoidAlert/AmanamuVoidAlertCore.cs) | 实体 Render、Life 和投影 | 沿用公开接口 | 目标识别和危险提醒 |
| [RitualWispAlert](./Plugins/RitualWispAlert/RitualWispAlertCore.cs) | 区域实体和 Render 位置 | 沿用公开接口，无需祭祀奖励列表 | 范围圈 |

## 下一阶段的最小范围

由 LootValue 负责祭祀奖励估价。用两个独立调用方验证核心的数据复用。

1. 核心提供奖励面板状态、当前版本的只读奖励列表和屏幕坐标。每格包含可标识的物品、数量、稀有度、所需词缀及位置。区分关闭、打开但为空、读取失败和模式不支持。
2. 同一次刷新内复用结果。切换区域、窗口重建、奖励刷新或角色切换时使旧数据失效。滚动和缩放后验证位置。无消费者时停止专用采集。
3. 先用 LootValue 验证奖励数据，再与 StashUtility 核对共享物品字段。保留原有行情来源、配置和显示逻辑。通过 `Core.ItemData.Get(ItemSource.Backpack)` 获取统一背包快照。用 Status 判断库存是否可信，用 PanelStatus 和 IsVisible 判断面板状态。GridPosition 是格子坐标，只有成功匹配可见格子时才提供 Position 和 Size。关闭背包不会清空库存。

## 第三阶段的复用范围

[GameItemData](./GameHelper/Plugin/GameItemData.cs) 按帧、区域、界面地址和控制模式隔离缓存。相同来源在同一帧复用结果，不同来源按物品地址复用物品快照。[界面扩展](./GameHelper/Plugin/GameItemData.Ui.cs) 提供经验条、地面标签和交易行。跨帧扫描成本及旧插件 DLL 兼容性仍需实机测试。

## 第四阶段的维护边界

试炼地图每次读取楼层时一并填充房间类型和原始标识，研究记录共用该结果。常规试炼、图集和远征读取复用核心进程句柄。手动荣誉诊断需要额外的进程查询权限。图集每次绘制按需取得祭祀属性、选择次数和候选节点，预测在副本上添加假设起点。RunecraftHelper 持有核心提供的 RunecraftData 实例，插件控制刷新时机，进程切换时清空相关缓存。候选奖励的规则、价格和路线仍由插件处理。

## 第六阶段的性能验证

在 Memory Read Diagnostics 窗口切换 Reuse data across frames，关闭时保留原有的同帧复用与插件刷新间隔。此开关只影响本次运行。分别记录同场景下连续 30 秒的读取尝试数、请求量、未命中量、平均耗时和分配量。切换后跳过首个采样窗口。核心读数覆盖 SafeMemoryHandle 的单值和数组读取尝试，未包含独立诊断句柄。各行包含子调用的时间与分配，不可相加。Item 统计单件解析，Backpack 等统计入口调用，Recipes 统计可见配方行。未命中包含无数据和失败。

- 验证仓库切页、滚动、商人切页、祭祀购买和关窗重开，检查高亮与物品对齐。按来源独立请求，未请求时不扫描。背包打开和仓库可见时物品详情最多复用 150 毫秒，关闭背包后按需复用 500 毫秒。仓库仍按帧核对可见节点、位置和物品指针，切换面板根节点、格子列表或物品指针时重新读取。祭祀和商人详情分别复用 200 和 250 毫秒。背包版本变化立即失效，LootTracker 每 500 毫秒的常规统计复用共享结果，基线与地图结算可刷新背包，不清空其他面板。
- 验证试炼选房、图集切换祭祀路线和配方变更。试炼房间内容和图集属性最多复用 500 毫秒，配方行最多 250 毫秒。连线、当前位置、选择状态和剩余次数继续按需读取。Hiveblood 保留插件原有扫描周期。
- Release 编译后用基于 .NET 10 或更高版本的 PowerShell 运行 [缓存测试](./scripts/Test-FrameMemo.ps1)。本测试覆盖缓存的时间和键失效规则。游戏场景和实际性能仍需实机验证。

## 每次上游更新的验收

- 对照上表确认受影响的模型和消费插件。检查新增反射、直接进程读取、固定 UI 路径及编译期游戏 ID。上游已要求部分 GameStats 和 Animation 使用者重编，详见 [3.0.2 更新记录](./CHANGELOG.md)。
- 首次迁移后保存一套插件 DLL、依赖、配置和哈希。后续只替换核心及必要依赖，核对插件哈希，验证加载、数据正确性和显示。全量编译另作源码兼容检查。
- 在相同场景下记录刷新次数、底层读取次数、耗时及缓存命中。用两个测试调用方在一次刷新内请求同一份数据，确认第二次调用不重新扫描。分别测试关窗、空列表、重开、切区和读取失败。
- 游戏机制、匹配规则或第三方行情接口发生变化时，单独评估插件功能。仅布局变化时，以旧 DLL 能继续取得含义一致的数据为通过条件。

## 公共行情模块

宿主共享加载 Plugins/MarketData。LootValue、LootTracker、RunecraftHelper 共用一份行情快照和一套设置。在任意一个插件中修改赛季、来源或刷新间隔，对三个插件同时生效。新插件启用时调用 Market.Initialize()，运行时调用 Market.Tick()。两者均可重复调用。

- Market.GetPrice(name, mods) 可结合暗金词缀查价。Market.TryGetExaltedPrice 和 Market.TryGetPriceByArtId 复用相同报价和汇率。
- 自动模式以 poe.ninja 标记的当前非硬核赛季为准，优先选择非永久赛季。只缓存赛季名称列表 12 小时。离线时沿用上次赛季，无记录时使用内置默认值。
- configs/MarketData/settings.json 记录全局选择。初次迁移依次查找 LootValue、LootTracker、RunecraftHelper 可识别的手动选择。来源和刷新间隔沿用 LootValue，缺省为 poe2scout 和 5 分钟。
- configs/MarketData/prices.json 只有当前赛季的报价。切换赛季或来源立即清空行情和图标索引，再异步加载。旧插件的历史缓存不再读取。
- poe2scout 模式用同赛季 poe.ninja 补充缺失项和图标。主来源失败时尝试另一来源。所有 poe.ninja 请求共享限流及 30 秒的响应缓存。
- 使用独立的 PowerShell 7.6+ 进程运行 scripts/Test-MarketData.ps1 验证 Release 构建。

## 实体和地面物品

Core.EntityData.Awake 仅在渲染线程首次请求时枚举当前活跃实体。Monsters 和 GroundItems 按需建立分类，同一帧内复用。列表只在当前帧有效，不能交给后台任务或保存到下一帧。怪物列表包含死亡实体，击杀统计依赖该行为。Find(id) 直接按现有字典查询，不触发分类。血量、位置、距离和实际显示条件继续由调用方实时判断。

LootValue 和 PickupHelper 对同一地面物品共用详情。跨帧复用最多 500 毫秒，检查外层实体 ID、地址、内层物品地址和组件头部。光标目标与距离每帧重新判断。相同物品原地改变堆叠数量时，数量可能延迟到缓存到期。没有任何按键门槛用于限制悬停信息。

SekhemaHelper 使用区域 ID 识别试炼入口、楼层和前厅。新增区域时用 scripts/Test-EntityData.ps1 对照 WorldAreaNames.tsv。RunecraftData 的配方行缓存仅由已定位面板的读取逻辑推进帧号，面板候选验证不改变缓存。
