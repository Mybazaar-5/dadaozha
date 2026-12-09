---
name: bazaar-batch-triage
description: >-
  《The Bazaar（大巴扎）》主仓（.）与安卓端（.-android）批量问题并行排查、触类旁通、查实即改与双端全链路验收标准作业手册（SOP）。当用户丢出一批 Bug/优化需求或要求联动双端排查修复时自动激活。
---

# 大巴扎批量排查与双端同步 SOP

## 1. 并行编排原则（零文件冲突优先）

- **拆单粒度**：尽量按独立模块与文件边界做到“一题一专人”；**严禁两个并行作者同时编辑同一个文件**。若两题天然共享同一核心文件（如同一 HUD 模块或同一事件引擎），合并给同一专人或在看板/协调层明确先后交接顺序。
- **执行模式选择**：
  - 用户显式使用 `/swarm` 时：按 `native_swarm` + `swarm_pane` 组建 Swarm，配置专属 `verifier`（只审查、构建与跑测，不改业务代码）与 `monitor`。
  - 未显式使用 `/swarm` 时：使用 `invoke_subagent` 并行派发独立研发子代理（同样遵守严格文件所有权切分），由主对话统一收口与验证。
- **节奏要求**：每个专员一旦用源码、反编译参考（`docs/recon/`）或实库数据（`dist/data/GameData.db`、`dist/data/ghost_pool_balanced.jsonl`）把根因实锤，**立即稳妥修改并补齐针对性回归测试**，无需等待其他问题查完。

## 2. 推荐模块与独占文件切分参考

| 专项域 | 典型问题类型 | 独占文件范围 |
|---|---|---|
| 战斗核心与光环 | 战斗属性同步、暴击/爆伤、光环/目标过滤、伤害/护盾计算 | `src/BazaarCore/Combat/*`（除并发协商的 `CombatModifiers.cs`）、`AuraEngine.cs`、`TargetResolver.cs`、`TooltipFormatter.cs`、`CombatSimConverter.cs` |
| 冷却/数值常量 | CD 下限、速度/时间倍率、基础属性默认规则 | `CombatModifiers.cs`、`GameDefaults.cs`、`CardInstance.cs`（改共享方法前先协调） |
| 局外事件与产卡 | 升级、转化、附魔继承、战后触发、商店与战利品 | `OutOfCombatController.cs`、`SpawnQueryEngine.cs`、`RunEngine.cs`、`EncounterStepEngine.cs`、`ShopEngine.cs`、`RunState.cs`、`RunSnapshotSerializer.cs` |
| 镜像池与匹配 | Ghost 权重、防撞自身、数据库迁移、藏品白名单 | `src/BazaarServer/Storage/*`、`src/BazaarServer/Data/PvpGhostPool.cs`、`src/BazaarServer/Arena/*`、`TempoNetEndpoints.cs`、`dist/data/valid_collectible_ids.json` |
| BazaarHub 启动器 | WinForms 下拉/菜单、性能调优页、下载与自检 | `src/BazaarHub/**`（仅 PC 端，无需改安卓） |
| 浮窗与交互 UI | 盗扎侧边/圆形浮窗、面板布局、配置持久化 | `src/BazaarLauncher/CustomGameplayUI*.cs`、`NativeMenuEmbedModule.cs`、`NativeUguiFactory.cs` |
| 皮肤与藏品解锁 | 异常皮肤/缩放、全解锁过滤、懒加载资源 | `src/BazaarLauncher/Unlocker.cs`、`Modules/PerfOptimizerModule.cs`、`Modules/CustomContentVisualModule.cs` |
| 客户端渲染与选卡 | 选卡隐身、头像/卡槽错位、战中文本显示补丁 | `src/BazaarLauncher/CompatAuditPatch*.cs`、`Modules/VanillaRuntimeHotpathPatches*.cs`、`CombatPatch.cs` |
| 军师后端规则 | 背包提醒、变值货币、LKI 筛选、SSE 指纹 | `src/BazaarServer/Advisor/*` |
| 军师前端 HUD | 长按查敌防崩、Tooltip 注入、战中计时/倍速/暂停栏 | `src/BazaarLauncher/Modules/CombatAdvisorHudModule.cs`、`QoLConvenienceModule.cs`、`VectorCurveGraphic.cs`、`CardMechanismBadgeView.cs` |
| 安卓端同步适配 | Native Hook、Java 浮窗/HUD、控制台网页、内嵌运行时 | `.-android/**` |

## 3. 触类旁通强制核查清单

每解决一个问题必须额外完成对应维度的横向扫描：
- **卡牌/附魔/光环**：扫描全量 `dist/data/GameData.db`（3,400+ 模板），找出所有具备同构条件的卡牌一并修复，并核查负向用例（如显式 `Inherits:false`、被动卡不污染）。
- **皮肤/藏品**：核查全英雄皮肤列表及 AssetBundle 资产，保护战内 `PortraitSwapSystem` 等特殊演出不被误伤。
- **UI/WinForms/Unity 生命周期**：核查同类 `ContextMenuStrip`/控件 `Dispose`、显式接口反射（如 `IPortraitAssetData.UseAnimatedPortrait`）、重入守卫、对象池残留状态、以及动态 Spine 立绘防重影。
- **跨端协议**：新增 JSON 字段保持向后兼容，冻结契约后同步给 PC 与 Android 前端。

## 4. 双端全链路最终验收门禁

所有修改落盘后，按顺序执行（避免多进程并发锁 `obj/` 目录）：

1. **主仓全解决方案构建（Debug & Release 均须 0 警告 0 错误）**：
   - `dotnet build ./Bazaar.sln -c Debug --nologo`
   - `dotnet build ./Bazaar.sln -c Release --nologo`
2. **全量单元测试（0 失败 0 跳过）**：
   - `dotnet test ./src\BazaarCore.Tests\BazaarCore.Tests.csproj -c Release --no-build --nologo`
3. **BazaarHub 自检（若改动 `src/BazaarHub`）**：
   - 运行编译产物 `BazaarHub.exe --self-test` 确认全部 PASS。
4. **PC 反射与补丁体检（若改动 `src/BazaarLauncher`）**：
   - `python ./tools\compat_doctor.py`（确认新增补丁 0 死补丁、0 多重载、0 DTO 漂移、0 缺失反射字段）。
5. **安卓端编译与静态门禁（若改动 `.-android`）**：
   - `python .-android\scripts\build_native_hook.py`（确认 `#132` 门禁 0 违规且 `arm64-v8a` / `x86_64` 双架构 0 错误）；
   - 使用 `javac --release 11` 针对 Android SDK `android.jar` 全量编译 `.-android\launcher-java/**/*.java`（0 错误）。
6. **安卓内嵌运行时刷新（若改动主仓 `BazaarCore`/`BazaarServer` 或 `valid_collectible_ids.json`）**：
   - 待步骤 1–2 释放 `obj/` 锁后，运行 `python .-android\scripts\build_companion_runtime.py`，核对 `build/_companion_runtime/stage/assets/companion_server.zip` 与 `companion_data.zip` 已刷新且 `git status` 无未预期脏文件。
7. **收尾汇报**：汇总逐项根因、触类旁通清单、修改文件与验证数据，并按全局规范调用 `qq-notify` 发送 `--kind final` 完工简报。
