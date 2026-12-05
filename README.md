<p align="center">
  <img src="assets/brand_banner.png" alt="大盗扎 Dadaozha · 卡你造 · Boss 你造 · 规则你定" width="100%" />
</p>

<h1 align="center">大盗扎 Dadaozha</h1>

<p align="center">
  <b>开源自建服 · 零代码创意工坊 · 对手与种子编排台 · Mod 创作生态</b><br />
  面向《The Bazaar》Steam 官方测试服（PTR 分支）的社区开源自建服务端与客户端增强生态
</p>

<p align="center">
  <a href="https://github.com/Mybazaar-5/dadaozha/releases">下载 Release</a> ·
  <a href="#-15-项核心功能">15 项核心功能</a> ·
  <a href="#-快速开始">快速开始</a> ·
  <a href="#-招募测试玩家">加入测试 / QQ 群</a> ·
  <a href="#-免责声明">免责声明</a>
</p>

> [!IMPORTANT]
> **客户端版本要求（必看）**：本项目**必须使用 Steam 官方测试服（PTR 分支）客户端才可以正常使用，暂不支持官方正式服最新版！**
> 请先在 Steam 库右键《The Bazaar》→ **属性** → **测试版（Betas）**，将参与的测试切换至官方测试服（PTR，如 `1.0.13122-ptr`）更新完成后，再安装本补丁与运行服务端。

> 本开源仓库不含作者个人服务器地址、SSH 配置及原版受版权保护的二进制资源；客户端原版资产由你本地已安装的 Steam 正版游戏本体提供。

---

## 🎬 宣传片

> **《白龙 GPT 要统治人类，拯救世界的竟是一条吃白饭的鱼？｜开源自建服「大盗扎」》**
>
> 卡你造 · Boss 你造 · 规则你定 —— 宣传片正同步制作中，敬请期待 B 站 / YouTube 首发上线！

---

## ✨ 15 项核心功能

| # | 功能 | 亮点说明 |
|---|---|---|
| **1** | **造卡** | 内置零代码 Web 创意工坊（`/workshop`），支持检索全库原版白名单卡一键原位改数值或克隆做新卡、配置四阶升级与 13 种官方附魔 |
| **2** | **新机制** | 开放式声明式沙盒机制平台（6 大管线钩子 + 5 道安全铁闸 + 官方 Unity VFX 别名 + 原生 3D 卡面实时计数角标 `counterDisplays`） |
| **3** | **AI 造卡** | 随仓内置专属 AI Skill（`bazaar-mod-creator`）与工坊纯中文对话提示词生成器，一句话说出想法即可自动生成并校验完整 Mod |
| **4** | **换卡图** | 拖拽上传 PNG/JPEG 自动裁剪预览，客户端按 SHA-256 内容寻址热同步至 3D 物品、3D 技能、2D 详情预览与 3D 奇遇遭遇全通路 |
| **5** | **造 Boss** | 支持自定义 Boss / 野怪遭遇、独立 `EncounterPortrait` 立绘肖像、自定义血量与专属盘面阵容 |
| **6** | **造奇遇** | 支持自定义 `EventEncounter` 奇遇卡面（`customBgArtFile`）、多步事件链、选项分支与联动发卡 / Boss 战跳转 |
| **7** | **手搓对手** | 独立 Web 对手与种子编排台（`/planner`），10 格盘面手搓或克隆微调每日 PvP 对手、自定义物品数值与技能并实时看中文效果 |
| **8** | **改规则** | 游戏内 `F8` 鎏金控制中心自由调整开局金币、声望、血量、流派加权、野怪掉落、预设卡与 3 套官方/趣味预设档位 |
| **9** | **种子码 · 分享码** | 全链路确定性 8 位种子码（`RunRandom`）+ 后台按期望事件搜种器 + 同服短码（`BZ-XXXX-XXXX`）与跨服离线长码（`BZR1:...`）一键分享复刻 |
| **10** | **多模式** | 除标准 10 胜外，内置无尽爬塔、Boss Rush 10 波车轮战、跨英雄大乱斗、16 词条突变、每日固定种子挑战与构筑沙盒实验室 |
| **11** | **镜像池** | 内置高质量 Day 1–15 真人构筑 PvP 幽灵镜像池，按标准/自定义规则自动隔离，优先匹配本服真人与优质真盘 |
| **12** | **锦标赛** | 8/10 人多人锦标赛房间，双约束匹配防连遇、自定义房规、AI 机器人一键补满与观战/历史战绩回放 |
| **13** | **全中文** | 四层简体中文热更词典（`/api/localization/overlay`），实时补全官方未汉化新卡、技能、送货包裹与 UI 文案 |
| **14** | **Mod 社区** | 10 道防 Bug 铁闸 + 50 场真实战斗压测门禁、一键同步与局内热重载、`.bazaarmod.zip` 安全导入导出 |
| **15** | **一键部署** | Windows 图形启动器（`BazaarHub.exe`）单机开箱即玩，同步提供 Linux 服务端一键脚本（`deploy-linux.sh`）轻松搭建多人服 |

<details>
<summary>展开查看 V15.5 核心引擎与架构细节</summary>

- **底层官方机制深度对齐**：严格对照官方 Wiki、`50ms` 战斗时钟与沙暴节拍、同跳 DoT 顺序（`Poison → Regen → Burn`）、Patch 20.2 全量白昼遭遇天数窗与三槽权重曲线、四阶升阶与 13 种官方附魔结构化预览。
- **Mod 创作全链路标准**：附带 [docs/MOD_AUTHORING_STANDARD.md](docs/MOD_AUTHORING_STANDARD.md)、JSON Schema [docs/schemas/bazaar-mod.schema.json](docs/schemas/bazaar-mod.schema.json)、流水线 CLI [tools/mod_sdk_cli.py](tools/mod_sdk_cli.py)、公共契约库 `src/BazaarModSdk`、黄金示例包 `mods/bazaar-chronicles-sample/` 与离线兼容体检器 `tools/compat_doctor.py`。
- **客户端性能与无侵入体验**：`BazaarHub` 图形启动器支持 4 项可逆底层性能调优与一键还原官方原版；客户端插件内置 `PerfOptimizerModule` 与主大厅/导航抽屉/ESC 菜单/设置页原生深度嵌入。

</details>

---

## 🚀 快速开始

> [!WARNING]
> **再次提醒**：运行前请务必确认 Steam 中的《The Bazaar》已切换至 **官方测试服（PTR 分支）**。

### 方式一：下载 Release 整包即玩（推荐，无需编译）

前往本仓库 **[Releases](https://github.com/Mybazaar-5/dadaozha/releases)** 下载最新完整发布包：

1. **图形启动器一键玩（推荐）**：安装 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) 后双击 **`BazaarHub\BazaarHub.exe`**。程序会自动定位本机 Steam PTR 客户端、首次启动单机服时自动提取运行所需的 4 个只读原版 DLL、`GameData.db` 与多语包，并增量同步插件与 Mod 资产，一键启动本地单机或连接自建远程服。
2. **命令行单机离线玩**：解压后直接双击 **`启动本地单机版.bat`**，自动补齐原版资产、部署补丁并在本机 `127.0.0.1:8080` 拉起服务端后启动游戏，退出游戏自动保存并关服。
3. **搭建自己的云端 / 局域网多人服**：参照 [docs/DEPLOY.md](docs/DEPLOY.md) 使用发布包内的 `server-linux/`（附一键脚本 `deploy-linux.sh`）或 `server/` 部署；好友运行 `install.bat` 选 `[2]` 或在 `BazaarHub.exe` 中填入服务器地址即可联机。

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

# 编译 BazaarHub 图形启动器（Windows）
dotnet publish src/BazaarHub/BazaarHub.csproj -c Release -r win-x64 --self-contained false

# 运行全量自动化测试
$env:BAZAAR_DATA_DIR = "./dist/data"
dotnet test Bazaar.sln -c Release
```

<details>
<summary>展开查看仓库目录结构</summary>

| 目录 | 说明 |
|---|---|
| `src/BazaarCore` | 游戏核心引擎、`SpawnQuery`、光环与战斗模拟器、Mod 加载注册表与自定义规则契约 |
| `src/BazaarServer` | 自建服 HTTP/SSE/MessagePack 服务、`RunEngine` 编排、多模式、Web 工坊(`/workshop`) 与编排台(`/planner`) |
| `src/BazaarModSdk` | 客户端第三方 Mod 扩展公共契约 SDK（`BazaarModSdk.dll`） |
| `src/BazaarLauncher` | 客户端 BepInEx 注入插件（去 Steam、名字登录、原生菜单嵌入、四层汉化、性能优化与 F8 控制中心） |
| `src/BazaarHub` | Windows 独立图形化启动器与增量热更新器 |
| `src/BazaarCore.Tests` | 全量核心机制、Mod 生态、新模式与端到端回归测试套件 |
| `src/BazaarProbe` / `src/EngineSmoke` | 协议高压压测器与引擎冒烟工具 |
| `mods/bazaar-chronicles-sample` | 官方端到端示例扩展包（自定义卡牌/技能/奇遇/词条/PNG 贴图） |
| `tools/` | Mod SDK CLI、离线兼容体检器 `compat_doctor.py`、汉化热更词典 `tools/data/`、单机与部署脚本 |
| `dist/client/` | 防撞号安装器（双 DLL 部署）、单机引导脚本与客户端默认配置模板 |
| `docs/` | 部署运维指南、Mod 创作标准手册、JSON Schema 与 AI 创作 Skill |

</details>

---

## 🤝 招募测试玩家

欢迎所有热爱《The Bazaar》和卡牌构筑的玩家、Mod 作者与开发者一起测试、共创！

- **反馈 Bug / 提建议 / 贡献 PR**：请直接前往 **[GitHub Issues](https://github.com/Mybazaar-5/dadaozha/issues/new/choose)** 选择对应模板提交（反馈 Bug 时请尽量附上 `BepInEx\LogOutput.log` 与复现步骤）。
- **加入玩家交流群**：QQ 搜索群号 **`1130986925`**（「大盗扎交流群」），或使用 QQ 扫描下方二维码进群交流 Mod 创作、联机开黑与测试反馈：

<p align="center">
  <img src="assets/qq_group_qr_card.png" alt="QQ 大盗扎交流群 1130986925" width="320" />
</p>

---

## 🎨 二创致谢

- 致谢中文 AI 娘社区二创画师与整理者（包括 **ZipZipPipe** 等画师，以及开源角色设定资料库 `lmy414/ai-chan-sheets`），宣传片及衍生示例 Mod 中的 AI 娘同人美术素材严格遵循对应署名与 **CC BY-NC-SA 4.0** 非商业共享协议（相关素材协议与代码开源协议分离）。
- 感谢所有参与测试反馈、镜像数据校验、中文词典补全与 Mod 试跑的社区贡献者。

---

## ⚖️ 免责声明

「大盗扎」是由社区爱好者维护的非官方开源项目，与 Tempo Storm 及《The Bazaar》官方无任何关联，也未获其认可或赞助；游戏及相关美术、名称版权归原权利人所有，请在 Steam 购买正版。片中 DeepSeek、Claude、Gemini、Kimi、通义千问、豆包、GPT、Grok 等名称为其各自所有者的商标；AI 娘角色致敬中文社区二创（ZipZipPipe 等画师，部分素材基于 ai-chan-sheets，CC BY-NC-SA 4.0），不代表相关公司，也无任何贬低之意。本项目仅供学习交流，使用第三方插件的风险由使用者自行承担。
