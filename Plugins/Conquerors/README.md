# Conquerors 征服者智能排阵

**状态：开发中 · 方案评审与核心数据验证阶段**

本目录目前只有设计文档。下一台电脑的首项任务是打开一场战前部署，核对下表 C01–C12，确认核心能否把敌军、库存、已部署部队和界面格子准确对应起来。验证通过后再建工程。

## 玩家看到什么

玩家在兵种背包旁点击一次「智能排阵」，可用部署格上显示推荐兵种的半透明图标。玩家自己拖放，插件根据实际部署更新提示。

| 操作或状态 | 界面反馈 |
|---|---|
| 查看全阵 | 推荐图标默认 60% 透明度。数量可靠时可在右下角显示建议数量 |
| 悬停背包兵种 | 高亮目标格，只画当前兵种到目标格的箭头。存在多个合法目标时先指向首个未完成位置 |
| 悬停辅助兵 | 标记受益格。范围尚未确认时只标推荐位置 |
| 放置正确 | 隐藏该格提示。若兵种正确但数量不足，保留差额提示 |
| 放错或库存不足 | 错位标红框，缺兵标橙色并显示可用替补。拖动期间等状态稳定后再判断 |
| 兵卡滚出视口 | 保留目标格图标，隐藏失效箭头。滚回后重新定位 |
| 面板关闭、进入战斗、切图或数据失效 | 清除引导并丢弃过期计算结果 |

入口可参考 [HighlightedItems](../HighlightedItems/HighlightedItemsCore.cs) 的按钮布局。交互仅提供建议和位置提示，放置由玩家完成。

## 核心与插件的分工

沿用[插件游戏数据依赖清单](../../PLUGIN_DATA_DEPENDENCIES.md)。游戏事实统一由核心公开接口提供。插件负责克制规则、配队、数量分配、缓存、设置与提示绘制。数据入口只接核心，排除截图识别、手工录入和插件自行读取游戏数据。城堡 API 提供赛季城堡归属及战况，缺少战前阵容和个人兵种库存。

建议由核心发布同一时刻的战役快照，包含战役标识、就绪状态、双方阵容、库存、格子及版本号。兵种定义按版本共享。缺失字段保留未知状态，避免把未加载误判为空库存或零战力。

## 核心审计基线

本地提交 `526dae2`，静态检查范围为 GameHelper、GameOffsets、插件清单和解决方案。下列入口已在源码中找到，征服者专用数据尚未实机核实。

| 已有入口 | 能复用的能力与边界 |
|---|---|
| [GameStates](../../GameHelper/RemoteObjects/GameStates.cs)、[InGameState](../../GameHelper/RemoteObjects/States/InGameState.cs) | 当前状态、加载、世界、区域、GameUi。MouseOverEntity 对兵卡是否有效待测 |
| [ImportantUiElements](../../GameHelper/RemoteObjects/States/InGameStateObjects/ImportantUiElements.cs) | 左右面板和通用容器。手柄模式下通用物品容器会清空，暂无专用布阵面板 |
| [UiElementBase](../../GameHelper/RemoteObjects/UiElement/UiElementBase.cs) | 可见性、位置、尺寸、缩放、标签、父子关系。需要核心进一步提供兵卡和格子的身份 |
| [ServerData](../../GameHelper/RemoteObjects/States/InGameStateObjects/ServerData.cs)、[Inventory](../../GameHelper/RemoteObjects/States/InGameStateObjects/Inventory.cs) | FlaskInventory、Items 公开，SelectedInv、PlayerInventories 为内部成员。兵种库存归属待核 |
| [AreaInstance](../../GameHelper/RemoteObjects/States/InGameStateObjects/AreaInstance.cs)、[GameStats](../../GameHelper/RemoteEnums/GameStats.cs) | AreaHash、区域属性和实体集合可用。战力修正、生产加成等枚举已存在，作用对象及生效值待核 |
| [区域事件](../../GameHelper/CoroutineEvents/RemoteEvents.cs)、[窗口事件](../../GameHelper/CoroutineEvents/GameHelperEvents.cs) | 可处理切图、窗口移动、焦点和关闭。尚未找到库存或部署专用通知 |
| [PluginManifest](../../GameHelper/Plugin/PluginManifest.cs) | Conquerors 已列为内置保留名。建项前核对目标电脑的上游版本和同名插件，按内置插件方式集成 |

## 首轮实机核对表

所有项目初始为待验证。每项记录核心公开成员、实际观察值和复现条件。核对后标记为已通过、部分可用或核心缺失。以下名称表示数据需求。

| 编号 | 核心需提供 | 现场如何验收 | 结果 |
|---|---|---|---|
| C01 | 面板可见、部署阶段、已开战、快照就绪 | 打开、关闭、重开及开战，确认阶段准确，旧数据清空 | 待验 |
| C02 | 敌方每格兵种、空位、阵营 | 同战役多次观察并重开，确认阵容是否固定 | 待验 |
| C03 | 敌方行列、数量、兵阶、分组战力 | 核对前后排方向、左右镜像、普通与老兵或精英 | 待验 |
| C04 | 我方完整可用库存、组标识及可用状态 | 滚动、筛选、换页，确认隐藏项仍在，排除被指挥官占用的部队 | 待验 |
| C05 | 各组可用数量、兵阶、单兵战力、部署上限 | 对比同名不同阶，验证能否拆分、重复部署及合并 | 待验 |
| C06 | 已部署兵种、来源组、数量、锁定和可撤回状态 | 放入、换位、撤回，核对库存是否已经包含已部署数量 | 待验 |
| C07 | 格子 ID、行列、矩形、启用状态及格子限制 | 核对空格、锁定格、前后排、格数和坐标，确认相邻规则 | 待验 |
| C08 | 背包面板及每张可见兵卡矩形、悬停和拖动状态 | 滚动、缩放、移动窗口后核对箭头起点和裁切 | 待验 |
| C09 | 稳定的兵种定义 ID 与库存组 ID | 对照同头像不同兵、同兵不同阶及升级兵，检查重新排序后的映射 | 待验 |
| C10 | 图标标识与可用展示资源 | 核对库存、敌阵、部署格的图标对应关系。缺图时显示兵名 | 待验 |
| C11 | 最低战力、敌我总战力、开战资格 | 调整数量跨过门槛，记录取整、兵阶与战力修正 | 待验 |
| C12 | 战役类型、攻城器械、强制槽位和部署限制 | 分别验证普通战与攻城战，确认特殊单位是否占格 | 待验 |

**后续核验**：基础生命、伤害、攻击类型、元素弱抗、技能目标、受益范围、条件及叠加规则。再按可用性补充攻速、射程、移动速度、招募成本和战前战后兵量。跟踪不到的数值标为未知。

## 如何计算推荐阵

1. **先判合法性。** 检查库存、兵阶、可用格、锁定位置、战力门槛及攻城器械。缺少决定合法性的字段时明确提示缺项。无可行解时指出限制。
2. **预计算兵种对位。** 77 个兵名形成 5,929 个有方向的对位组合。分别保留标签、元素、防御、免疫、控制和反克原因。数据版本变化时重建。
3. **固定敌阵只分析一次。** 用战役条件和敌方各格的兵种、阶级、数量、位置生成缓存键。相同敌阵复用每个目标的排序候选，再与当前可用库存匹配。
4. **全阵选兵。** 保留治疗、增益、破格挡和特殊联动候选，避免只按单兵伤害筛选。小候选集枚举合法组合，规模大时用束搜索和局部换位。若无可行解，逐步扩大候选集。裁剪后的最高分只代表候选范围内的结果。
5. **分配兵量。** 根据可调配总量、格子上限和战力门槛联合检查。默认追求低战损，后续可选战力优先、低补兵成本、保护精英。战损模型验证前只报告匹配理由和风险。

| 变化 | 处理 |
|---|---|
| 兵种定义或规则变更 | 重建克制矩阵及依赖它的结果 |
| 敌阵或战役条件变更 | 重建敌阵候选和推荐阵 |
| 可调配兵量、手动锁位或策略改变 | 保留敌阵分析，重新求解 |
| 按推荐拖放、撤回且总兵量不变 | 只更新完成状态，保持目标位置稳定 |
| 滚动、窗口移动、缩放 | 只更新绘制位置 |

若背包显示剩余量，可调配总量等于背包剩余量加可撤回部署量。若背包已显示总量，避免重复加算。例如 100 名皇家骑士部署 40 名后，核对背包显示 60 还是 100。推荐阵应保持稳定。求解使用快照，渲染前校验版本，防止旧结果覆盖新战役。

## 优先验证的克制与辅助互动

| 场景 | 预期与待核实点 |
|---|---|
| 象龟对轻型反野兽兵 | 敌方兼具巨型和野兽，能反克轻型。比较阿札克长矛斗士和轻型反野兽兵，检查双向风险 |
| 盾兵对弓手 | 区分远程减伤与格挡，验证邻接破格挡能否解除远程减伤。注意投掷兵的近战标签 |
| 皇家骑士对亡灵 | 分别核对对亡灵增伤、邪恶魔法免疫，避免把两项合并成通用免伤 |
| 治疗、耐力和元素强化 | 分别验证上下、左右、斜角。火雷强化只对符合条件的近战计算收益 |
| 鼓舞、振奋与虚化 | 分开测试对齐、正前方、相邻。确认同列方向、受益人数和叠加方式 |
| 后排瞄准与 Daze | 检查目标选择、免控及长弓兵标签和描述差异 |
| 吸血鬼与孤立增益 | 分别核对我方、敌方和特殊战役，比较相邻有无友军及不同部署组数 |

## 下一台电脑的验证记录

先记录游戏版本、仓库提交、核心版本、语言、分辨率、UI 缩放与输入模式。核对上游公开接口后，依次测试普通战、换位与撤回、重开、攻城战、切区。对缺失项回填核心扩展需求。当前文档不包含可加载插件、求解器或实机测试结果。

| 场景 | 核对编号 | 核心公开成员 | 预期与实测差异 | 结论与下一步 |
|---|---|---|---|---|
| 普通战首次打开 | C01–C05、C09–C11 | 待填 | 待填 | 待验 |
| 放置、撤回、滚动 | C04–C08 | 待填 | 待填 | 待验 |
| 重开、换战役、切区 | C01–C03、C09 | 待填 | 待填 | 待验 |
| 攻城及战力门槛 | C07、C11–C12 | 待填 | 待填 | 待验 |

## 资料来源

- [GGG 城堡 API 范围](https://pathofexile2.com/en/community/post/13210) · [1.0.0c 兵阶调整](https://pathofexile2.com/br/community/post/12865)
- [PoE2DB 中文兵卡](https://poe2db.tw/tw/Conquerors_of_Wraeclast_league) · [英文兵卡](https://poe2db.tw/us/Conquerors_of_Wraeclast_league) · [兵种描述](https://poe2dictionary.com/troops/) · [社区克制索引](https://poe2conquerors.com/counters/)

## 附录：77 个兵种核对索引

沿用前期 1.0.0c 资料整理的中英文兵名，按阵营归类。同名条目合并，升级后改名的兵分别列出。中文采用繁中资料原名。此表供核对名称，实际关联以核心提供的稳定 ID 为准。

### 无阵营（23）

| 中文 | English |
|---|---|
| 阿札克長矛鬥士 | Azak Spearfighter |
| 阿札克割喉者 | Azak Throatcutter |
| 阿札克重錘手 | Azak Mauler |
| 阿札克薩滿 | Azak Shaman |
| 象龜 | Elephant Tortoise |
| 四手巨獸 | Quadrilla |
| 迷失巨獸 | Lost Men Brute |
| 迷失狂熱者 | Lost Men Zealot |
| 歐席頓苦工 | Drudge Osseodon |
| 戰鼓族裔 | Wardrum Kin |
| 巫者族裔 | Shaman Kin |
| 野性族裔 | Feral Kin |
| 遭制服的巨靈 | Subdued Behemoth |
| 石像惡魔 | Gargoyle Demon |
| 刺脊死靈法師 | Spined Necromancer |
| 古靈狙擊手 | Gemling Sniper |
| 古靈持盾者 | Gemling Shieldbearer |
| 忠誠的弓箭手 | Faithful Archer |
| 正義的執斧者 | Righteous Axewielder |
| 黎明教團祭司 | Twilight Order Priest |
| 黎明教團軍官 | Twilight Order Officer |
| 黎明教團士兵 | Twilight Order Soldier |
| 狡猾活屍 | Skulking Ghoul |

### Ezomyte（16）

| 中文 | English |
|---|---|
| 艾茲麥士兵 | Ezomyte Soldier |
| 艾茲麥冠軍 | Ezomyte Champion |
| 艾茲麥神射手 | Ezomyte Sharpshooter |
| 流浪騎士 | Hedge Knight |
| 皇家騎士 | Royal Knight |
| 艾茲麥長弓兵 | Ezomyte Longbowman |
| 邪教射手 | Cultist Archer |
| 艾茲麥砍殺者 | Ezomyte Cleaver |
| 冒險者 | Adventurer |
| 鐵之大奇術師 | Iron Thaumaturgist |
| 鐵之獄火師 | Iron Pyromancer |
| 盲信六翼天使 | Seraph of Blind Devotion |
| 骷髏保衛者 | Skeleton Spriggan |
| 德魯伊保衛者 | Druidic Spriggans |
| 邪教女巫 | Cultist Witch |
| 邪教占卜師 | Cultist Soothsayer |

### Maraketh（12）

| 中文 | English |
|---|---|
| 法里登長矛女士 | Faridun Spearwoman |
| 法里登標槍士 | Faridun Javelineer |
| 法里登穿刺者 | Faridun Impaler |
| 法里登重步兵 | Faridun Heavy Infantry |
| 法里登劍士 | Faridun Swordsman |
| 法里登屠斧 | Faridun Butcher |
| 法里登行屍者 | Faridun Corpse Strider |
| 法里登折磨者 | Faridun Tormentor |
| 法里登疫源 | Faridun Plaguebringer |
| 蝮蛇部落 | Serpent Clan |
| 迷人蝮蛇 | Bewitching Serpent |
| 纏鏈龍蜥 | Chained Chimera |

### Karui（14）

| 中文 | English |
|---|---|
| 塔薩里奧拖網者 | Tasalio Trawler |
| 榮耀戰爭大師 | Honoured Warmaster |
| 叉魚者 | Spearfisher |
| 翠玉長矛女士 | Jade Spearwoman |
| 卡魯戰士 | Karui Warrior |
| 翠玉戰士 | Jade Warrior |
| 先祖號角手 | Ancestral Hornbearer |
| 先祖戰士 | Ancestral Warrior |
| 黑木爆破手 | Blackbark Demolisher |
| 先祖引導者 | Ancestral Channeler |
| 先祖嚮導 | Ancestral Guide |
| 原始魂靈 | Primal Spirit |
| 拿馬乎劫毀者 | Ngamahu Ravager |
| 拿馬乎毀滅者 | Ngamahu Devastator |

### Sanguar（12）

| 中文 | English |
|---|---|
| 幽懼之翼 | Winged Horror |
| 鮮血部眾 | Blood Horde |
| 鮮血大軍 | Blood Army |
| 桑古爾龍蜥 | Sanguar Chimera |
| 血縛弓箭手 | Bloodbound Archer |
| 詛咒黎明教團．戟兵 | Execratus Poleaxe |
| 血縛執斧者 | Bloodbound Axewielder |
| 血縛祭司 | Bloodbound Priest |
| 血縛軍官 | Bloodbound Officer |
| 血縛扈從 | Bloodbound Retinue |
| 血縛士兵 | Bloodbound Soldier |
| 飛龍蝙蝠 | Wyvern Bat |
