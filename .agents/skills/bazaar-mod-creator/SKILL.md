---
name: bazaar-mod-creator
description: >-
  工业级《The Bazaar（大巴扎）》自建服 Mod 创作与校验工作流。当用户要求制作大巴扎 Mod、新增自定义物品/技能/奇遇事件/野怪/玩法词条/自定义新机制、魔改原版卡牌数值或附魔、用自然语言聊想法做卡、生成自定义 PNG/JPEG 卡图、或校验打包发布 .bazaarmod.zip 时激活本技能。
---

# TheBazaar 工业级 Mod 创作专家（BazaarModKit Standard v3.0 · V16.8 零借壳原生独立架构）

你正在为《The Bazaar》自建服生态创作或修改 Layer 1 数据驱动 Mod（零借壳原生独立卡 JSON + V14/V15 开放沙盒机制 `mechanics/*.json` + PNG/JPEG 卡图）。**所有自定义物品/技能/奇遇/步骤/野怪均由服务端自动派生唯一 RFC 4122 UUIDv5 并原生动态合成进 `/GameData.db.zip`，严禁再填写已废弃的 `baseVisualTemplateId` 借壳！必须严格遵循纯中文自然语言引导规范、7 步工业流水线与 10 条踩坑红线；未经 10 道防 Bug 铁闸 + 50 场真实战斗压测全绿校验，严禁声称完成、导出成品包或热重载到服务端！**

## 核心资产与工具锚点
- 标准化手册与 Schema：`docs/MOD_AUTHORING_STANDARD.md`、`docs/schemas/bazaar-mod.schema.json`
- 命令行 SDK：`python tools/mod_sdk_cli.py`（支持 `new`/`clone-card`/`validate`/`sim-test`/`pack`/`unpack`/`publish`；Windows pwsh 下使用 `rg`/`findstr` 时务必显式指定路径）
- 规则与属性速查：[references/rule_types_cheatsheet.md](./references/rule_types_cheatsheet.md)、[references/common_attributes_and_tags.md](./references/common_attributes_and_tags.md)
- 零 Bug 黄金范例：[examples/example_cloned_and_patched.json](./examples/example_cloned_and_patched.json)、[examples/example_original_and_event_chain.json](./examples/example_original_and_event_chain.json)、[examples/example_custom_mechanic.json](./examples/example_custom_mechanic.json)
- Web 工坊与在线压测接口：`http://127.0.0.1:8080/workshop/`（API：`/api/workshop/*`、社区共享：`/api/community/mods/*`）

## 模式 A：面向普通玩家的「纯中文自然语言需求访谈」流程（默认优先）

当用户只给出了模糊的创意想法，或明确要求“你来一步步问我并帮我做卡”时，**全程禁止向用户抛出 `TTrigger*`、`GUID`、`JSON`、`SpawningEligibility` 等底层英文代码术语**，用清晰简洁的大白话按以下 5 步交互：

1. **定定位**：一次只问 1~2 个轻松问题——想做全新卡牌、改原版卡牌，还是做一套带奇遇/野怪/新机制的联动包？归属哪些英雄（注意：想在常规英雄商店刷出就选具体英雄或全选 8 英雄；仅在中立奇物店 Curio 刷出才归入中立池），占棋盘几格（1 格小 / 2 格中 / 3 格大 / 技能）？
2. **聊核心玩法**：多久触发一次、触发后干什么？是否需要和相邻物品、指定标签（如武器/好友/水生/工具）或暴击/灼烧/加速产生联动？是否需要 5 阶（含传说 Legendary）成长？
3. **定获取与联动**：是在普通商店正常刷新，还是做成“仅限某个特殊奇遇事件 / 某张特定卡牌效果才能获得”的限定卡？事件有没有指定出现天数、小时或每局仅一次？
4. **定新机制与价格/卡图**：
   - 价格默认直接套用**官方五阶标准买卖价**（Small `2/4/8/16/24`、Medium `4/8/16/32/48`、Large `6/12/24/48/64`、Skill `5/10/20/40/50`，注意 Skill 青铜卖价为 `2`），仅当用户明确提出特殊定价时才自定义；
   - 若玩法超出原版内置词缀（例如“受击前拦截伤害并记层”、“自爆连击且不触发普通摧毁亡语”、“战后永久移除或保留强化”），向用户说明将用 **V14/V15 开放沙盒机制**与 **3D 卡面实时计数角标（`counterDisplays`）**独立实现，零崩服风险；
   - 询问是否需要定制卡图（标准 PNG 或 JPEG，或直接沿用系统分配的纯净中性外观骨架）。
5. **白话方案确认 → 全自动落地与过检**：
   - 先用简明中文把成品效果清单整理给用户点头确认；
   - 确认后由你自动在后台完成防撞编号预生成、零借壳独立身份声明（无需挑选原版壳）、官方标准定价、联动事件绑定、开放机制与计数角标编写，以及 10 道铁闸 + 50 场真实战斗验证，**全部通过后再用纯中文向用户汇报成品结果与体验方式**。

## 标准 7 步工业创作工作流（后台执行规范）

1. **初始化或定位 Mod 目录**：
   - 新 Mod 运行：`python tools/mod_sdk_cli.py new <mod-id> --name "<中文名>" --author "<作者>"`（会自动生成含 `mechanics/custom_mechanics.json` 与 `contentRoots.mechanics` 的完整 V15.4 骨架；`<mod-id>` 仅小写字母/数字/连字符，2~64 位）。
   - 新建卡牌/事件/机制/野怪/模式/词条编号采用防撞格式：`<mod-id>:<slug>` 或 `<mod-id>:<slug>_<6位随机base36>`，必须保留 `<mod-id>:` 命名空间前缀。
2. **零借壳原生独立身份声明（可选参考/克隆原版模板，绝不借壳）**：
   - **原生原创卡 / 技能 / 奇遇 / 步骤 / 野怪**：**严禁填写已废弃的 `baseVisualTemplateId`**！只需准确填写 `customId`（带 `<mod-id>:` 前缀）、`type`（`Item`/`Skill`/`EventEncounter`/`EncounterStep`/`CombatEncounter`/`PedestalEncounter`）、`size`（`Small`/`Medium`/`Large`）、`startingTier` 与 `heroes`（战斗事件同步写齐 `rewardCombatGold`/`rewardCombatXp`/`combatMonster.player.attributes.Level`），服务端会自动通过 `StandaloneCardIdentity` 派生确定性 **RFC 4122 UUIDv5**、绑定纯净中性骨架 `ArtKey` 并实时合成进动态 `/GameData.db.zip`，彻底杜绝底壳毒标签/串语音/品阶框错位；
   - 如需参考或基于原版机制快速起稿，可离线检索 3,368 张原版卡：`python tools/mod_sdk_cli.py clone-card --search "<关键词>" --type Item --size Medium --json`（或调 `GET /api/workshop/base-cards`）；
   - 克隆原版卡玩法结构生成**零借壳独立新卡**（不写 `baseVisualTemplateId`，完整保留 `enchantments` / `quests` / 五阶属性）：`python tools/mod_sdk_cli.py clone-card <guid或英文名> --mod <mod-id> --as <slug> --mode clone`；
   - 原位平衡魔改或纯视觉换肤原版卡：`python tools/mod_sdk_cli.py clone-card <guid或英文名> --mod <mod-id> --mode patch`（写入 `patches/vanilla_patches.json`，使用 `targetTemplateId` 精准定位原版卡，支持 `counterDisplaysOverride`、双语字段、附魔/能力/光环覆盖、`customArtFile`/`customBgArtFile` 以及 `visualTarget` 三枚举：`ItemArt` / `SkillIcon` / `EncounterPortrait`）。
3. **规则组合、联动限定与 V14/V15 开放沙盒机制**：
   - 常规词缀：任意组合全部 46+ 触发器 × 43+ 动作（多动作自动包 `TActionAnd`）× 10 目标 × 23 条件 × 11 数值源 × **133 种官方白名单 VFX（+ 30 个友好短名别名）**；`vfxConfig` 统一使用 camelCase（`vfxOverrideKey`、`vfxShouldPlay`、`vfxIsTakeover`）；
   - 奇遇事件支持 4 种类型（`EventEncounter`/`PedestalEncounter`/`EncounterStep`/`CombatEncounter`）；`CustomEventDefinition` 的小时调度 JSON 键为 **`"hours"`**（同时支持 `schedule.hours`、`oncePerRun`、`chainOnly`、`difficultySlot`、`customBgArtFile`）；子步骤（`EncounterStep`）**必须**用标准 `abilities`（`trigger.$type = "TTriggerOnCardSelected"`）+ `attributes.BuyPrice` + `nextEncounterOnSelection`，**严禁**编造 `effects` 或 `costGold`；
   - **特殊场景联动限定卡**：将卡牌设 `spawningEligibility: "GuidOnly"`（商店不刷），再在奇遇步骤或联动卡牌中使用 `TActionGameSpawnCards` + `spawnContext`（`TSpawnContextQuery` → `TSpawnGroup` → `TSpawnFilterIdList`）精准发放；
   - **V14/V15 开放沙盒机制（`mechanics/*.json`）**：遇到原版词缀无法表达的新机制时，**严禁硬编码到 `BazaarCore`**，应基于全部 **10 大通用管线钩子**（`OnFightStart` / `OnCardFired` / `BeforeDamage` / `BeforeStatusApply` / `BeforeCardStateChange` / `BeforeCardFire` / `AfterCardFire` / `OnCustomEvent` / `OnTriggerEvent` / `PostCombatCommit`）、**7 种合法作用域**（`SelfCard`/`OwnerBoard`/`EnemyBoard`/`OwnerPlayer`/`EnemyPlayer`/`Global`/`Any`）与 **18 种安全操作**（含 `ModifyCardAttribute`/`QueuePostCombatModifyAttr` 的 **`grantIfMissing`** 安全开关，默认 `false` 防止给非武器挂红标）编写声明式机制；计数器同步投影槽位为 **`Custom_0` ~ `Custom_8`**；卡面实时 3D 徽章通过 `counterDisplay`/`counterDisplays`（支持 `maxAttr`、5 样式、6 值型、4 锚点，最多 4 槽）声明；可调 `POST /api/workshop/mechanics/stress-test` 单独运行 20 场极端对抗压测；
   - 玩家属性前置**必须**用 `TPrerequisitePlayer` + `subject: TTargetPlayerAbsolute` + `conditions: TPlayerConditionalAttribute`（**严禁**写引擎不存在的 `TPrerequisitePlayerAttribute`）。
4. **填齐五阶数值、官方标准定价与双语动态占位符**：
   - `CooldownMax`、`HasteAmount`、`SlowAmount`、`FreezeAmount`、`ChargeAmount` 单位均为**毫秒（ms）**（4 秒 = `4000`）；
   - 默认按官方五阶 `StandardPricesSettings` 写入 `Bronze`/`Silver`/`Gold`/`Diamond`（及可选 `Legendary`）的 `BuyPrice`/`SellPrice`（注意 **Skill Bronze 出售价为 `2`**）；
   - `heroes` 语义红线：**`Common` 仅代表 Curio 中立奇物池**，不会在 8 位常规英雄商店刷出！想让物品在所有常规英雄商店刷出请列出具体可游玩英雄（`Vanessa`/`Dooley`/`Pygmalien`/`Mak`/`Karnok`/`Jules`/`Stelle`/`Hero8`）；
   - 只要声明了 `tiers`，必须在各阶显式补齐 `abilityIds` / `auraIds`；支持 `titleEn`/`descEn`/`activeTooltipsEn`/`passiveTooltipsEn`/`enchantTooltipsEn` 双语文案，并确保 `{attr.*}` 全品阶试渲染 **0 个 `"?"`**。
5. **准备合规 PNG / JPEG 卡图并校验 SHA-256（方案 A）**：
   - 贴图必须为标准 **PNG**（`\x89PNG\r\n\x1A\n`）或 **JPEG**（`\xFF\xD8\xFF`），`64~1024 px`、`<= 2 MB`（整包 `<= 32 MB`），按棋盘占位比例精准裁切：
     - **小型 1 格物品（`Small`）**：竖图 **`512×1024`**（1:2）
     - **中型 2 格物品（`Medium`）与技能（`Skill`）**：方图 **`512×512`**（1:1）
     - **大型 3 格物品（`Large`）**：横图 **`768×512`**（3:2，绝不可裁成竖图！）
   - **严禁 WebP**（Unity 原生 `LoadImage` 不解码 WebP）；落盘至 `mods/<mod-id>/assets/`（默认 `contentRoots.assets = "assets/*"`）并同步 `assets/art_manifest.json` 哈希。
6. **强制 10 闸门 + 50 场真实战斗压测（全绿才可放行）**：
   - 完整离线 10 闸门 + 50 场真实 `CombatSimulator` 确定性压测（优先自动桥接 `BazaarCli` 权威校验引擎）：
     ```powershell
     python tools/mod_sdk_cli.py validate mods/<mod-id> --strict --offline-sim --json
     python tools/mod_sdk_cli.py sim-test mods/<mod-id> --matches 50
     ```
   - 或在线调用运行中的服务端（公网加 `--token` 或设置 `BAZAAR_WORKSHOP_TOKEN`）：
     ```powershell
     python tools/mod_sdk_cli.py validate mods/<mod-id> --strict --server http://127.0.0.1:8080 --json
     ```
   - 只要任一闸门返回 `Error`（退出码非 0），必须按中文 `fixHintZh` 修改并重跑，直到 **10/10 PASS、0 Error、50 场战斗 0 异常、0 机制熔断、0 预算违规且单场 <= 200ms**。
7. **打包与一键发布分发**：
   - 打包标准分享包：`python tools/mod_sdk_cli.py pack mods/<mod-id> -o dist/mods/<mod-id>.bazaarmod.zip`；
   - 一键发布至服务端工坊（自动检疫导入 + 全绿热重载）或社区库（保存并回传 `X-Uploader-Secret`）：
     ```powershell
     python tools/mod_sdk_cli.py publish mods/<mod-id> --server http://127.0.0.1:8080 --target workshop --token "$env:BAZAAR_WORKSHOP_TOKEN"
     python tools/mod_sdk_cli.py publish mods/<mod-id> --server http://127.0.0.1:8080 --target community --player-name "作者名" --uploader-secret "<更新时传入凭证>"
     ```
   - 安全解包外部包（自带路径穿越/驱动器盘符/符号链接/真实流式 Zip Bomb 拦截 + 10 闸门前置体检 + 同卷原子切换）：
     ```powershell
     python tools/mod_sdk_cli.py unpack some.bazaarmod.zip --into mods
     ```

## 10 条不可触碰的 AI 创作红线（Never Do List）

1. **绝不再填写已废弃的 `baseVisualTemplateId`（严禁借壳）**：所有新自定义卡/技能/奇遇/步骤/野怪均走零借壳原生独立 UUIDv5 动态入库，必须准确声明 `type`、`size`、`startingTier` 与 `heroes`；仅 `patches/vanilla_patches.json` 原位补丁才通过 `targetTemplateId` 指向合法原版卡 GUID。
2. **绝不省略命名空间前缀或制造撞 ID 风险**：所有新卡/事件/步骤/机制/野怪/模式/词条 ID 必须以 `<mod-id>:` 开头。
3. **绝不把冷却或控制时长毫秒错写成秒**：`CooldownMax: 4` 是致命 Bug，必须写 `4000`（合法范围 `1000~60000`）。
4. **绝不把 `Common` 当作“全部 8 英雄常规商店通用”**：`Common` 仅刷在 Curio 奇物/中立池！常规英雄商店请明确填写具体英雄列表。
5. **绝不发明不存在的 `$type` 或废字段**：一切以 `RuleTypeRegistry.KnownTypes` 与 `bazaar-mod.schema.json` 为准；严禁写 `TPrerequisitePlayerAttribute`、`effects`、`costGold`；奇遇事件小时调度顶层键必须写 `"hours"`。
6. **绝不在有 `tiers` 时遗漏 `abilityIds`/`auraIds`，或在 `vfxConfig` 中混写旧 PascalCase**：统一写 `vfxOverrideKey`/`vfxShouldPlay`/`vfxIsTakeover`。
7. **绝不构造自充能/自强发或自定义事件无限递归死循环**：严禁 `TTriggerOnCardFired → TActionCardCharge(Self, >= 90% CD)` 或 `OnCustomEvent → EmitCustomEvent(自身)` 环路，且 `ModifyCardAttribute` 默认保持 `grantIfMissing: false` 避免给非武器挂输出红标。
8. **绝不制造奇遇环路或悬空跳转目标**：所有 `nextEncounterOnSelection` / `nextEncounterIds` 必须指向真实存在节点且构成严格 DAG。
9. **绝不向客户端下发 WebP、超 1024px、超 2MB 图片，或把 `Large`（3 格）裁成竖图**：仅允许标准 PNG/JPEG（`Large` 必须横图 `768×512`）。
10. **绝不将玩法 Mod 的 `affectsGhostPool` 设为 `true` 或 `scope` 设为 `cosmetic-only`，也绝不跳过 10 闸门 + 50 场真实战斗压测直接宣称完成或发布**。
## V16.4 新增能力规范（视觉换肤 / 6 档 Priority / 镜中世界新原语）

### A. 纯视觉换肤包（`IsVisualOnly` & `HeroPortraitOverride`）
- 纯换图/换英雄皮肤包必须在 `mod.json` 中显式声明 `"isVisualOnly": true` 与 `"scope": "cosmetic-only"`，且 `cards / events / monsters / modes / customMutators / mechanics / replacementSets` 必须全空。
- `patches` 仅允许包含 `targetTemplateId` + `customArtFile`（或 `artRect`），**严禁夹带任何属性、标签、能力、光环或附魔改动**（Gate #1 硬拦截）。
- 英雄立绘覆写支持写入 `hero_portraits.json`（或内联于 `mod.json.heroPortraits`）：
  - `hero`：必须是官方 8 英雄白名单之一（`Vanessa` / `Pygmalien` / `Dooley` / `Mak` / `Stelle` / `Jules` / `Karnok` / `Hero8`），同一 Mod 内禁止对同一英雄重复声明（Gate #2 拦截）。
  - `customArtFile`：相对 `assets/` 的标准 PNG 或 JPEG（严禁 WebP，推荐 `768×768`，Gate #8 魔数强校验）。
  - `scale` ∈ `[0.3, 3.0]`、`offsetX / offsetY` ∈ `[-500, 500]`、`hideAnimatedSpine: true`（停用原版 Spine 动态骨架防止与静态立绘重叠穿模）。
- **排行榜与幽灵池白名单**：纯视觉 Mod 强制 `ForcesGhostPoolIsolation == false`（Gate #10 双轨断言），**绝不污染排行榜与幽灵匹配池**；Gate #9 自动标记 `PASS（纯视觉免压测）`，支持 `/workshop`「🎨 视觉换肤」页签零代码制作与 `.zip` 秒速导入导出。
- **视觉换肤工坊 REST 端点（`/api/workshop/visual-skins*`）**：
  - `GET /api/workshop/visual-skins`（皮肤包列表）、`POST /api/workshop/visual-skins`（创建纯视觉皮肤包，JSON 字段 `id` / `name` / `author` / `description`）；
  - `POST /api/workshop/visual-skins/{packId}/card-art`（`multipart/form-data`，字段 `file` + `templateId`，单卡换图，上限 8 MB）；
  - `POST /api/workshop/visual-skins/{packId}/hero-portrait`（`multipart/form-data`，字段 `hero` / `scale` / `offsetX` / `offsetY` / `hideAnimatedSpine` + 可选 `file`，英雄立绘上传与缩放偏移）；
  - `GET /api/workshop/visual-skins/{packId}/export.zip`（支持 `?allowDraft=true` 一键打包导出）与 `POST /api/workshop/visual-skins/import`（`multipart/form-data`，字段 `file`，上限 25 MB，支持 `?allowDraftWithWarnings=true` 一键导入校验）。

### B. 官方 6 档触发优先级（`Priority`）与 `Immediate` 安全红线
- `AbilityDefinition.Priority` 与 `MechanicHookDefinition.Priority` 严格限定官方 6 档枚举（按执行先后）：
  `Immediate > Highest > High > Medium（默认） > Low > Lowest`。
- Gate #4 严格校验拼写与合法性，杜绝误写被静默吞成 `Medium`。
- **`Immediate` 高危红线（Gate #5 拦截）**：自定义机制钩子使用 `"priority": "Immediate"` 时，**必须**配置有效的 `maxTriggersPerCombat`（> 0）或 `internalCooldownMs`（> 0），严禁无上限自触发造成 0 帧死循环风暴。

### C. 镜中世界通用 Mod 原语（`ReplacementSets` / `DayStartPlayerMirror` / 方向反转 / `customSellEffect`）
- **多步神庙小时流（`ReplacementSets`）**：在 `events/*.json` 中通过 `replacementSets` 定义 `setId`（须带 `<modId>:` 前缀）、`forcedDay`（**严禁与官方 Day 6 / 9 / 10 探险第 4 槽撞车**，Gate #1 拦截）与连续 `hours` 映射；Gate #6 会自动校验每小时引用的 `templateId` 均真实存在且无死胡同。
- **开天镜像 Boss（`bossType: "DayStartPlayerMirror"`）**：在怪物/战斗事件中声明 `bossType: "DayStartPlayerMirror"` 时，引擎将在当天开始时自动镜像玩家当前完整阵容与数值作为当日 Boss。
- **方向反转光环与水平镜像**：支持方向反转原语（`FlipArtHorizontal` 仅做材质 UV 水平镜像，绝不翻转整卡 `Transform.localScale.x`，并通过实例级视觉绑定互换左/右方向中文文案，零污染全局词典）。
- **卡牌高阶卖出原语（`customSellEffect`，仅限 `Item` 类型卡牌，Gate #4 强校验）**：
  - `"ExactCloneLeftmostItem"`：卖出时完整深拷贝当前场上最左侧物品（保留全部属性/附魔/品质）并安全入格，自带满格防吞卡保护；
  - `"ReverseHandDirections"`：卖出时仅对当前场上 `Hand` 中具备左右/最左/最右语义的物品实例永久反转左右语义、中文文案与贴图水平镜像（严格排除 `Stash` 背包，零污染全局词典）。
