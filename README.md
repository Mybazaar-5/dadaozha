<p align="center">
  <img src="assets/brand_banner.png" alt="大盗扎 Dadaozha · 极致流畅 · 玩法拉满 · 自由造卡搓对手" width="100%" />
</p>

<h1 align="center">大盗扎 Dadaozha</h1>

<p align="center">
  <b>超越官服的流畅体验 · 10 大丰富玩法 · 自由造卡 / 搓对手 · 实时军师 HUD · PC & 安卓双端离线畅玩</b><br />
  面向《The Bazaar》社区的开源离线/联机增强生态（持续治理官服顽疾，已通过 2,000+ 项自动化回归验证）
</p>

<p align="center">
  <a href="https://github.com/Mybazaar-5/dadaozha/releases">下载 Release</a> ·
  <a href="#-为什么选择大盗扎">核心亮点</a> ·
  <a href="#-全维度功能一览">全维度功能</a> ·
  <a href="#-快速开始">快速开始</a> ·
  <a href="#-招募测试玩家">QQ 交流群</a> ·
  <a href="#-请作者喝杯咖啡--捐赠致谢墙">请作者喝杯咖啡</a> ·
  <a href="#-免责声明">免责声明</a>
</p>

> [!IMPORTANT]
> **PC 客户端版本要求（必看）**：PC 端**必须使用 Steam 官方测试服（PTR 分支）客户端才可以正常使用，暂不支持官方正式服最新版！**
> 请先在 Steam 库右键《The Bazaar》→ **属性** → **测试版（Betas）**，切换至官方测试服（PTR，如 `1.0.13122-ptr`）更新完成后，再双击 `BazaarHub\BazaarHub.exe` 一键开玩。
>
> **内置完整中文词典**：发布包已开箱内置官方简体中文底库 `zh-CN.bytes` 与自研四层外挂补缺词典 `custom_zh_overlay.json`（全库 100% 汉化覆盖），新机无需登录过官服也能即刻正常游玩。

> 本开源仓库不含作者个人服务器地址、SSH 配置及原版受版权保护的商业程序集；PC 端原版资产由你本地已安装的 Steam 正版游戏本体提供。

---

## 🔥 为什么选择大盗扎？（V17.4 主打体验）

- **🏛️ 「历史图鉴」巴扎++ 同级原版融合 & 全站原生质感升级（V17.4 全面重塑）**：
  - **原版暖棕皮革描金全站换肤**：PC 端 F8 控制台、局内军师 HUD、竞技场与技能总览，以及安卓端历史图鉴、局内军师与大盗扎设置页，全面接入官方暖棕皮革、金属金框与装饰分割线材质，深度融入原版游戏视觉风格；
  - **PC 纯净原版实体卡墙 + 安卓 1,718 张真卡缩略图**：PC 历史图鉴升级为「左侧全 9 英雄原画头像筛选栏 + 右侧 1:2:3 原版实体卡墙 + 点击弹出半透明通透检视舞台」（14 附魔满宽全览、缺包自动向服务端拉取）；安卓端内置 1,718 张真卡高清缩略图包与全 8 英雄原画头像，支持 1,900+ 张卡牌历代版本与 13 种附魔对比预览并一键复活经典老版本带入实战；
  - **历史卡库全库修复 + 神庙十天规则回归 + 工坊三阶段变形链**：彻底修复旅途石等历史卡任务图标与效果不符、狞猫随机加标签及历史卡升阶数值不动等问题；前 10 天神庙严格回归原版固定探索日（第 6 / 9 / 10 天），仅 10 天后（加时与无尽）触发拿票次日生效；创意工坊修复非青铜起步卡克隆报错并新增「变形 / 摧毁后变形 / 生成卡牌」可视化目标卡选择器，支持轻松制作多阶段变形链。
- **☁️ 跨端云存档自动同步 & 阿里云 OSS 在线更新（特别感谢 花瓣脱离花蕊 赞助）**：
  - **账号云存档、自动同步 & 口令传存档**：PC 启动器、安卓启动大厅与局内控制台均内置 **「☁️ 云存档」**（单次登录昵称+密码即可电脑↔手机加密同步排位、藏品与进行中对局，带最新+上一版双备份与可选 **「自动同步云存档」** 开关，遇双端进度分歧弹窗三选一绝不误覆盖）以及免登录 12 位「口令传存档」；
  - **高速在线更新**：支持在 PC 启动器与安卓启动大厅直接「检查更新」，高速差量更新或直下安装新版（持续保留夸克网盘、GitHub Release 与 QQ 群安装包渠道）。
- **🎛️ 直观模式选择、海量技能总览与 4K 高分屏适配（V17.3 体验升级）**：
  - **模式选择 3 区块平铺重构**：10 大核心玩法一眼直选、独立叠加开关与自由爽玩调节清晰分层，切换档位/词条稳稳叠加不切回标准经典；
  - **海量技能栏清晰展示**：场上最多清晰展示 40 个技能，超出部分自动收纳至局内「全部技能」总览弹窗（支持搜索、筛选与分页）；
  - **无尽后期与探险门票优化**：无尽模式第 13 天起调高高价值特殊事件与词条/附魔商店权重；三张探险门票均支持携带后次日进神庙且严格一票一次；PC 启动器全面适配 4K 与高缩放比例屏幕。
- **⚡ 极致流畅，持续根治官服与局内体验 Bug（V17.3 重点修复）**：
  - 修复八臂达维弯刀尺寸、无尽「镜中之我」倍率暴走、「幻镜复刻」战后残留、「全额退货」未生效、海克斯减冷却战外同步、空弹药充能、多重释放优先级、战中临时变形叠卡与全迷你盘面异常；
  - 大幅优化 200+ 技能超深无尽长局的战斗模拟与军师响应，消除超时卡顿，并持续治理官服顽疾。
- **🧠 实时军师 HUD + 背包物品替换预览**：
  - 局内自带 **50 场胜率曲线、野怪胜率徽标（含马克等 13 张战斗任务卡打野完成预览）、背包协同提醒、变值货币实时换算与战中倍速/0.5×慢放/暂停控制（PC/安卓全组件自由拖拽）**；
  - 打开背包悬停任意物品，即可实时模拟将它换上场或替换场上物品后的胜率与输出变化，并支持零顶档离线 **3D 竞技场** 随时抓对手练牌复盘。
- **🎲 玩法丰富度拉满（10 大模式 × 肉鸽词条 × 官方活动全还原）**：
  - 内置 **经典官方、爽玩增强、极限肉鸽、无尽爬塔（40+ 无尽专属技能）、跨职业大乱斗、每日挑战、16 肉鸽词条、93 枚独立海克斯强化（银/金/棱彩三选一）、Boss 车轮战、沙盒实验室** 10 大模式，完整还原 14 项官方开局活动与 8 英雄全皮肤藏品自由解锁。
- **🛠️ 自由造卡 + 手搓对手 + 视觉换肤工坊**：
  - Web 创意工坊（`/workshop`）支持零代码改数值、造独立新卡、配 13 种官方附魔、拖拽换 PNG 立绘与英雄换肤、造 Boss 与多步奇遇，彻底告别串图和白板，并附带 AI 造卡 Skill 一句话生成完整 Mod。
  - 独立 Web 对手与种子编排台（`/planner`）可 10 格盘面手搓/微调每日 PvP 对手、锁死每小时事件序列、导出跨服分享码与后台搜种。
- **🎛️ PC & 安卓统一清爽界面与跨端无损保档**：
  - **局外主控台（PC `BazaarHub` 与安卓启动大厅）**：统一为 `启动与换服 / Mod 与换肤（含删除与全 1,241 张闪卡开关）/ 工坊与编排 / 存档与反馈`；PC 单机存档独立保存在 `%LOCALAPPDATA%\BazaarHub\state`，支持 `.bazaarsave.zip` PC↔安卓一键互通与安卓无损降级保护。
  - **游戏内原生设置页（`设置 → 大盗扎`）**：双端统一收纳 `画面与性能 / 节奏与减负 / 预览与军师 / 藏品与显示`（含本地段位持久保存与帧率优先）；双端顶栏常驻日志反馈入口，局内 `F8`/悬浮球精简为 4 栏（`模式玩法 / 沙盒发卡 / Mod / 社交`），文案更直白好懂。
- **📱 PC & 安卓双端全覆盖，离线开箱即玩**：
  - **PC 端**：免装 .NET 的图形启动器 `BazaarHub.exe` + 常驻鎏金 F8 入口 + 清晰大字号大厅模式选择器；
  - **安卓端**：免双 App 单 APK 一体化客户端（离线单机 / 局域网开房 / 远程联机三模一体 + 应用内免权限悬浮球）。

---

## ✨ 全维度功能一览

| 维度 | 核心功能 | 亮点说明 |
|---|---|---|
| **流畅与防崩** | **双端性能深度调优** | PC `PerfOptimizer` + `BazaarHub` 4 项可逆性能调优；安卓 M1–M9 帧率防砍、URP/SMAA 降载、2K 智能等效缩放、2ms 增量 GC 与零视觉差异高频文本去重 |
| **官服 Bug 治理** | **全链路状态机与渲染自愈** | 根治安卓贴图变糊、2x 卡牌放大卡死、战中触发上下错位、升级技能商漏按钮、四卡叠罗汉、空地图/空事件、战后 Replay/Recap 失效等官服通病 |
| **丰富玩法** | **10 大模式 + 海克斯 + 无尽** | 海克斯三选一强化（银/金/棱彩）、极限肉鸽、无尽爬塔（40+ 专属无尽技能）、跨职业大乱斗、Boss 10 波车轮战、16 肉鸽突变词条、每日挑战与构筑沙盒 |
| **军师与复盘** | **实时军师 HUD & 3D 竞技场** | 50 场实时蒙特卡洛胜率与伤害/护盾/毒火曲线、野怪胜率悬浮徽标、背包提醒、离线复盘书与零顶档 3D 竞技场对战 |
| **自由造卡** | **零代码 Web 工坊 + AI 造卡** | `/workshop` 检索全库改数值/克隆做新卡、13 种附魔、PNG/JPEG 换卡图、造 Boss/奇遇与 6 大管线钩子自定义机制；内置 `bazaar-mod-creator` AI Skill |
| **自由搓对手** | **对手与种子编排台 (`/planner`)** | 10 格盘面自由手搓或克隆每日 PvP 对手、实时中文效果预览、确定性 8 位种子码、按期望事件搜种器、短码（`BZ-XXXX-XXXX`）与跨服长码（`BZR1:...`）分享 |
| **规则自由** | **F8 鎏金控制中心** | 游戏内常驻入口与 `F8` 一键呼出，自由调整开局金币、声望、血量、流派加权、野怪掉落、预设卡与 8 英雄全皮肤藏品解锁 |
| **多人与社交** | **真盘镜像池 & 锦标赛房间** | 47,000+ 真人 Day 1–15 幽灵镜像池（按规则隔离）；8/10 人锦标赛房间，双约束防连遇、自定义房规、AI 补位与观战回放 |
| **完美汉化** | **四层 100% 简体中文词典** | 开箱内置官库 `zh-CN.bytes` + 4,309+ 条外挂补缺词典 `custom_zh_overlay.json` + Mod 热更词层，全面消灭官服 PTR 留英与未汉化残余 |
| **跨端畅玩** | **PC 启动器 & 安卓一体版** | Windows `BazaarHub.exe` 免运行库解压即玩；安卓单 APK 一体大厅支持离线单机/局域网/远程三模切换，Linux 一键脚本（`deploy-linux.sh`）轻松开黑 |

<details>
<summary>展开查看 V16.0 核心引擎、双端架构与官服缺陷治理细节</summary>

- **战斗与规则核心（`BazaarCore`）**：
  - 严格对齐官方 `50ms` 战斗时钟与沙暴节拍、同跳 DoT 顺序（`Poison → Regen → Burn`）、跨阵营优先级与从左到右动态重索引调度（完整支持全息投影仪+冰片等开战变形/开战附魔/衍生卡动态联动）、999,999 全链路卡面封顶、20Hz 光环成环步进与战中/局外光环属性 Quest 自动推进（`Life Conduit` / `Idol of Decay` / `Eternal Torch` 完成即刻生效）。
  - 严格对齐 Patch 20.2 全量白昼遭遇天数窗、三槽权重曲线、134 只常规 PvE 野怪机制级隔离（自动剔除事件/远征独占怪误入日表）、14 项官方开局活动与 13 种官方附魔结构化预览。
  - 内置词典健康基线校验与跨版本白名单自动降级护栏，以及全库 31 个尺寸/标签约束商人的分级兜底机制，彻底消灭空事件与跨尺寸乱发卡。
- **客户端状态机与渲染自愈（PC `BazaarLauncher` & 安卓 Native Hook 1:1 同步）**：
  - 以 `Data.CurrentState + Data.Entities + SelectionSet` 为唯一声明式真相源，建立 **R1–R12 完整闭环**：Layer 1 队列串行与战斗首包旁路、R5–R9c 销毁查重强一致与外围锁 `try/finally` 超时自愈、R10 `LevelUp → Encounter` 补齐刷新/退出按钮、R11 根治 `HoverMove` 2x 放大粘滞与 `TweenAVFXMod` 触发基准漂移错位、**R12 根治 `SpawnCards`/`AddCardController` 并发双生叠图与对象池/异步立绘竞态**，并内置双端 **L1（0.2s 原位清脏池无感热重置）+ L2（长按无缝重进）** 一键兜底；安卓战后非播期自动收起倍速栏并解封粘滞退出锁，彻底恢复 Replay/Recap。
  - 安卓端深度流畅度引擎（`bazaar_android_smooth.hpp` + `bazaar_mobile_perf.hpp`）：拦截 `PerformanceResolutionScaler.DecreaseResolutionScale` 根治贴图变模糊、拦截 `PerformanceFrameCappingScaler.DecrementFPS` 与 `PerformanceController.Update` 根治误砍帧率、默认 `High → Medium` + URP 降载 + 2K 屏 `>=0.85` 智能等效缩放、战斗入场去 667ms 蓝光死冻、翻牌 `PreLoadVFXAssets` 改 GC 安全弱引用每 125ms 错峰预热（完整保留原版翻牌爽感）、以及战中血条/TMP 文本同值跳过与极端无限流次要浮字温和限流。
- **Mod 创作全链路与质量门禁**：
  - 附带 [docs/MOD_AUTHORING_STANDARD.md](docs/MOD_AUTHORING_STANDARD.md)、JSON Schema [docs/schemas/bazaar-mod.schema.json](docs/schemas/bazaar-mod.schema.json)、流水线 CLI [tools/mod_sdk_cli.py](tools/mod_sdk_cli.py)、公共契约库 `src/BazaarModSdk`、黄金示例包 `mods/bazaar-chronicles-sample/` 与离线兼容体检器 `tools/compat_doctor.py`。
  - 每次发版必过 **1,970+ 自动化回归单测 0 失败 0 跳过**、Debug/Release 全量 0 警告编译、`BazaarHub --self-test` 全通过、安卓双架构（`arm64-v8a` / `x86_64`）0 警告与零借壳架构 Gate + Gate A–D 静态安全门禁 0 违规。

</details>

---

## 🚀 快速开始

> [!WARNING]
> **再次提醒**：PC 端运行前请务必确认 Steam 中的《The Bazaar》已切换至 **官方测试服（PTR 分支）**。

### 方式一：下载 Release 整包即玩（推荐，无需编译）

前往本仓库 **[Releases](https://github.com/Mybazaar-5/dadaozha/releases)** 下载最新完整发布包：

1. **PC 一键图形启动器开玩（推荐）**：完整解压整包后，直接进入 `BazaarHub` 文件夹双击 **`BazaarHub\BazaarHub.exe`**（已内置完整 .NET 8 运行环境与 `zh-CN.bytes` 中文底库，**免安装任何 .NET Runtime，裸机解压即玩**）。程序会自动定位本机 Steam PTR 客户端、首次启动单机时自动提取只读 `GameData.db` 与 4 个原版 DLL，自动避让端口冲突并增量同步插件与 Mod，一键开玩。
2. **搭建局域网 / 云端多人开黑**：参照 [docs/DEPLOY.md](docs/DEPLOY.md) 使用发布包内的 `server-linux/`（附一键脚本 `deploy-linux.sh`）或 `server/` 部署；好友直接双击 **`BazaarHub\BazaarHub.exe`** 填入地址即可联机。
3. **安卓手机离线一体版**：欢迎加入下方 QQ 交流群获取最新安卓轻量化一体 APK 与基础资源包（支持离线单机 / 局域网开房 / 远程联机三模一体）。

### 方式二：从源码编译运行

1. 安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。
2. 从本地 Steam PTR 游戏目录 `<GameDir>/TheBazaar_Data/Managed/` 复制托管 DLL 至 `ext/Managed/`，将 `BepInEx 5.x` 核心库放入 `ext/bepinex/extracted/BepInEx/core/`，并准备好 `dist/data/`。
3. 编译并运行测试：

```powershell
# 编译服务端（Windows / Linux 跨平台发布同理）
dotnet build src/BazaarServer/BazaarServer.csproj -c Release

# 编译客户端 Mod SDK 与 BepInEx 插件（需将两个 DLL 同时部署到 BepInEx/plugins/）
dotnet build src/BazaarModSdk/BazaarModSdk.csproj -c Release
dotnet build src/BazaarLauncher/BazaarLauncher.csproj -c Release

# 编译 BazaarHub 图形启动器（Windows 自包含免运行库版）
dotnet publish src/BazaarHub/BazaarHub.csproj -c Release -r win-x64 --self-contained true -p:SatelliteResourceLanguages=zh-Hans

# 运行全量自动化测试
$env:BAZAAR_DATA_DIR = "./dist/data"
dotnet test Bazaar.sln -c Release
```

<details>
<summary>展开查看仓库目录结构</summary>

| 目录 | 说明 |
|---|---|
| `src/BazaarCore` | 游戏核心引擎、`SpawnQuery`、光环与战斗模拟器、Mod 加载注册表与自定义规则契约 |
| `src/BazaarServer` | HTTP/SSE/MessagePack 引擎服务、`RunEngine` 编排、10 大模式、军师分析、3D 竞技场、Web 工坊(`/workshop`) 与编排台(`/planner`) |
| `src/BazaarModSdk` | 客户端第三方 Mod 扩展公共契约 SDK（`BazaarModSdk.dll`） |
| `src/BazaarLauncher` | PC 客户端 BepInEx 注入插件（原生菜单嵌入、军师 HUD、四层汉化、性能优化、R1–R11 状态机自愈与 F8 控制中心） |
| `src/BazaarHub` | Windows 独立图形化启动器、独立保档与跨端备份、插件与 Mod 增量同步器 |
| `src/BazaarCore.Tests` | 2,000+ 项全量核心机制、Mod 生态、新模式与端到端回归测试套件 |
| `src/BazaarProbe` / `src/EngineSmoke` | 协议高压压测器与引擎冒烟工具 |
| `mods/bazaar-chronicles-sample` | 官方端到端示例扩展包（自定义卡牌/技能/奇遇/词条/PNG 贴图） |
| `tools/` | Mod SDK CLI、离线兼容体检器 `compat_doctor.py`、汉化热更词典 `tools/data/`、打包与同步脚本 |
| `dist/client/` | 客户端说明文档、热更新载荷目录（`payload/`）与默认配置模板 |
| `docs/` | 部署运维指南、Mod 创作标准手册、JSON Schema、赞助码资源与 AI 创作 Skill |

</details>

---

## 🤝 招募测试玩家

欢迎所有热爱《The Bazaar》和卡牌构筑的玩家、Mod 作者与开发者一起测试、共创！

- **反馈 Bug / 提建议 / 贡献 PR**：请直接前往 **[GitHub Issues](https://github.com/Mybazaar-5/dadaozha/issues/new/choose)** 选择对应模板提交（反馈 Bug 时请尽量附上 `BepInEx\LogOutput.log` 与复现步骤）。
- **💬 QQ 交流群：`1130986925`**（[点击链接加入群聊【大盗扎交流群】](https://qm.qq.com/q/fdzbOSoPug)），也可搜索群号或使用 QQ 扫描下方二维码进群交流 Mod 创作、安卓版体验与测试反馈：

<p align="center">
  <img src="assets/qq_group_qr_card.png" alt="QQ 大盗扎交流群 1130986925" width="320" />
</p>

---

## ☕ 请作者喝杯咖啡 & 💖 捐赠致谢墙

> 本项目永久开源免费，赞助完全自愿、无任何付费门槛，感谢请作者喝杯咖啡，支持项目长期更新与维护。

<p align="center">
  <img src="docs/assets/sponsor_qr.png" alt="请作者喝杯咖啡 · 自愿赞助支持（支付宝 / 微信）" width="640" />
</p>

### 💖 捐赠致谢墙

衷心感谢以下小伙伴请作者喝咖啡：

- **平福（捐赠五次）、Octp、知命不保、木叶的秋、Mr.WaveYerh、Mbird🈷鳥、花瓣脱离花蕊（捐赠两次 & 阿里云 OSS 赞助）、烟雨风痕，以及三位没留名字的好心人**

> 排名不分先后，赞助时欢迎备注昵称，将录入下期致谢墙。

---

## 🙏 致谢

- 感谢所有参与测试反馈、镜像数据校验、中文词典补全与 Mod 试跑的社区贡献者。

---

## ⚖️ 免责声明

「大盗扎」是由社区爱好者维护的非官方开源项目，与 Tempo Storm 及《The Bazaar》官方无任何关联，也未获其认可或赞助；游戏及相关美术、名称版权归原权利人所有，请在 Steam 购买正版。本项目仅供学习交流，使用第三方插件的风险由使用者自行承担。
