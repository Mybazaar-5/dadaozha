---
name: bazaar-release-pipeline
description: >-
  《The Bazaar（大巴扎）》自建服全链路一键发版、提交、同步 GitHub Release、更新服务端与本地安装标准工作流。
  当用户提到“走一套流程”、“一键发版”、“发版上线”、“合并提交更新安装”、“发 GitHub / 更新 Release”、“全链路发布”等关键词时立即激活本技能。
---

# 大巴扎自建服全链路发版工作流（固定 SOP）

当用户使用触发关键词（如 **“一键发版”**、**“走一套流程”**、**“合并提交更新安装”**、**“发 GitHub 并更新安装”**）时，严格按以下 6 个阶段顺序执行，并在每一步完成后做硬门禁校验。

> [!IMPORTANT]
> **零泄露铁律**：本技能文件与所有入库脚本均会随 `.agents/skills/` 同步至 GitHub 公开仓，**严禁**在仓库内任何文件中硬编码真实服务器公网 IP、自定义端口、私钥路径、用户名路径或 Token。私有远端服务器信息一律外置到本机用户目录 `~/.bazaar-deploy.json`（不入库）。

---

## 阶段 1：分支合并与发版前检查

1. 检查当前仓库 `git status -sb` 与分支列表 `git branch`：
   - 若存在待合并的特性分支，先将其合并回 `main` 并确认无冲突。
   - 若本机存在运行中的游戏或服务端进程（`TheBazaar` / `BazaarServer` / `BazaarHub`），提示或先安全结束，避免替换 DLL 时文件锁冲突。
2. 读取 `Directory.Build.props` 中的当前版本号 `<Version>`，按语义化版本确定本次目标版本 `<X.Y.Z>`（若用户指定则用指定版本，否则补丁/次版本递增：`major.minor.patch`）。
3. 核对双端统一收敛架构、钩子存活与数据/脚本健康硬门禁（任一非 0 退出立即中止发版）：
   - `python tools/compat_doctor.py --strict`（必须 `100/100` GREEN：PC Harmony 钩子 + 反射字段 + MessagePack DTO + Android IL2CPP 钩子 100% 存活、0 死补丁、0 重复挂载、0 架构契约违规）
   - `python tools/build_zh_overlay.py --verify-only`
   - `python tools/sync_gamedata_exports.py --check`
   - `node --check src/BazaarServer/wwwroot/planner/planner.js`

---

## 阶段 2：全端版本对齐、编译打包与本地安装

运行本技能内置的自动化打包脚本 [bump_and_package.py](./scripts/bump_and_package.py)：

```powershell
python .agents/skills/bazaar-release-pipeline/scripts/bump_and_package.py --bump <X.Y.Z> --package --verify
```

该脚本将自动完成以下动作：
1. **全端版本常量对齐**：统一更新 `Directory.Build.props`、`BazaarHub`、`BazaarLauncher`、`BazaarServer`、`wwwroot/workshop/index.html` 与 `Wave2C` 版本测试断言。
2. **Release 编译与发布**（`DebugType=none`，`Deterministic=true`，自动清理旧 `.pdb` 并保留 `dist/server/state` 与 `dist/server/dump`）：
   - `BazaarLauncher.dll`、`BazaarModSdk.dll`、`BazaarPerfPreloader.dll`
   - `dist/server/`（Win x64）、`dist/server-linux/`（Linux x64）、`dist/hub/`（Win x64）
3. **产物同步与归档重建**：
   - 同步 3 个客户端 DLL 至 `dist/client/payload/` 与 `dist/TheBazaar-自建服客户端/payload/`；
   - 同步 `BazaarHub` 至 `dist/TheBazaar-自建服客户端/BazaarHub/`；
   - 重建 `dist/bazaar-server.tar.gz`（显式写入 `./BazaarServer` POSIX `0755` 权限）；
   - 重建 `dist/TheBazaar-自建服客户端.zip`。
4. **本地客户端安装**：自动探测本机 Steam 游戏目录（或环境变量 `BAZAAR_STEAM_DIR`），将最新 3 个客户端 DLL 安装到 `BepInEx/plugins/` 与 `BepInEx/patchers/`（**绝不覆盖**玩家既有 `BepInEx/config/local.thebazaar.bazaarlauncher.cfg`）。
5. **前置架构体检 + 交叉哈希与回环冒烟自检**：脚本启动时自动前置运行 `tools/compat_doctor.py --strict` 硬门禁（未达 `GREEN` 拒绝升版本号与打包），打包后核验所有副本及压缩包内成员 SHA-256 100% 一致，并以临时状态目录启动 `dist/server/BazaarServer.exe` 验证 `/healthz` 与 `/api/client-update/manifest` 后优雅回收进程。
   - **双端联动提醒**：完成版本号递增（`--bump`）后，若同步发布安卓端 Lite APK，必须先在安卓端仓库重跑一次 `scripts/build_companion_runtime.py` 再打 APK，确保内嵌服务端版本号与主仓严格一致。

---

## 阶段 3：全量单元测试门禁

运行全量测试并确认 **0 失败**：

```powershell
dotnet test src/BazaarCore.Tests/BazaarCore.Tests.csproj -c Release
```

如出现任何编译警告或测试失败，立即中止后续推送与上线，修复后重跑阶段 2–3。

---

## 阶段 4：本地主仓提交

仅暂存受版本控制的源码、配置、测试、技能与热更客户端载荷（**严禁**提交临时目录如 `_audit/`、`logs/`、`shots/`、`docs/recon/`、`dist/github-release/`、`tools/__pycache__/`）：

```powershell
git add Bazaar.sln Directory.Build.props src tools .agents/skills dist/client/payload/BazaarLauncher.dll dist/client/payload/BazaarModSdk.dll dist/client/payload/BepInEx/patchers/BazaarPerfPreloader.dll
git reset -- tools/__pycache__
git status -sb
git commit -m "release(v<X.Y.Z>): <简明中文发布摘要>"
```

---

## 阶段 5：同步 GitHub 公开仓并发布 Release

1. **发版前必检公开仓 `dist/github-public-repo/README.md`**：核对核心亮点、版本架构折叠块（如 `V15.9`）、自动化测试总数、QQ 交流群链接及捐赠致谢墙是否为当前最新状态，严禁沿用旧版本过时文案；
2. 在临时目录编写包含 **Steam 官方测试服（PTR 分支）前置声明** 与 **💖 捐赠致谢墙** 的发版说明文件 `release_notes_v<X.Y.Z>.md`。
2. 执行官方脱敏同步与发布脚本：

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File tools/sync-github-public.ps1 `
  -CommitMessage "release(v<X.Y.Z>): <简明中文发布摘要>" `
  -PublishRelease `
  -Tag "v<X.Y.Z>" `
  -ReleaseTitle "V<X.Y.Z> <标题>（需官方测试服 PTR）" `
  -ReleaseNotesFile "<临时路径>/release_notes_v<X.Y.Z>.md"
```

3. 脚本将自动通过 **零泄露扫描（含 `.bat` Base64 解码与大文件滑窗）+ 版权产物黑名单双门禁**，推送 `dist/github-public-repo` 至 `origin/main`，构建 `TheBazaar-SelfHosted-Full-v<X.Y.Z>.zip` 与 `TheBazaar-Source-v<X.Y.Z>.zip`，并调用 `gh release create` 发布 GitHub Release。
4. 通过 `gh release view v<X.Y.Z> --repo <owner>/<repo>` 验证 Release 资产与链接生效。

---

## 阶段 6：远端 Linux 自建服更新（可选，读取本机私有配置）

仅当本机用户目录存在 `~/.bazaar-deploy.json`（或用户明确提供 SSH 目标与凭据）时执行远端自动更新。配置文件结构约定如下（**仅存放于本机用户目录，严禁提交到任何仓库**）：

```json
{
  "host": "<SERVER_IP_OR_HOST>",
  "port": 22,
  "user": "<SSH_USER>",
  "identityFile": "<PATH_TO_PRIVATE_KEY>",
  "installRoot": "/opt/bazaar",
  "payloadSubdir": "payload",
  "serviceName": "bazaar",
  "healthUrl": "http://127.0.0.1:8080/healthz",
  "syncGameData": false,
  "syncDataFiles": [
    "valid_card_ids.json",
    "translations/custom_zh_overlay.json"
  ],
  "cleanLegacyJsonExports": true
}
```

若配置存在且用户要求更新远端，直接运行配套脱敏部署脚本 [deploy_remote.py](./scripts/deploy_remote.py)：

```powershell
python .agents/skills/bazaar-release-pipeline/scripts/deploy_remote.py --tag v<X.Y.Z>
```

该脚本自动执行：
1. 在远端备份 `state/bazaar.db` 至 `<installRoot>/backups/`；
2. 上传 `dist/bazaar-server.tar.gz` 与最新 3 个热更客户端 DLL（`BazaarLauncher.dll`、`BazaarModSdk.dll`、`BepInEx/patchers/BazaarPerfPreloader.dll`）至 `<installRoot>/<payloadSubdir>/`；
3. 按哈希比对增量同步 `dist/data/` 权威文件（加 `--sync-gamedata` 或 `--sync-ghosts` 可强制同步大文件）；
4. 停止 systemd 服务 → 清理旧 `wwwroot/` 与 `.pdb` → 解压新服务端 → 清理远端 7 个历史废弃 JSON → 重启服务；
5. 校验远端 `/healthz`（`ok: true`、`hero8Items >= 187`、`leechesStartingTier: "Silver"`）与 `/api/client-update/manifest` 全部 3 个核心 DLL 的 SHA-256 一致。

若本机不存在 `~/.bazaar-deploy.json`，在最终汇报中输出可直接执行的 `scp` + `ssh` 命令，并提醒用户可按上述模板保存 `~/.bazaar-deploy.json` 以开启全自动远端更新。

---

## 阶段 7：夸克网盘版本归档（可选，读取本机私有配置，安卓仅发 Lite 壳包）

仅当本机用户目录存在 `~/.bazaar-quark-release.json`（**仅存放于本机用户目录，严禁提交到任何仓库**）且本机已安装并授权 `quarkclouddrive` 技能时启用。配置文件结构模板：

```json
{
  "rootFolderName": "<ROOT_FOLDER_NAME>",
  "rootFid": "<ROOT_FOLDER_FID>",
  "androidDirFid": "<ANDROID_FOLDER_FID>",
  "pcDirFid": "<PC_FOLDER_FID>",
  "guideFileFid": "<GUIDE_FILE_FID>",
  "shareUrl": "<PERMANENT_SHARE_URL>",
  "passcode": "<OPTIONAL_PASSCODE>",
  "uploadPolicy": {
    "pcDefaultUpload": true,
    "pcArtifactKind": "FullZipOnly",
    "androidPackageMode": "liteOnly",
    "androidSkipFullApk": true,
    "androidArch": "arm64Only",
    "basePackUploadOnChangeOnly": true,
    "basePackVersion": "v13269"
  }
}
```

执行规则：
1. **目录与命名约定（全线统一精简「大盗扎」命名）**：使用本地硬链接临时改名后上传（零磁盘复制、不污染原产物）：
   - **PC 端**（放 `pcDirFid/v<X.Y.Z>/`，仅传完整包）：`大盗扎-win版-v<X.Y.Z>.zip`（对应 `TheBazaar-SelfHosted-Full-v<X.Y.Z>.zip`）；
   - **安卓端轻量化壳包**（放 `androidDirFid/v<X.Y.Z>/`，仅传 `arm64` 手机版）：`大盗扎-安卓-v<X.Y.Z>.apk`（约 130 MB；**不再单独下发 1.7 GB 完整大包**，亦不传模拟器版，文件名不加「轻量版Lite」或「推荐」）；
   - **安卓基础资源包**（直放 `androidDirFid/` 顶层便于所有版本共用）：`大盗扎基础资源包_v<底包号>.bzpack`（**除非官方底包换代导致 `.bzpack` 有更新，日常发版一律不再重复上传**）。
2. **使用说明与动态永久分享复核**：若目录结构、底包版本或使用方式有变，将旧版 `必看-使用说明.txt` 移入归档后上传新版至 `rootFid` 并刷新 `guideFileFid`；上传完毕清理本地硬链接暂存目录，沿用配置中的唯一永久分享链接（夸克文件夹分享自动实时同步新版本，无需重新创建分享），并在最终汇报中附上分享链接（私密链接附提取码）。

---

## 验收与汇报模板

完成后必须向用户汇报：
1. 主仓 Commit ID 与公开仓 Commit / GitHub Release 链接；
2. 关键产物（Win/Linux 服务端、`bazaar-server.tar.gz`、`BazaarHub`、客户端整包 ZIP、3 个客户端 DLL）大小与 SHA-256；
3. `dotnet test` 通过数与本地回环 `/healthz` + `/api/client-update/manifest` 校验结果；
4. 本机 Steam 客户端安装状态与远端自建服更新状态。
