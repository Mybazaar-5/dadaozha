---
name: bazaar-release-pipeline
description: >-
  《The Bazaar（大巴扎 / 大盗扎）》自建服全链路双端一键发版标准工作流（PC + 安卓 + 云服 + GitHub Release + 阿里云 OSS 在线更新 + 夸克网盘 + QQ 群双包直传 + 云端群机器人知识库 + 群公告 + 个人 QQ 完工通知）。
  当用户提到“走一套流程”、“一键发版”、“发版”、“发版上线”、“合并提交更新安装”、“发 GitHub / 更新 Release”、“全链路发布”等关键词时立即激活本技能。
---

# 大盗扎自建服全链路双端发版工作流（强制闭环 SOP）

当用户触发发版指令（哪怕只说一句 **“发版”** 或 **“走一套流程”**）时，**必须按顺序无遗漏走完以下全部阶段**——包括 **安卓 Lite 壳包构建、阿里云 OSS 在线更新增量发布与验签、夸克归档、QQ 群直传安卓 APK 与 PC 完整包、刷新云端群机器人知识库、发送 QQ 群更新公告**——**严禁**漏掉阿里云 OSS 或做到一半就停下来反问用户「要不要传 QQ 群文件 / 要不要发公告 / 要不要刷机器人知识库」！

> [!IMPORTANT]
> **零泄露铁律**：本技能文件与所有入库脚本均会随 `.agents/skills/` 同步至 GitHub 公开仓，**严禁**在仓库内任何文件中硬编码真实服务器公网 IP、自定义端口、私钥路径、用户名路径或 Token。私有远端服务器信息一律外置到本机用户目录 `~/.bazaar-deploy.json` 与 `~/.bazaar-quark-release.json`（不入库）。

## 玩家文案与更新公告极简人话红线（阶段 4 Release Notes & 阶段 8.3 群公告必守）

- **只写玩家能直接感知的变化**：开发者私下交代的小毛病修正、内部架构重构细节或负面纠偏要求，静默修掉即可，严禁在 Release Notes 或群公告里大费周章单列向玩家解释；
- **全篇说玩家人话，禁工程黑话与负面约束复读**：界面文案与公开更新说明均严禁塞入内部工程词（`同构`、`热生效`、`底层引擎`、`飞行环`、`异常环`、`BepInEx`、`Token`、`脱敏`、`黑匣子`、`零借壳`、`回环端口`、`桥接`）或反话式声明（如“不再藏在社交页”、“A 一定无 XXX”、“默认已最优”），避免误导玩家；
- **严守零泄露**：Release Notes 与群公告只写公开版本变化，严禁出现任何服务器地址、端口、私钥/本地路径、凭据或 Token。

---

## 阶段 1：分支合并、赞助致谢墙核验与发版前硬门禁

1. 检查主仓（当前仓库）、安卓仓（同级 `../thebazaar-android`）与机器人仓（同级 `../bazaar-group-bot`）均在 `main` 分支，合并待合入分支并确保无文件锁冲突（关闭运行中的 `TheBazaar` / `BazaarServer` / `BazaarHub`）。
2. 读取 `Directory.Build.props` 当前版本号 `<Version>`，**严格沿用两段式版本号 `<X.Y>`（如 `16.8`、`16.9`、`17.0`）**（`bump_and_package.py` 三段号会触发前缀重复替换），且**小版本号 `Y` 仅到 `9` 为止，满 `9` 后进位启用新大版本号**（如 `16.9` → `17.0`、`17.9` → `18.0`，严禁出现 `16.10`）。
3. 若本轮有新增赞助者，必须同步更新全生态 5 处致谢墙并核对测试断言（**捐赠名单铁律：只增不减，严禁删除或省略任何一位历代捐赠者**）：
   - `src/BazaarHub/UI/SponsorDialog.cs`（单一真源 `DonorWallText`）
   - `<ANDROID_REPO>/launcher-java/com/bazaar/selfhosted/BazaarBootstrapActivity.java`
   - `dist/client/README.md`
   - `dist/github-public-repo/README.md`
   - `src/BazaarCore.Tests/Wave1D_PublicSyncGateTests.cs`
   - **每期 GitHub Release Notes 与 QQ 群更新公告也必须从 `SponsorDialog.cs` 的 `DonorWallText` 原样完整列出历代全部捐赠者名单，绝对禁止为了压缩字数或只提本期新增而漏掉之前的捐赠者！**
4. 执行发版前静态与离线真服硬门禁（任一非 0 退出立即中止）：
   - `python tools/compat_doctor.py --strict`（必须 `100/100` GREEN；含 Stage 3 统一汉化真源、Stage 5 `ZeroShellArchitectureGate`、防反噬 Rule A–E/H 与 `tools/layer3_parity_manifest.json` 核心稳定域双端矩阵）
   - `python tools/arch_precommit_guard.py --self-test`（静态拦截正反自测 100% PASS）
   - `python tools/build_zh_overlay.py --verify-only`
   - `python tools/sync_gamedata_exports.py --check`
   - `node --check src/BazaarServer/wwwroot/planner/planner.js`
   - `python tools/runtime_smoke_gate.py --mode server-only`（离线实测 `/healthz`、W8 `/GameData.db.zip` `200`/`304` `X-GameData-ETag` 协商、SQLite 解压抽验与 `POST /api/advisor/preview -> 404 == 0`；若已跑通 `verify_gate.py --full` 则已自动覆盖）
5. **【Layer 5 条件硬卡口 —— 严禁盲发丑 UI / 坏状态机】**：
   - **触发条件**：凡本轮待发版本改动涉及 **PC 原生 UI**（如 `NativeOptionsDadaozhaSection.cs`、`CustomGameplayUI*.cs`、`NativeMenuEmbedModule.cs` 等）或 **客户端状态机 / VFX / 加速清理钩子**，发版前**必须执行一次无焦点 PC 实机冒烟与人工像素审图**：
     ```powershell
     python tools/runtime_smoke_gate.py --mode pc --ui-shots <临时截图目录>
     ```
     若本轮改动涉及 **Layer 3 过场 / 弹体 / 跨天 / 加速状态机**，除 UI 截屏外可加跑黄金跨天剧本，验证真实 Day 1 → Day 2 跨天稳态与零超时：
     ```powershell
     python tools/runtime_smoke_gate.py --mode pc --lifecycle-day2 --ui-shots <临时截图目录>
     ```
   - **通过标准（缺一不可，测后自动还原 `BypassSteam` 与倍速配置且全程禁抢前台）**：
     1. BepInEx 增量日志硬断言全绿：**`0 NRE (NullReferenceException)` / `0 PickerSelfHeal` / `0 SerializationErr (JsonSerializationException)` / `0 KeyNotFoundException` / `0 Addressables_Error` / `0 Timeout after 10s` / `0 RevealCarpet` / `0 hadPending=1`**，且配套本地服务端增量 **`POST /api/advisor/preview -> 404 == 0`**（加跑 `--lifecycle-day2` 时同步要求限时到达 `day >= 2` 可交互稳态）；
     2. 对落盘截图（如 `settings_dadaozha_top.png` 等目标界面）**必须使用 `read_file` 逐张人工像素审图**，确认字体清晰、透明度融合、控件文本可见与高分 Canvas 导航无压扁/错位等 0 视觉缺陷，方允许进入阶段 2！

---

## 阶段 2：PC 全端版本对齐、编译打包与本地 Steam 安装

运行本技能内置打包脚本 [bump_and_package.py](./scripts/bump_and_package.py)：

```powershell
python .agents/skills/bazaar-release-pipeline/scripts/bump_and_package.py --bump <X.Y> --package --verify
```

自动完成：全端版本常量对齐（含 PC 左下角 `Version: <X.Y>` 水印）、Release 无 PDB 确定性编译（`BazaarLauncher`/`BazaarModSdk`/`BazaarPerfPreloader`/`BazaarServer` Win+Linux/`BazaarHub`；本机存在 `~/.bazaar-deploy.json` 时同步在临时编译期通过 `-p:BazaarDefaultRemoteUrl=...` 注入默认云端反馈地址，Git 源码与 GitHub 公开仓编译保持空串 0 泄露）、重建 `dist/bazaar-server.tar.gz` 与 `dist/TheBazaar-自建服客户端.zip`、安装三 DLL 至本机 Steam `BepInEx`（保留玩家配置）、交叉 SHA-256 与回环 `/healthz` + `/api/client-update/manifest` 验真。

---

## 阶段 3：全量单元测试与 Hub 自检门禁

```powershell
dotnet test src/BazaarCore.Tests/BazaarCore.Tests.csproj -c Release
& dist\hub\BazaarHub.exe --self-test
python tools/compat_doctor.py --strict
```

确认 **0 失败 0 跳过**、`BazaarHub --self-test` 退出码为 `0` 且 `compat_doctor --strict` 为 `100/100 GREEN`；如有任何失败或编译错误，修复后重跑阶段 2–3。

> **刚跑过全量绿灯免重复重跑规则**：若本轮发版前已在当前工作树跑完并全绿通过全量 Release 单元测试，且之后**仅做了版本号 bump、赞助致谢墙 / README / 纯文档文案修改**（未再改动核心 / 服务端 / 客户端业务逻辑），阶段 3 只需跑定向快检即可直接放行，无需重复耗时跑全量单测：
> ```powershell
> dotnet test src/BazaarCore.Tests/BazaarCore.Tests.csproj -c Release --filter "Wave1D_PublicSyncGateTests|ArchitectureConvergenceContractTests|<本轮新增或触及的测试类>"
> & dist\hub\BazaarHub.exe --self-test
> python tools/compat_doctor.py --strict
> ```
> 仅当之后又改过业务逻辑代码或本轮尚未跑过全量时，才强制跑全量单测。

---

## 阶段 4：主仓提交 + GitHub 公开仓同步与 Release 发布

1. 清理 `tools/__pycache__`，仅精准暂存源码、配置、测试、技能、文档与三客户端 DLL（**严禁**提交 `_audit/`、`logs/`、`shots/`、`temp/`、`docs/recon/`、`dist/github-release/`、`hub-presets.json`）并提交主仓：
   ```powershell
   git commit -m "release(v<X.Y>): <简明中文发布摘要>"
   ```
2. 核对 `dist/github-public-repo/README.md` 为最新亮点与致谢墙；在临时目录编写含 **Steam PTR 前置声明**、玩家视角精炼更新亮点（严守上方「玩家文案与更新公告极简人话红线」，细小纠偏与内部重构不单列展开，禁写工程黑话与负面约束复读，严守零泄露）、必要质量门禁结果与 **捐赠致谢墙** 的 `release_notes_v<X.Y>.md`。
3. 执行官方脱敏同步与发布脚本，并验证 Release 资产上线：
   ```powershell
   pwsh -NoProfile -ExecutionPolicy Bypass -File tools/sync-github-public.ps1 `
     -CommitMessage "release(v<X.Y>): <简明中文发布摘要>" `
     -PublishRelease -Tag "v<X.Y>" `
     -ReleaseTitle "V<X.Y> <标题>（需官方测试服 PTR）" `
     -ReleaseNotesFile "<临时路径>/release_notes_v<X.Y>.md"
   gh release view v<X.Y> --repo Mybazaar-5/dadaozha --json tagName,url,assets
   ```

---

## 阶段 5：安卓端同步构建（伴生运行时 + `arm64` Lite 壳包 + 提交 + 成品归集）

必须在主仓提交后执行，确保安卓内嵌服务端版本号与主仓最新 commit SHA 严格一致：

```powershell
python <ANDROID_REPO>/scripts/build_android_apk.py `
  --mode lite --abi arm64-v8a --rebuild-runtime --rebuild-native-hook `
  --version-name "<X.Y>" `
  --output "<ANDROID_REPO>/build/release-v<X.Y>/大盗扎-安卓-v<X.Y>.apk"
```

1. 核验日志输出：`ENGINE_VERSION_LABEL='v<X.Y> (<主仓SHA>)'`、`versionName='<X.Y>'`、`hasFragileUserData -> true (0x0101059A)`、v1/v2/v3 签名与 `aapt2 dump xmltree` 全绿。
2. 精准暂存并提交 `<ANDROID_REPO>`（`release(v<X.Y>): ...`，严禁提交 `build/` 二进制）。
3. 在 `dist/release-v<X.Y>/` 生成私域发行包归集目录（供夸克与 QQ 群直传共用，**严禁直接硬链接或拷贝 GitHub 公开脱敏包为 `大盗扎-win版-v<X.Y>.zip`**）：
   - **PC 私域完整包**（以脱敏公开包 `dist/github-release/TheBazaar-SelfHosted-Full-v<X.Y>.zip` 为基底，注入构建期版 DLL 与双处 `hub-presets.json`，绝不修改公开包本身）：
     ```powershell
     python .agents/skills/bazaar-release-pipeline/scripts/bump_and_package.py --build-private-release-zip --version <X.Y>
     ```
     产出独立且经过双预设校验的 `dist/release-v<X.Y>/大盗扎-win版-v<X.Y>.zip`；
   - **安卓 Lite 壳包**：硬链接 `大盗扎-安卓-v<X.Y>.apk` → `<ANDROID_REPO>/build/release-v<X.Y>/大盗扎-安卓-v<X.Y>.apk`。

---

## 阶段 6：远端 Linux 自建服热更与健康验真

读取本机 `~/.bazaar-deploy.json`（不入库），运行脱敏部署脚本 [deploy_remote.py](./scripts/deploy_remote.py)：

```powershell
python -u .agents/skills/bazaar-release-pipeline/scripts/deploy_remote.py --tag v<X.Y>
```

自动完成：远端备份 `state/bazaar.db` → 上传 `bazaar-server.tar.gz` 与三 DLL → 哈希增量同步权威数据与内置样例 Mod 白名单（`vanessa-anime-skin` 等）→ 重启 systemd → 校验 `/healthz`（`serverVersion=<X.Y>`、`hero8Items>=187`、`leechesStartingTier=Silver`）、`/api/client-update/manifest` 3/3 哈希一致及 `/api/workshop/visual-skins` 可见性。

---

## 阶段 6.5：阿里云 OSS 在线更新增量发布与 ECDSA 线上验签（必做，严禁跳过！）

只要本机存在 `tools/oss.local.json` 与 `tools/oss_signing_private.pem`，**必须在阶段 5 产出 `dist/release-v<X.Y>/` 双端包后立即执行阿里云 OSS 增量去重发布**（不推 OSS 则 `v17.1+` 双端大厅点「检查更新」永远看不到新版本！）：

```powershell
python -u tools/publish_oss.py --version <X.Y> --channel stable --notes "<玩家视角精炼中文更新摘要>"
```

1. 核验输出：15 类核心产物（含 `大盗扎-win版-v<X.Y>.zip`、`大盗扎-安卓-v<X.Y>.apk`、`BazaarHub.exe`、三客户端 DLL、`BazaarCore.dll`/`BazaarServer.dll`、`historical_cards.pack`、`bazaar_console.html`、底库）无遗漏警告，未变 Blob 自动 HEAD 0 流量去重跳过，`latest.json` 与 `latest.json.sig` 原子刷新成功。
2. 线上回拉验真：请求线上 `public/releases/stable/latest.json` 与 `latest.json.sig`，校验 `version == "<X.Y>"` 并执行 `python tools/publish_oss.py --verify ...` 确认 ECDSA P-256 签名 100% 通过！

---

## 阶段 7：夸克网盘版本归档（读取本机 `~/.bazaar-quark-release.json`）

遵循 `quarkclouddrive` 技能规范（每次输入先跑一次 `install.sh` 检查；统一复用 `--session-id` 与原样 `--session-input`；若返回非空 `result.notice.text` 必须在最终回复中完整原样展示）：

1. 在 `pcDirFid` 与 `androidDirFid` 下分别调用 `create-folder --dir-path "v<X.Y>" --parent-fid <FID>` 创建版本目录；
2. 分别上传 `dist/release-v<X.Y>/大盗扎-win版-v<X.Y>.zip` 与 `大盗扎-安卓-v<X.Y>.apk` 至对应 `v<X.Y>` 目录（**基础资源包 `.bzpack` 除非底包换代，日常发版一律不重传**）；
3. 更新 `~/.bazaar-quark-release.json` 的 `lastArchivedVersion` 为 `"<X.Y>"`，沿用唯一永久分享链接。

---

## 阶段 8：QQ 群双端大包直传 + 云端群机器人知识库切新版 + 群更新公告 + 个人完工简报（默认必做，严禁跳过！）

只要本机存在 `~/.bazaar-deploy.json` 与 `bazaar-group-ops` 技能配置，**每次发版必须默认全部自动完成以下 4 步，严禁省略或等待用户催促**：

1. **QQ 群直传双端安装包（安卓 Lite APK + PC 完整包，走官方 v2 分片通道）**：
   运行本技能内置脱敏脚本 [publish_qq_group_files.py](./scripts/publish_qq_group_files.py)：
   ```powershell
   python -u .agents/skills/bazaar-release-pipeline/scripts/publish_qq_group_files.py --version <X.Y>
   ```
   脚本会在上传前自动执行 **PC 包发群硬门禁**（校验 `大盗扎-win版-v<X.Y>.zip` 必含有效非回环的 `BazaarHub/hub-presets.json` 与 `payload/BepInEx/config/hub-presets.json`，缺任一项立即中止上传），校验通过后将 `大盗扎-安卓-v<X.Y>.apk` 与 `大盗扎-win版-v<X.Y>.zip` 逐个上传至云端 `/opt/bazaar-group-bot/data/outbound/`，调用云端本机 `send_outbound_with_progress.py --cleanup` 经 QQ 官方 v2 分片直传通道发到 QQ 群，发送完毕自动清理云端临时文件并复核无残留。
2. **刷新云端 QQ 群机器人知识库至 `v<X.Y>` 正式已上线口径**：
   - 更新 `<BOT_REPO>/bot/defaults.py`（`DEFAULT_PROJECT_BRIEF` 与 `DEFAULT_FAQ_HANDBOOK`）及 `<BOT_REPO>/tests/test_bot.py`；
   - 运行 `python -m unittest discover -s tests -v` 全绿并提交 `<BOT_REPO>`；
   - 同步代码至远端 `/opt/bazaar-group-bot`、重启 `bazaar-group-bot` 服务，并执行 `group_bot.py docs-set --brief-file ... --handbook-file ...` 刷新线上 SQLite 文档。
3. **编辑并发送 QQ 群更新公告 & 自动结单**：
   - 严格遵守上方「玩家文案与更新公告极简人话红线」（只报玩家能直接感受到的重点修复与新功能，私下小修与内部重构静默消化，禁写工程黑话、负面约束复读及任何私密信息）与 `bazaar-group-ops` 防敏排版规则（正文只写「大盗扎」禁用「大巴扎」、禁用 `##`/`###` 标题、避开「蜡烛/遮挡/屏蔽/野兽/血/暴击/买卖/死」等敏感词、采用自然段 + `1.` 列表 + `**加粗**` + 行内 `<qqbot-at-user id="..." />` 精准致谢捐赠者与热心群友）；
   - 先跑 `group_bot.py send --at-everyone --dry-run --stdin` 预检，通过后正式发送并带 `--tickets "<已修工单列表>" --mark-status released`；
   - 若命中 QQ 官方每日 1 次 `@全体成员` 配额上限（`40034142`），立即去掉 `--at-everyone` 保留全部行内精准 `@` 补发，并在发版汇总中注明。
4. **向个人 QQ 推送最终发版完工简报**：
   - 调用全局 `qq-notify`（`--kind final --project "大盗扎"`）推送精炼发版总览。

---

## 最终验收与汇报门禁（缺一不可）

发版结束汇报必须逐项给出实证，9 项缺一不可：
1. 三仓 Commit ID（主仓 / 安卓仓 / 机器人仓）+ 公开仓 Commit & GitHub Release 链接；
2. 关键产物（PC 完整包、源码包、安卓 Lite APK、`bazaar-server.tar.gz`、三客户端 DLL）大小与 SHA-256；
3. `compat_doctor --strict` 分数、`dotnet test`（含 Rule F/G/H）通过数、`BazaarHub --self-test`、`test_bot.py`、`runtime_smoke_gate --mode server-only`（W8 ETag + 0 preview 404）结果，以及（若本轮触发 PC 原生 UI / 状态机条件卡口）无焦点 `--mode pc [--lifecycle-day2] --ui-shots` 增量 `0 NRE / 0 PickerSelfHeal / 0 Timeout after 10s / 0 hadPending=1` 与 `read_file` 像素审图结论；
4. 本机 Steam 安装状态 + 远端 Linux 云服 `/healthz`、`/api/client-update/manifest` 与样例 Mod 验真；
5. **阿里云 OSS 在线更新发布回执（新传/去重 Blob 数、线上 `public/releases/stable/latest.json` `version==<X.Y>` 与 ECDSA P-256 签名线上回拉验真通过）**；
6. 夸克网盘双端目录上传状态与永久分享链接（及任何非空 `notice.text` 原文）；
7. **QQ 群双端大包直传回执（`大盗扎-安卓-v<X.Y>.apk` + `大盗扎-win版-v<X.Y>.zip` 均已送达且云端 `outbound` 已清零）**；
8. 云端 `bazaar-group-bot` 知识库已切至 `v<X.Y>` 在线验真 + QQ 群更新公告调度单号与结单数（含历代完整捐赠致谢名单核验）；
9. 个人 QQ 完工通知送达状态。
