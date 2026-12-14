---
name: bazaar-batch-triage
description: >-
  《The Bazaar（大巴扎 / 大盗扎）》主仓与安卓端批量问题并行排查、五层统一收敛架构（v17.2）归口、触类旁通、查实即改与双端全链路验收标准作业手册（SOP）。当用户丢出一批 Bug/群友新反馈/优化需求或要求联动双端排查修复时自动激活。
---

# 大巴扎 / 大盗扎批量排查与双端统一收口 SOP

> 权威架构基准：[`docs/architecture/UNIFIED_CONVERGENCE_ARCHITECTURE.md`](../../../docs/architecture/UNIFIED_CONVERGENCE_ARCHITECTURE.md) 与双仓根目录 `AGENTS.md` 第三节。**即便用户只发一句极简指令（如“看一下大盗扎群友新反馈的问题与原始群消息，统一排查并彻底修复”），也必须自动按本 SOP 全流程闭环执行，无需用户点名架构文档或门禁脚本。**

## 1. 并行编排、五层中枢归口（v17.2）与滚动流水线原则（零散装补丁 + 零空等）

- **五层统一中枢前置归口（派单与动刀前必做，严禁散装点状补丁）**：
  - 任何经代码/数据实锤的真 Bug，在分配专员或落笔改代码前，**必须先明确归入五层统一收口体系（v17.2）中的哪一层**：
    1. **Layer 1 核心领域唯一化、严格反序列化与零借壳防火墙**（`CardTagContract.cs`、`AuraEngine.cs`、`PlayerStateFactory.cs` 唯一构造收口、`EnchantmentConvergenceHub.cs`、`StandaloneCardIdentity` 零借壳、`ModValidator.cs` Gate 1 未知键 & Gate 7 非空词条/非白板怪）；
    2. **Layer 2 服务端协议出口事务对账（W1–W8/W8b）与开战前光环快照**（`WireProtocolReconciler.cs`、`RunEngine.cs`、`RunState.ConfigureRerollWindow`、W8 动态 `/GameData.db.zip` + `X-GameData-ETag` 热同步）；
    3. **Layer 3 双端只读生命周期真相、视听根因清理与「补丁反噬免疫五铁律（L3-1 ～ L3-5）」**（PC `ClientLifecycleTruth.cs` 唯一真源 / `ClientVfxAudioHygiene.cs` / `NativeOptionsDadaozhaSection.cs`；Android `bazaar_mod_bridge.cpp` `BindSingletonAccessor` / `bazaar_compat_patches.hpp` / `bazaar_visual_reset.hpp` / `bazaar_mobile_perf.hpp`）；
    4. **Layer 4 机械化防回归门禁、IL2CPP 全量反射体检、18 类稳定域矩阵与行为契约单测**（`tools/compat_doctor.py --strict` 含 Stage 3 统一汉化真源 & Stage 5 `ZeroShellArchitectureGate` + **Android IL2CPP 反射查找全量静态体检引擎** + Rule A–E/H/I/J/M + `tools/layer3_parity_manifest.json` 18 类稳定域矩阵、`tools/arch_precommit_guard.py`、`scripts/build_native_hook.py`、`ArchitectureConvergenceContractTests.cs` 含 Rule F–M 与行为单测）；
    5. **Layer 5 真机视觉、日志、自愈告警即缺陷与 8 阶段全链路发布硬闭环**（`tools/runtime_smoke_gate.py --mode server-only` 接入 `verify_gate.py --full`；改 PC 原生 UI / 状态机 / VFX 必跑无焦点 `--mode pc --ui-shots` 及可选 `--lifecycle-day2` 跨天黄金剧本 + BepInEx / Android logcat & `tools/diag_ai.py` 自愈告警即缺陷红牌断言：`0 NRE / 0 PickerSelfHeal / 0 Timeout after 10s / 0 RevealCarpet / 0 hadPending=1 / 0 PvPTimeout8s / 0 LevelUpVisualController 残留 / 0 WIRE_W3_REROLL_EVENT_FILL / 0 skipped critical hooks / 0 UpperAreaInvariant & LoadBoardStatePresentation 风暴` + 服务端 `POST /api/advisor/preview -> 404 == 0` + `read_file` 人工像素审图；`bazaar-release-pipeline` 8 阶段闭环）。
  - **严禁绕开总闸门**在业务模块私自新建单卡特判、声明影子生命周期真值副本、裸写 `new PlayerState(`、回流借壳逻辑、重复挂载同一原版方法的 Harmony/Dobby 钩子、裸调 `StopAllCoroutines()`、到处手工拼装重复协议事件、或在 `Update` 帧循环里塞高频暴力轮询看门狗。若现有中枢存在尚未覆盖的通用边界缺口，应在对应中枢做通用扩充并同步补齐 `ArchitectureConvergenceContractTests.cs`。
- **细粒度按文件切权（反“整目录垄断”）**：尽量按**具体文件**而非整目录划分写权限，做到“一题一专人、谁查实谁直改”；**严禁两个并行作者同时编辑同一个文件**。只有当多个问题真正命中同一统一中枢或热点文件（如 `WireProtocolReconciler.cs`、`RunEngine.cs`、`bazaar_compat_patches.hpp`）时，才将该单文件设为单写者协调合入；其余周边独立文件（如 `OutOfCombatController.cs`、`SpawnQueryEngine.cs`、`CombatSimConverter.cs`、`RunSnapshotSerializer.cs`）按问题归属直接下放，严禁整目录锁死导致多名已完工专员空等代合。
- **执行模式选择**：
  - 用户显式使用 `/swarm` 时：按 `native_swarm` + `swarm_pane` 组建 Swarm，配置专属 `verifier`（只审查、构建与跑测，不改业务代码）与 `monitor`。
  - 未显式使用 `/swarm` 时：使用 `invoke_subagent` 并行派发独立研发子代理（派工提示词中必须写明应复用的五层中枢文件、补丁反噬五铁律与禁止点状补丁红线），由主对话统一收口与验证。
- **查实即改 + Verifier 8 秒滚动快检**：
  - 每个专员一旦用源码、反编译参考（`docs/recon/`）或实库数据（`dist/data/GameData.db`、`dist/data/ghost_pool_balanced.jsonl`）把根因实锤，**立即在对应中枢稳妥修改并补齐针对性回归/契约测试**，无需等待其他问题查完；
  - 专员每完成一项独立修复或交接热点中枢文件改动，**立即发简报并唤醒 `verifier` 执行滚动预审**：`verifier` 除核查 `git diff` 是否违反五层收口架构与补丁反噬五铁律外，在串行校验窗口直接运行 **8 秒级快检 `python tools/compat_doctor.py --strict`** 与 `--filter ArchitectureConvergenceContractTests`（编译/单测由 `verifier` 统一串行跑以防 `obj/` 锁冲突），发现死钩子、重复钩子、单端漏同步或契约违规立即打回重做；专员若名下还有其他独立工单，交接后须立刻推进剩余工单，严禁整人停摆干等。
- **协调者动态解耦与增量纠偏**：
  - 协调者须在发现多名专员 `waiting` 时主动核对 `git status` 与看板，及时释放未发生冲突的文件写权限、提前派发 `verifier` 预审；
  - 任务中途如有新现场截图/录屏补充，第一时间核对左下角/标题栏版本号水印（剥离官服对照图与旧版本未升级包）并广播全体相关专员同步纠偏。

## 2. 五层统一中枢（v17.1）与独占文件切分参考

| 专项域（优先走统一中枢） | 典型问题类型 | 权威收口中枢与独占文件范围 |
|---|---|---|
| **Layer 1 核心域、工厂与零借壳** | 标签/属性越界污染、`PlayerState` 漏局级规则、借壳回流、Mod 静默吞字段/空词条/白板怪、货架自光环 | **中枢**：`CardTagContract.cs`、`AuraEngine.cs`、`PlayerStateFactory.cs`、`StandaloneCardIdentity`、`ModValidator.cs`（Gate 1/7）<br>周边：`src/BazaarCore/Combat/*`、`TargetResolver.cs`、`TooltipFormatter.cs`、`CombatSimConverter.cs` |
| **冷却/数值常量** | CD 下限、速度/时间倍率、基础属性默认规则 | `CombatModifiers.cs`、`GameDefaults.cs`、`CardInstance.cs`（跨卡标签写入须过 `CardTagContract`） |
| **Layer 2 协议对账（W1–W8）与局外产卡** | 盘面/金币/重随费/槽位/残卡/货架光环失步、动态 `/GameData.db.zip`+`X-GameData-ETag` 同步（W8）、战后对手数值归零 | **中枢**：`WireProtocolReconciler.cs`（W1–W8）、`DynamicGameDataOverlayBuilder.cs`、`RunState.cs`（`ConfigureRerollWindow`）、`RunEngine.cs`<br>周边：`OutOfCombatController.cs`、`SpawnQueryEngine.cs`、`EncounterStepEngine.cs`、`ShopEngine.cs`、`RunSnapshotSerializer.cs` |
| **Layer 3 PC 生命周期、视听与反噬免疫** | 忙态/禁退、二段预览、地毯间距、VFX/FMOD 泄漏、Guard 永锁、无参 `FaceUp`、断协程卡锁、时序改写竞态、原生 UI 排版 | **中枢**：`ClientLifecycleTruth.cs`（禁影子副本）、`ClientLifecycleDecisionMath.cs`、`ClientVfxAudioHygiene.cs`、`NativeOptionsDadaozhaSection.cs`<br>受控钩子：`CompatAuditPatch*.cs`（单入口+安全复位 `ResetProjectileAnimatingAndUnblockImpact`）、`Modules/VanillaRuntimeHotpathPatches*.cs`、`Modules/VisualQuickResetModule.cs`、`Modules/QoLConvenienceModule.cs` |
| **Layer 3 安卓端 1:1 对称中枢** | IL2CPP 单例/反射空指针、Dobby Hook、二段预览、VFX/音频、补丁反噬五铁律（`Helpers.HasParameter`、`IsAnimating`、`EndLoop`、堆栈物化与 `StripIl2CppFrameNoise`、全 Callers/全容器清理）、顶栏/设置 UI | **中枢**：`native-hook/bazaar_mod_bridge.cpp`（`SafeInstallHook` + `BindSingletonAccessor`）、`bazaar_compat_patches.hpp`、`bazaar_visual_reset.hpp`、`bazaar_mobile_perf.hpp`（`g_mExceptionGetStackTrace` + `StripIl2CppFrameNoise`）<br>周边：`bazaar_qol_fusion.hpp`、`launcher-java/**`（`BazaarInAppOverlay` / `BazaarNativeSettingsDialog` / `BazaarModSyncBridge`）、`scripts/**` |
| **Layer 4 架构契约与兼容体检** | 统一汉化真源（Stage 3）、`ZeroShellArchitectureGate`、Android IL2CPP 全量反射体检、防反噬 Rule A–E/H/I/J/M、18 类稳定域矩阵（`layer3_parity_manifest.json`）、Rule F–M 行为单测 | `ArchitectureConvergenceContractTests.cs`、`tools/compat_doctor.py`、`tools/arch_precommit_guard.py`、`tools/layer3_parity_manifest.json` |
| **Layer 5 真机视觉、日志、自愈即缺陷与 8 阶段发布** | 离线真服 W8 冒烟、PC 无焦点 UI 审图与 `--lifecycle-day2` 跨天黄金剧本、双端日志自愈风暴即缺陷与服务端 404/W3 硬断言、`diag_ai.py` 红牌法医摘要、8 阶段发布闭环 | `tools/runtime_smoke_gate.py`、`tools/diag_ai.py`、`tools/verify_gate.py`、`.agents/skills/bazaar-release-pipeline/SKILL.md` |
| **镜像池与匹配** | Ghost 权重、防撞自身、数据库迁移、藏品白名单 | `src/BazaarServer/Storage/*`、`src/BazaarServer/Data/PvpGhostPool.cs`、`src/BazaarServer/Arena/*`、`TempoNetEndpoints.cs`、`dist/data/valid_collectible_ids.json` |
| **BazaarHub 启动器** | WinForms 下拉/菜单、性能调优页、下载与自检 | `src/BazaarHub/**`（仅 PC 端，无需改安卓） |
| **浮窗/皮肤/军师 HUD** | 顶栏常驻一键上报、皮肤解锁与懒加载、军师后端 SSE 与前端倍速/计时栏 | `CustomGameplayUI*.cs`、`NativeMenuEmbedModule.cs`、`Unlocker.cs`、`Modules/PerfOptimizerModule.cs`、`src/BazaarServer/Advisor/*`、`Modules/CombatAdvisorHudModule.cs` |

## 3. 第一性原理与触类旁通强制核查清单

### 3.1 真相源优先级、反“旧单测绿灯绑架”与两大强制自检（改代码前必检）
1. **真相源排序**：**原版反编译（`docs/recon/`）+ 全库实数据（`GameData.db` 触发器/结构全集）+ 官服实测规则 > 现行自建服代码与注释 > 既有旧单测断言**。
2. **禁止妥协式窄口补丁**：遇到旧回归测试与真实原版机制/玩家反馈冲突时，**先审旧测试前提，再动业务代码**。若旧断言固化的是早期错误假设，必须连根推翻并在同一提交内同步修正旧单测断言，严禁为保旧单测不动而加造原版不存在的“半截特例开关”（历史反例：`restrictRootEventToSourceSelfPurchase`）。
3. **先机制边界、后模板横扫**：动代码前先回答“原版顶层事件/状态边界究竟是什么？应该收口进 Layer 1–5 哪个总闸门？”，把分界线对齐原版后，再做全库/全仓横向扫描，禁止只在表象切面做“假触类旁通”。
4. **改客户端保护/清理/加速/监控钩子必逐条核对「补丁反噬五铁律（L3-1 ～ L3-5）」与核心稳定域双端矩阵**：
   - **L3-1 死人开关**：任何拦截输入的 Guard Prefix 或状态短路门卫（如 `IsNewDayTransitionActiveOrPending*`）是否具备最大阻断超时 + 连续拦截上限 + 自脱困飞行环日志，且清场是否同步复位对应追踪变量（防 `BUG-SUR7`/`B145`），且 PC 严禁在 `ClientLifecycleTruth.cs` 外声明同名影子副本（Rule H）？
   - **L3-2 能力前置 + 退避收敛**：读写 `Animator` 参数（如 `FaceUp`、`TargetState_L/R`）是否先经 `AnimatorHasBoolParam`/`AnimatorHasParamByNameSafe` + 控制器白名单？周期自愈是否带 `0→2s→6s→30s` 分级退避与熔断（防 `BUG-FMSR`）？
   - **L3-3 断协程还锁 + 加速接管早退**：是否杜绝了对 `Projectile`/`EncounterPicker`/`TransitionOut` 裸调 `StopAllCoroutines()` 而统一走安全复位函数清 `IsAnimating`/`IsProcessing`？加速开关是否同步接管 `EncounterPicker.EndLoop` 与 `CombatState` `TransitionOut.IsProcessing`（防 `BUG-FH3L`）？
   - **L3-4 堆栈物化去噪 + UI 零盲发**：异常拦截钩子是否在原版调用后节流调 `get_StackTrace()` 并经 `StripIl2CppFrameNoise` 剥离 `[0x00000] in <000...>:0` 噪音（预算 ≥ 320 字符 / ≥ 5 帧，用行为单测校验而非纯 grep 打卡）？
   - **L3-5 时序改写全 Callers 审查 + VFX 全容器穷举（v17.1 新增）**：
     - 动任何 `return false` 提前拦截或把原版异步回调改为同步派发的 Hook 前，**必须先用 `rg` 查清 `docs/recon/src` 全部调用方及其调用点后 15 行代码**，确认不存在后续状态覆写竞态（真实教训：`Projectile.Play` 同步派发完成回调后被 `AbilityVFX.Play` L101→L108 `projectileLanded = false` 覆写清零导致 B145 跨天死锁）；
     - 动任何 `*VFXController`（如 `CardVFXController`、`ItemVFXController`）清理钩子前，**必须先在原版反编译源码列齐全部粒子与容器字段**（如 `VFXAssets` + `tieredVFXAssetGroups` / `UpgradeVFXAssets`），并核对回池停粒子与关联视觉刷新（如 `BoardManager.RefreshFusion()`）。
   - **核心稳定域双端 Hook 矩阵与容器防盲清核查（`tools/layer3_parity_manifest.json` + Rule M + IL2CPP 反射体检）**：凡在 18 个高危稳定性原版类（原 12 类 + `TooltipParentComponent`/`CardTooltipController`/`CardController`/`SearchOpponentTransition`/`LevelUpVisualController`/`LevelUpState`）新增或改动 PC Hook，必须双端对称落地或在 `tools/layer3_parity_manifest.json` 显式声明非空 `android_na_reason`；全仓运行期/切局/超容路径严禁对活体追踪容器直接 `.clear()`/`.Clear()`（Rule M）；Android C++ 一切 `FindClass`/`FindMethod*`/`FindField*`/`FindProp*` 必须通过 Stage 5 IL2CPP 全量反射体检（0 显式接口名坑、0 错命名空间、0 未声明零命中死符号），否则 `compat_doctor.py --strict` 直接硬拦。
5. **改 PC 原生 UI / 布局必走无焦点截屏 + `read_file` 像素审图（严禁盲发）**：
   - 严禁在 `NativeOptionsDadaozhaSection.cs` 等原生注入界面混入 `CreateCard(` / `ColCardBg` / `SetAsLastSibling()` 或硬像素上限，必须复用原版高分自适应锚点（`FitLeftNavItemsInsideContainer`、`ReferenceLabelFontSize`）；改动落盘后必须通过 Layer 5 无焦点 `runtime_smoke_gate.py --mode pc --ui-shots` 截屏并用 `read_file` 亲眼核图确认 0 视觉缺陷。

### 3.2 分域横向扫描清单
每解决一个问题必须额外完成对应维度的横向扫描：
- **卡牌/附魔/光环**：扫描全量 `dist/data/GameData.db`（3,400+ 模板），核对全部触发器全集与同类结构一并修复，并核查负向用例（如被动 Spawn/Transform 隔离、显式 `Inherits:false`、未拥有货架卡自光环零跨卡污染、奇遇态不误覆写玩家基础属性）。
- **皮肤/藏品**：核查全英雄皮肤列表及 AssetBundle 资产，保护战内 `PortraitSwapSystem` 等特殊演出不被误伤。
- **UI/WinForms/Unity 生命周期与双端反射**：核查同类 `ContextMenuStrip`/控件 `Dispose`、显式接口反射（如 `IPortraitAssetData.UseAnimatedPortrait`）、派生类遮蔽基类生命周期（如 `ItemVFXController.OnDestroy` 遮蔽 `CardVFXController.OnDestroy`）、重入守卫、对象池残留状态、以及动态 Spine 立绘防重影。
- **跨端协议**：新增 JSON / 事件字段保持向后兼容，经 `WireProtocolReconciler` 统一出口对账并 1:1 同步 PC 与 Android 前端。

### 3.3 原版引擎与自建服高频反直觉暗坑（必查防重踩）
1. **`Tiny` 是属性而非标签**：原版 `GameData.db` 3,442 张卡中 `Tags` / `HiddenTags` 含 `"Tiny"` 的卡为 **0 张**（100% 走 `ECardAttributeType.Tiny`），跨卡标签拷贝/导出必须经 `CardTagContract.IsOfficialVisibleCardTag` 过滤。
2. **货架未拥有卡自身派生光环（W7）**：全库 **314 张物品**（如 `尖刺圆盾`、`广告牌`）靠 `TTargetCardSelf` 光环计算基础面板值；凡新增发牌或刷新路径，统一交由 `AuraEngine` + `WireProtocolReconciler` 的 W7（`ReconcileShelfEntriesAuraDiffs`）幂等对账，勿在单条指令里手写零散同步。
3. **战后回看（`ReplayState`）依赖战前快照光环**：原版 `ReplayState.OnEnter()` 会销毁战中卡牌并用 `CombatSpawnSim.Cards` 重建对手盘面；构造 `oppEntries` 前必须保证双方已跑过 `RuleScope.OutOfCombat` 光环结算，否则对手任务奖励光环（如 `丝绸围巾` `+275` 盾）与自身光环在战后查看时会归零。
4. **Android IL2CPP `Singleton<T>.Instance` 是静态字段而非属性**：原版 `Singleton.cs:5` 定义 `public static T Instance;`（APK `global-metadata.dat` 中 `property_count=0`），裸调 `FindPropGetterInHierarchy(cls, "Instance")` 恒返 `nullptr`！安卓端一切单例读取必须走 `bazaar_mod_bridge.cpp` 的 `BindSingletonAccessor` + `ReadSingletonInstance`（同样禁止裸调 `DobbyHook` 或违反 `#132` 对 `il2cpp_field_set_value` 传栈指针地址）。
5. **移动端二段点击预览真值**：原版 `CardController.MainPointerUp` 只查 `_cardState == 0` 而不查悬浮预览是否真实显示（`IsAlreadyBeingDisplayed()`）；所有触屏/点击拦截与复位必须复用双端统一的二段预览真值对账函数，防止转场吞掉首点介绍后二点直接盲买。
6. **补丁反噬与构造暗坑（v17 → v17.1）**：① `BazaarServer` 禁裸写 `new PlayerState(`，一律走 `PlayerStateFactory` 防漏灌 `MaxEnchantmentSlots` 等局级规则；② 对复用 `Projectile` 裸调 `StopAllCoroutines()` 不复位 `IsAnimating=false` 必致 10s 卡死，把 `Projectile.Play` 改为同步触发完成回调必被 `AbilityVFX.Play` L108 `projectileLanded=false` 覆写致 `hadPending=1` 与跨天死锁，对无 `FaceUp` 参数的 `Animator` 调 `GetBool` 恒返 `false` 必致无限重排；③ Android IL2CPP `Exception._stackTraceString` 为惰性字段且帧尾带 `[0x00000] in <000...>:0` 噪音，异常钩子须在原版调用后经 `get_StackTrace()` 物化并由 `StripIl2CppFrameNoise` 剥噪；④ 军师候选预览必须用正向白名单并按 `candidateType` 分域，服务端同领域读端点（如 `/PlayerRanks/me` 与 `/career` 的 `SeasonRanks`）必须共享同源构造。

## 4. 分层测试提速与双端全链路最终验收门禁（含 Layer 5 实机闭环）

- **群反馈开局预处理（只标不删）**：排查群反馈时，优先一步运行 `python tools/pull_group_feedback_digest.py --since-seq N`（或 `--recent N --no-advance`），一次性完成原始消息 100% 拉取、截图本机离线 WinRT OCR 版本号水印标注（只标不删）与 MP4 剧烈变化帧 3x3 毫秒时间戳接触表生成。
- **迭代期提速与一键收口（`tools/verify_gate.py`）**：单题/分批校验阶段，直接运行 `python tools/verify_gate.py --quick [--test-filter "..."]`（~10 秒档，自动单源同步技能镜像 + 增量编译 + 核心架构/契约/客户端真值表单测）；全部改动收尾时，用后台单任务一键运行 `python tools/verify_gate.py --full` 严格串行完成 Debug/Release 双编、`compat_doctor --strict`、全量 `dotnet test`、**离线 `runtime_smoke_gate.py --mode server-only`（W8 `/GameData.db.zip`+`ETag` 实测）** 与 Android 双架构 + `companion_runtime` 刷新，严禁多进程并发锁 `obj/` 目录。

全部修改落盘后，按顺序一次性串行执行最终验收门禁：

1. **主仓全解决方案构建（Debug & Release 均须 0 警告 0 错误）**：
   - `dotnet build Bazaar.sln -c Debug --nologo`
   - `dotnet build Bazaar.sln -c Release --nologo`
2. **五阶段双端兼容、统一汉化真源、IL2CPP 全量反射体检、18 类稳定域矩阵与防反噬静态门禁（必跑，必须 `100/100` GREEN 且退出码 `0`）**：
   - `python tools/compat_doctor.py --strict`（含 Stage 3 统一汉化真源、Stage 5 `ZeroShellArchitectureGate`、**Android IL2CPP 反射查找全量静态体检引擎**、Rule A–E/H/I/J/M、`tools/layer3_parity_manifest.json` 18 类核心稳定域差异矩阵、PC 560+ 钩子与 Android 330+ IL2CPP 符号 100% 存活）；
   - `python tools/compat_doctor.py --self-test-il2cpp-reflection`（验证显式接口名坑/错命名空间/死反射 100% 精准拦截）；
   - `python tools/arch_precommit_guard.py --self-test`（确认静态红线含 Rule M 拦截正反例 100% PASS）。
3. **全量单元测试（含 `ArchitectureConvergenceContractTests` Rule F–M 与行为单测，须 0 失败 0 跳过）**：
   - `dotnet test src/BazaarCore.Tests/BazaarCore.Tests.csproj -c Release --no-build --nologo`
4. **Layer 5 真机/实时冒烟、自愈即缺陷红牌与 UI 像素审图硬门禁**：
   - **离线真服 W8 冒烟（必跑，已内嵌 `verify_gate.py --full`）**：`python tools/runtime_smoke_gate.py --mode server-only`，核验 `/healthz`、`/GameData.db.zip` `200`/`304` `X-GameData-ETag` 协商、解压抽验 93 海克斯与内置 Mod 独立 UUIDv5、`POST /api/advisor/preview -> 404 == 0` 及 `WIRE_W3_REROLL_EVENT_FILL == 0`；
   - **PC 原生 UI / 客户端状态机 / VFX 条件硬门禁（凡改 PC UI 或状态机/VFX 必跑，严禁盲发）**：执行无焦点 `python tools/runtime_smoke_gate.py --mode pc --ui-shots <截图目录>`（凡改 Layer 3 过场/弹体/跨天/加速状态机可加挂 `--lifecycle-day2` 完整验证 Day 1 → Day 2 跨天稳态），强断言 BepInEx 增量日志 **`0 NRE / 0 PickerSelfHeal / 0 SerializationErr / 0 KeyNotFoundException / 0 Addressables_Error / 0 Timeout after 10s / 0 RevealCarpet / 0 hadPending=1 / 0 PvPTimeout8s / 0 LevelUpVisualController 残留 / 0 SafeHarmony 关键降级 / 0 WIRE_W3_REROLL_EVENT_FILL / 0 UpperAreaInvariant & LoadBoardStatePresentation 风暴`** 及服务端 **`POST /api/advisor/preview -> 404 == 0`**，并**逐张调用 `read_file` 人工像素审图**确认 0 视觉缺陷。
5. **BazaarHub 自检（若改动 `src/BazaarHub`）**：
   - 运行编译产物 `BazaarHub.exe --self-test` 确认全部 PASS。
6. **安卓端编译与静态门禁（若改动安卓仓或涉及双端客户端对称修复）**：
   - `python <ANDROID_REPO>/scripts/build_native_hook.py`（确认 `#132` 门禁、裸 `DobbyHook`、重复 Hook、`Singleton.Instance` 静态门禁均 0 违规，且 `arm64-v8a` / `x86_64` 双架构 0 错误）；
   - 使用 `javac --release 11` 针对 Android SDK `android.jar` 全量编译 `<ANDROID_REPO>/launcher-java/**/*.java`（0 错误）。
7. **安卓内嵌运行时刷新（若改动主仓 `BazaarCore`/`BazaarServer` 或 `valid_collectible_ids.json`）**：
   - 待步骤 1–3 释放 `obj/` 锁后，运行 `python <ANDROID_REPO>/scripts/build_companion_runtime.py`（若新增/更新内置样例 Mod 同步递增 `.sample_mods_stamp`），核对 `companion_server.zip` 与 `companion_data.zip` 已刷新且 `git status` 无未预期脏文件。
8. **收尾汇报**：汇总逐项根因、归入的五层统一中枢（及任何新增通用契约）、全库/双端横向排雷清单与门禁实测数据（含 PC UI/状态机实机审图结论），并按全局规范调用 `qq-notify` 发送 `--kind final` 完工简报。
