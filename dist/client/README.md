# 《The Bazaar》双模自建服客户端（云端服 + 本地单机离线版 · BazaarHub 图形启动器）

> [!IMPORTANT]
> **客户端版本要求（必看）**：本版（**V18.4**）已全面适配 **官方正式服 21.1 最新版**，并内置 **独立分轨客户端**！  
> 首次打开 `BazaarHub\BazaarHub.exe` 后，推荐直接点击 **「一键创建独立客户端」**（从本机 Steam 官方正式服克隆到启动器同级 `GameClient` 目录并剥离 Steam 绑定），或直接导入离线基础资源包，彻底告别 Steam 自动更新覆盖干扰；后续官方大版本更新时，在启动器内点一下 **「增量同步官方更新」** 即可可控升级，且保留全部配置与存档。

## 快速开始：2 步直接开玩（统一使用 `BazaarHub` 图形启动器）

1. **完整解压到任意文件夹**：把本压缩包完整解压到任意目录（支持中文路径与空格，请勿只拖出单个文件运行）。
2. **进入 `BazaarHub` 文件夹，直接双击 `BazaarHub\BazaarHub.exe`**：
   - **免装运行库**：`BazaarHub.exe` 与本地单机服务端均已内置完整 .NET 8 运行环境，Windows 解压即开；
   - **全盘自动寻路与独立分轨**：自动扫描全盘与 Steam 游戏库定位《The Bazaar》，支持一键创建脱离 Steam 自动更新的独立客户端（`GameClient`），也可直接导入离线基础包免装 Steam，首次启动本地单机服时自动提取原版数据与多语包；
   - **端口防冲突与防残留**：自动检测本机 `8080` 端口占用（冲突时自动避让空闲端口），托管进程随退出自动优雅保存并关闭；
   - **增量热更新**：启动前自动同步最新 `BazaarLauncher.dll`、`BazaarModSdk.dll`、服务端中文热更词典（`custom_zh_overlay.json`）及 Mod 贴图；
   - **一站式切换与优化**：界面内一键切换「云端自有服 / 本地单机离线版 / 自定义远程服」、设置防撞号专属昵称、开关 4 项可逆底层性能调优，以及「一键还原纯净官方原版」。

> 本补丁包不修改《The Bazaar》原版二进制与资源文件，通过 BepInEx 注入接入自建生态：
> - **脱离 Steam 依赖**：无需运行 Steam 客户端与正版票据
> - **名字即账号**：同一玩家名永久绑定独立账号、断线续玩（Resume Run）与实时生涯统计
> - **全英雄 / 皮肤 / 藏品解锁**：支持全英雄多样化开局、全奇遇分支事件与完整战斗加速体验
> - **BazaarModKit & 全量汉化**：内置 `BazaarModSdk.dll` 与服务端热更词典/Mod 资产同步，游戏内按 **F8** 可打开自建工坊、Mod 中心、新模式切换、排行榜与大厅聊天

---

## 改玩家名与多朋友防撞号机制

1. 在 `BazaarHub` 主界面直接填写你的专属昵称即可生效（推荐中文或唯一英文昵称，避免多人使用 `Player`/`Admin` 撞号串档）。
2. 玩家名解析优先级：`游戏目录\BepInEx\config\local.thebazaar.bazaarlauncher.cfg` 的 `PlayerName` ＞ `游戏目录\player-name.txt` ＞ 系统用户名。
3. **同一个名字永远对应同一个独立账号与断点续玩存档**，随时可在启动器内切换。

---

## 配置文件说明

配置文件位于：`游戏目录\BepInEx\config\local.thebazaar.bazaarlauncher.cfg`（由 `BazaarHub` 自动维护，一般无需手改）：

| 配置项 | 默认值 | 说明 |
|---|---|---|
| `Enabled` | `true` | 总开关。设为 `false` 恢复原版连接行为 |
| `ServerBase` | `http://127.0.0.1:8080` | 本地单机或远端自建服基址（如 `http://127.0.0.1:8080`） |
| `PlayerName` | 空 | 玩家名（留空读 `player-name.txt`） |
| `BypassSteam` | `true` | 摘除 Steam 客户端与票据依赖 |
| `UnlockEverything` | `true` | 全英雄、全皮肤、全藏品、赛季全解锁 |
| `FastForwardFirstFight` | `true` | 首场战斗默认开启 3x 加速（游戏内选项可随时记忆切换） |
| `DumpTraffic` | `false` | 抓包调试开关，日常游玩请保持关闭 |

---

## 卸载还原纯净原版

直接在 `BazaarHub` 启动器点击 **「一键还原纯净官方原版」**，或手动删除游戏目录里的以下文件及文件夹即可 100% 还原官方原版（游戏原始二进制未被修改）：

```text
winhttp.dll
doorstop_config.ini
.doorstop_version
BepInEx\
player-name.txt
```

---

## 常见排错

| 现象 | 原因 | 解决方法 |
|---|---|---|
| 双击 `BazaarHub\BazaarHub.exe` 无法启动或提示缺少依赖 | 未完整解压压缩包，或单独拖出了 `BazaarHub.exe` | 重新将整个压缩包完整解压到文件夹后再直接双击 `BazaarHub\BazaarHub.exe` |
| 单机服务端启动失败或被杀毒软件拦截 | `server\` 内置运行库被杀软误删，或权限受限 | 将解压目录加入杀毒软件白名单后重新解压；详细报错可在启动器左侧「自检与诊断日志」页一键查看与导出 |
| 提示 "Failed to connect with Steam" 或插件未加载 | BepInEx 或双 DLL 未完整部署 | 在 `BazaarHub` 启动器点击启动/同步修复插件，确认 `winhttp.dll`、`BepInEx\plugins\BazaarModSdk.dll` 与 `BazaarLauncher.dll` 存在，并查看 `BepInEx\LogOutput.log` |
| 卡在初始化加载界面 | 目标服务器未启动、连不上或游戏客户端底包版本过旧 | 确认 Steam 已更新至官方正式服 21.x 或通过启动器重新创建/增量同步独立客户端；在 `BazaarHub` 中检查节点连通状态 |
| 登录后和朋友串档或进了新账号 | 玩家名重复或变动 | 在 `BazaarHub` 中核对并固定你的专属昵称 |

---

## 💬 QQ 交流群 & ☕ 请作者喝杯咖啡

- **💬 QQ 交流群：`1130986925`**（[点击链接加入群聊【大盗扎交流群】](https://qm.qq.com/q/fdzbOSoPug)，欢迎进群交流玩法、联机开黑、Mod 创作与反馈 Bug，也可在 `BazaarHub` 启动器左下角一键加群并复制群号）

### ☕ 请作者喝杯咖啡

> 本项目永久开源免费，赞助完全自愿、无任何付费门槛，感谢请作者喝杯咖啡，支持项目长期更新与维护。

- 解压目录根目录已附带赞赏码图片 **`请作者喝杯咖啡_赞助码.png`**（支付宝 / 微信双码），也可在 `BazaarHub` 启动器左侧直接点击 **「☕ 请作者喝杯咖啡」** 查看。

### 💖 捐赠致谢墙

衷心感谢以下小伙伴请作者喝咖啡：

- **平福（捐赠九次）、Octp、知命不保、木叶的秋、Mr.WaveYerh、Mbird🈷鳥、花瓣脱离花蕊（捐赠三次 & 阿里云 OSS 赞助）、烟雨风痕、宣。鼎、十八、一条小鼬鼬、idéal noir，以及四位没留名字的好心人（其中一位已捐赠两次）**

> 排名不分先后，赞助时欢迎备注昵称，将录入下期致谢墙。
