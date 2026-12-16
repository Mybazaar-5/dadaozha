---
name: bazaar-batch-triage
description: >-
  《The Bazaar（大巴扎 / 大盗扎）》主仓与安卓端批量问题并行排查、五层统一收敛架构（v17.3）归口、先复现后修复与双端全链路验收标准作业手册（SOP）。当用户丢出一批 Bug/群友新反馈/优化需求或要求联动双端排查修复时自动激活。
---

# 大巴扎 / 大盗扎批量排查与双端统一收口 SOP

> 架构红线与五层收口细则以 [`docs/architecture/UNIFIED_CONVERGENCE_ARCHITECTURE.md`](../../../docs/architecture/UNIFIED_CONVERGENCE_ARCHITECTURE.md)（v17.3）与 [`AGENTS.md`](../../../AGENTS.md) 为唯一真源，日志红牌以 [`tools/log_red_flags.json`](../../../tools/log_red_flags.json) 为唯一真源。**即便用户只发一句极简指令，也必须自动按本 SOP 全流程闭环执行。**

---

## 1. 排查与并行拆单流程

1. **群反馈开局预处理（只标不删）**：
   - 拉取群消息优先使用 `python tools/pull_group_feedback_digest.py --since-seq N`（或 `--recent N --no-advance`），离线 OCR 标注截图版本号水印、剥离旧包/官服对照图，生成 MP4 毫秒时间戳接触表；
   - 若有 `BUG-XXXX` 报障短码，优先由单人先拉取云端黑匣子并用 `python tools/diag_ai.py pull <短码>` 输出红牌法医摘要，再向全队广播根因关键帧，避免多人重复查服。
2. **前置归口（先分域、后派工）**：
   - 任何查实的真 Bug，动笔前先确定归属：
     - **服务端 / 核心** → 坚持**唯一入口**原则（`CardTagContract` / `PlayerStateFactory` / `EnchantmentConvergenceHub` / `StandaloneCardIdentity` / `ModValidator` / `WireProtocolReconciler`）；
     - **客户端（PC & 安卓）** → 坚持**尽量少碰原版**原则（不把异步改同步、不替原版强拆容器、不随手新加看门狗；复用 `ClientLifecycleTruth` / `ClientLifecycleDecisionMath` / `ClientVfxAudioHygiene` 与安卓对称实现）。
3. **细粒度零冲突拆单**：
   - 按**具体文件**而非整目录划写权限，严禁两作者并发改同一文件；仅对多方必改的极少数热点枢纽（如 `RunEngine.cs`）设单写者。
   - 用户显式调用 `/swarm` 时用 Swarm 并行（配唯一串行编测 `verifier` + `monitor`）；否则用 `invoke_subagent` 并行。
4. **查实即改 + 滚动快检**：
   - 每个 Bug **必须先写能复现它的行为单测或剧本（修前红、修后绿）**，定位清楚即稳妥落盘，不要全员干等；
   - 迭代期只跑定向单测或 `python tools/verify_gate.py --quick --test-filter "..."`（~10s），严禁每落一题就反复全编全测；`verifier` 滚动做 `git diff` 预审与 `python tools/compat_doctor.py --strict`（~8s）拦截越界改写、死符号、单端漏同步与新增看门狗。

---

## 2. 独占文件切分参考

| 专项域 | 典型问题 | 主要独占文件范围 |
|---|---|---|
| **Core 战斗与海克斯** | 战斗触发/CD/弹药/多重释放/冻结/海克斯/汉化真源 | `src/BazaarCore/Combat/*`、`AbilityExecutor.cs`、`CardInstance.cs`、`tools/build_zh_overlay.py`、`tools/data/custom_zh_overlay.json` |
| **Server Run 枢纽** | `RunEngine` 主流程、奇遇步骤、开战转换、云存档端点 | `RunEngine.cs`（单写者）、`EncounterStepEngine.cs`、`CombatSimConverter.cs` |
| **Server 商店/协议/军师** | 商店权重、战利品、卖价、无尽、W1–W8b、附魔中枢、军师 | `ShopEngine.cs`、`RunState.cs`、`RunSnapshotSerializer.cs`、`PlayerStateFactory.cs`、`EnchantmentConvergenceHub.cs`、`WireProtocolReconciler.cs`、`AdvisorService.cs` |
| **PC 客户端运行时** | 生命周期、VFX/音频、预览、GameDriver 诊断探针 | `CompatAuditPatch*.cs`、`Core/ClientLifecycle*.cs`、`Core/ClientVfxAudioHygiene.cs`、`Modules/VanillaRuntimeHotpathPatches*.cs`、`GameDriver.cs` |
| **PC 客户端 UI / 模式** | 模式选择、技能栏溢出、原生设置页、浮窗、汉化覆盖 | `GameModeCatalog.cs`、`CustomGameplayUI*.cs`、`Modules/NativeOptionsDadaozhaSection.cs`、`Modules/NativeMenuEmbedModule.cs`、`Modules/LocalizationOverlayModule.cs`、`Core/ModContentSyncClient.cs` |
| **PC 启动器 Hub** | 4K DPI 适配、云存档客户端同步与冲突保护 | `src/BazaarHub/**`（仅 PC 端） |
| **Android 兄弟仓** | Native Hook、IL2CPP 反射、Java 浮窗/设置/云存档、伴生运行时 | `.-android\**` |
| **架构工具与门禁** | 体检、红牌真源、共享真值用例、契约测试、文档 | `tools/compat_doctor.py`、`tools/runtime_smoke_gate.py`、`tools/diag_ai.py`、`tools/verify_gate.py`、`tools/log_red_flags.json`、`tools/shared_lifecycle_truth_cases.json`、`tools/layer3_parity_manifest.json`、`ArchitectureConvergenceContractTests.cs`、`ClientLifecycleDecisionMathTests.cs` |

---

## 3. 动笔前五问自检（防反噬与触类旁通）

1. **原版顶层边界是什么？** 先查 `docs/recon/` 与 `dist/data/GameData.db` 实数据再写代码；旧单测前提若违背原版，果断推翻并同步改旧单测，绝不打窄口妥协开关。
2. **有没有先红后绿的复现用例？** 没有可重现的行为单测或剧本，不得宣称修好。
3. **是不是又在加看门狗？** 严禁为掩盖上游 Bug 随手加看门狗、超时强清或强拆原版节点；若触及 18 类核心稳定域或修改客户端钩子，须核对 `tools/layer3_parity_manifest.json` 并保证双端对称。
4. **全库同类问题扫干净了吗？** 修单卡/单野怪/单事件时顺手扫全 `GameData.db` 同类结构（如带实例属性野怪、全部门票、全部附魔事件）一次根治。
5. **双端与运行时同步了吗？** 涉及客户端/UI/协议/数据的改动必须 1:1 对齐安卓端；新增或移除内置 Mod 须同步 `build_companion_runtime.py` 白名单并递增 `.sample_mods_stamp`。

---

## 4. 终态全链路串行验收门禁

全部修改收口后，由唯一编测人一次性串行执行：

1. **双配置全量编译**：`dotnet build Bazaar.sln -c Debug --nologo` 与 `Release`（0 错误）。
2. **离线五阶段体检（必须 `100/100 GREEN`）**：
   - `python tools/compat_doctor.py --strict`
   - `python tools/compat_doctor.py --self-test-il2cpp-reflection`
   - `python tools/arch_precommit_guard.py --self-test`
   - `python tools/runtime_smoke_gate.py --self-test`
3. **全量单元测试**：`dotnet test src/BazaarCore.Tests/BazaarCore.Tests.csproj -c Release --no-build --nologo`（0 失败 0 跳过）。
4. **BazaarHub 自检（若改动 Hub）**：运行编译产物 `BazaarHub.exe --self-test`。
5. **Android 编译与伴生运行时（若改动安卓或 Core/Server/Data）**：
   - `python .-android\scripts\build_native_hook.py`（双 ABI 0 错误 + 静态门禁 0 违规）
   - `javac --release 11` 编译 `launcher-java/**/*.java`（0 错误）
   - `python .-android\scripts\build_companion_runtime.py`
6. **Layer 5 真机行为与像素审图硬闭环**：
   - 离线真服：`python tools/runtime_smoke_gate.py --mode server-only`（已内嵌 `verify_gate.py --full`，注意未跑真机客户端时战报会诚实标注 **`[客户端未验证]`**）；
   - **凡改 PC UI / 客户端状态机 / VFX 必跑无焦点**：
     ```powershell
     python tools/runtime_smoke_gate.py --mode pc --ui-shots <截图目录> --lifecycle-day2
     ```
     强断言：`/diag/hooks` 0 非法新增重复挂点、`/diag/self-heal` **内存飞行环 0 新增自愈**、`tools/log_red_flags.json` 0 红牌、`POST /api/advisor/preview -> 404 == 0`、`WIRE_W3/W8B == 0`，并对落盘截图逐张调用 `read_file` 人工像素审图。
7. **收尾汇报**：汇总逐项根因、新增行为单测、双端同步项与门禁实测（注明是否已跑真机客户端），主对话按全局规范发 `qq-notify --kind final` 完工简报（Swarm Worker 禁私发 QQ）。
