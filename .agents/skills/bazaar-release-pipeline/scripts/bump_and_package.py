#!/usr/bin/env python3
"""
The Bazaar 自建服全链路发版辅助脚本（100% 脱敏、开源安全）。

功能：
1. --bump <X.Y.Z>  : 全端同步更新版本号常量（Directory.Build.props / Hub / Launcher / Server / Workshop / Wave2C 测试）。
2. --package       : 构建并发布 Release 全栈产物（BazaarLauncher / BazaarPerfPreloader / Win & Linux Server / BazaarHub），
                     同步 dist/client/payload、dist/TheBazaar-自建服客户端、重建 dist/bazaar-server.tar.gz（./BazaarServer 0755）
                     与 dist/TheBazaar-自建服客户端.zip；若提供 --steam-dir（或自动探测到本机 Steam 客户端）则同步安装（保留 .cfg）。
3. --verify        : 执行跨目录/压缩包/本机客户端 SHA-256 交叉校验，并启动本地回环冒烟测试校验 /healthz 与 /api/client-update/manifest。
"""

import argparse
import hashlib
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request
import zipfile
from pathlib import Path

DEFAULT_STEAM_CANDIDATES = [
    r"C:\Program Files (x86)\Steam\steamapps\common\The Bazaar",
    r"C:\Program Files\Steam\steamapps\common\The Bazaar",
    r"<THE_BAZAAR_GAME_DIR>",
    r"<THE_BAZAAR_GAME_DIR>",
    r"<THE_BAZAAR_GAME_DIR>",
]

VERSION_EXACT_FILES = [
    "Directory.Build.props",
    "src/BazaarHub/Models/HubModels.cs",
    "src/BazaarHub/Services/SelfTestRunner.cs",
    "src/BazaarLauncher/BazaarLauncherPlugin.cs",
    "src/BazaarServer/Endpoints/SocialEndpoints.cs",
    "src/BazaarServer/Mods/ClientUpdateEndpoints.cs",
    "src/BazaarServer/Mods/WorkshopEndpoints.cs",
    "src/BazaarCore.Tests/Wave2C_BuildAndScriptsTests.cs",
    "src/BazaarCore.Tests/Wave2C_HubAndEndpointsTests.cs",
]


def find_repo_root() -> Path:
    here = Path(__file__).resolve()
    for p in [here] + list(here.parents):
        if (p / "Bazaar.sln").is_file() and (p / "Directory.Build.props").is_file():
            return p
    return Path.cwd().resolve()


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with p.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def read_current_version(root: Path) -> str:
    props = (root / "Directory.Build.props").read_text(encoding="utf-8")
    m = re.search(r"<Version>(\d+\.\d+(?:\.\d+)?)</Version>", props)
    if not m:
        raise RuntimeError("无法从 Directory.Build.props 解析 <Version>")
    return m.group(1)


def to_four_part_version(ver: str) -> str:
    parts = ver.split(".")
    while len(parts) < 4:
        parts.append("0")
    return ".".join(parts[:4])


def bump_version(root: Path, new_ver: str) -> None:
    if not re.fullmatch(r"\d+\.\d+(?:\.\d+)?", new_ver):
        raise ValueError(f"版本号必须符合 X.Y 或 X.Y.Z 格式: {new_ver}")
    old_ver = read_current_version(root)
    if old_ver == new_ver:
        print(f"[INFO] 当前版本已是 {new_ver}，跳过替换。")
        return

    old_parts = old_ver.split(".")
    new_parts = new_ver.split(".")
    old_short = f"V{old_parts[0]}.{old_parts[1]}"
    new_short = f"V{new_parts[0]}.{new_parts[1]}"
    old_four = to_four_part_version(old_ver)
    new_four = to_four_part_version(new_ver)

    print(f"[BUMP] {old_ver} -> {new_ver} (4-part: {old_four} -> {new_four}, short tag: {old_short} -> {new_short})")
    for rel in VERSION_EXACT_FILES:
        p = root / rel
        if not p.is_file():
            raise FileNotFoundError(f"缺少版本对齐文件: {p}")
        raw = p.read_text(encoding="utf-8")
        updated = raw.replace(old_four, new_four).replace(old_ver, new_ver)
        if updated != raw:
            p.write_text(updated, encoding="utf-8", newline="")
            print(f"  [UPDATED] {rel}")
        else:
            print(f"  [WARN] 未匹配到 {old_ver}: {rel}")

    workshop_html = root / "src/BazaarServer/wwwroot/workshop/index.html"
    if workshop_html.is_file() and old_short != new_short:
        raw = workshop_html.read_text(encoding="utf-8")
        updated = raw.replace(old_short, new_short)
        if updated != raw:
            workshop_html.write_text(updated, encoding="utf-8", newline="")
            print(f"  [UPDATED] src/BazaarServer/wwwroot/workshop/index.html ({old_short} -> {new_short})")


def run_cmd(cmd, cwd: Path, redact_tokens: list[str] | None = None):
    shown_parts: list[str] = []
    tokens = [t for t in (redact_tokens or []) if t]
    for c in cmd:
        s = str(c)
        for tok in tokens:
            if tok in s:
                s = s.replace(tok, "<REDACTED_DEPLOY_URL>")
        shown_parts.append(s)
    print(f"[RUN] {' '.join(shown_parts)}")
    res = subprocess.run(cmd, cwd=str(cwd))
    if res.returncode != 0:
        raise RuntimeError(f"命令执行失败 (exit={res.returncode}): {' '.join(shown_parts)}")


def run_gamedata_zip_sync_gate(root: Path) -> None:
    sync_script = root / "tools" / "sync_gamedata_exports.py"
    if not sync_script.is_file():
        raise FileNotFoundError(f"缺少数据压缩包同步门禁脚本: {sync_script}")
    print("[GATE] 同步并校验权威 GameData.db <-> GameData.db.zip 一致性 (sync_gamedata_exports.py --sync-zip --check)...")
    run_cmd([sys.executable, str(sync_script), "--sync-zip", "--check"], root)


def run_architecture_gate(root: Path) -> None:
    doctor = root / "tools" / "compat_doctor.py"
    db = root / "dist" / "data" / "GameData.db"
    if not doctor.is_file():
        return
    if not db.is_file():
        print("[WARN] 未检测到本地 dist/data/GameData.db，跳过 compat_doctor --strict 前置门禁。")
        return
    print("[GATE] 执行五阶段兼容与双端统一收敛架构硬门禁 (compat_doctor.py --strict)...")
    run_cmd([sys.executable, str(doctor), "--strict"], root)


def detect_steam_dir(explicit: str | None) -> Path | None:
    if explicit:
        p = Path(explicit)
        return p if (p / "TheBazaar.exe").is_file() else None
    env_dir = os.environ.get("BAZAAR_STEAM_DIR")
    if env_dir:
        p = Path(env_dir)
        if (p / "TheBazaar.exe").is_file():
            return p
    for cand in DEFAULT_STEAM_CANDIDATES:
        p = Path(cand)
        if (p / "TheBazaar.exe").is_file():
            return p
    return None


def _normalize_remote_preset_url(raw_url: str | None) -> str:
    """将远端健康检查/基址规范化为非回环 HTTP/HTTPS 预设云服基址（零硬编码私服 IP）。"""
    if not raw_url:
        return ""
    raw = raw_url.strip()
    if not raw:
        return ""
    if "://" not in raw:
        raw = "http://" + raw
    from urllib.parse import urlparse

    parsed = urlparse(raw)
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        return ""
    host = parsed.hostname.strip().lower().strip("[]")
    if host in ("localhost", "127.0.0.1", "::1", "0.0.0.0", "::"):
        return ""
    # 剥离尾随 /healthz 或 /health 等健康检查后缀，保留根路径或反向代理前缀
    path = (parsed.path or "").rstrip("/")
    for suffix in ("/healthz", "/health", "/api/health"):
        if path.lower().endswith(suffix):
            path = path[: -len(suffix)].rstrip("/")
            break
    netloc = parsed.netloc
    return f"{parsed.scheme}://{netloc}{path}".rstrip("/")


def resolve_oss_public_config(root: Path | None = None) -> tuple[str, str]:
    """
    仅从本机私有 tools/oss.local.json 读取公开下载基址与 ECDSA P-256 验签公钥
    （严禁读取或注入任何 AccessKey ID / Secret；无文件时返回空串，开源脱敏构建 0 泄露）。
    """
    base = root or Path(__file__).resolve().parents[4]
    oss_path = base / "tools" / "oss.local.json"
    if not oss_path.is_file():
        return "", ""
    try:
        cfg = json.loads(oss_path.read_text(encoding="utf-8-sig"))
        if not isinstance(cfg, dict):
            return "", ""
        pub_url = _normalize_remote_preset_url(str(cfg.get("publicBaseUrl") or ""))
        if not pub_url:
            bucket = str(cfg.get("bucket") or "").strip()
            endpoint = str(cfg.get("endpoint") or "").strip().replace("https://", "").replace("http://", "").strip("/")
            if bucket and endpoint:
                pub_url = _normalize_remote_preset_url(f"https://{bucket}.{endpoint}")
        pubkey_b64 = str(cfg.get("manifestPublicKeyB64") or "").strip()
        return pub_url, pubkey_b64
    except Exception:
        return "", ""


def resolve_deploy_remote_preset(deploy_cfg_path: Path | None = None) -> dict | None:
    """
    仅从本机私有 ~/.bazaar-deploy.json 动态派生外置 hub-presets.json 字典（绝不硬编码私服 IP 或输出真实地址）。
    开源环境或无配置文件时返回 None。
    """
    cfg_path = deploy_cfg_path or (Path.home() / ".bazaar-deploy.json")
    if not cfg_path.is_file():
        return None
    try:
        cfg = json.loads(cfg_path.read_text(encoding="utf-8"))
        if not isinstance(cfg, dict):
            return None
    except Exception:
        return None

    candidates = [
        cfg.get("publicHealthUrl"),
        cfg.get("healthUrl"),
    ]
    host = str(cfg.get("host") or "").strip()
    if host:
        candidates.append(f"http://{host}:8080")

    remote_url = ""
    for cand in candidates:
        normalized = _normalize_remote_preset_url(str(cand or ""))
        if normalized:
            remote_url = normalized
            break
    if not remote_url:
        return None

    preset_obj: dict = {
        "defaultRemote": {
            "enabled": True,
            "name": str(cfg.get("presetName") or "大盗扎官方云服"),
            "shortName": str(cfg.get("presetShortName") or "云服"),
            "subtitle": str(cfg.get("presetSubtitle") or "官方预设云服 · 支持联机与一键报障"),
            "url": remote_url,
        }
    }
    oss_pub_url, oss_pubkey_b64 = resolve_oss_public_config()
    if oss_pub_url or oss_pubkey_b64:
        preset_obj["oss"] = {
            "publicBaseUrl": oss_pub_url,
            "manifestPublicKeyB64": oss_pubkey_b64,
        }
    return preset_obj


def resolve_deploy_remote_url(deploy_cfg_path: Path | None = None) -> str:
    """从本机私有 ~/.bazaar-deploy.json 解析官方云服基址（无配置时返回空串，绝不硬编码私服 IP）。"""
    preset = resolve_deploy_remote_preset(deploy_cfg_path)
    if not preset:
        return ""
    remote = preset.get("defaultRemote")
    if not isinstance(remote, dict):
        return ""
    return _normalize_remote_preset_url(str(remote.get("url") or ""))


def validate_hub_preset_json_bytes(raw: bytes, label: str) -> str:
    """校验 hub-presets.json 字节流合法、未显式禁用且为非回环 HTTP/HTTPS 地址。"""
    try:
        obj = json.loads(raw.decode("utf-8-sig"))
    except Exception as ex:
        raise RuntimeError(f"{label} 不是合法 JSON: {ex}") from ex
    if not isinstance(obj, dict):
        raise RuntimeError(f"{label} 根节点必须为 JSON 对象")
    remote = obj.get("defaultRemote")
    if not isinstance(remote, dict):
        raise RuntimeError(f"{label} 缺少 defaultRemote 对象")
    if remote.get("enabled") is False:
        raise RuntimeError(f"{label} 中 defaultRemote.enabled 为 false，无法用于正式发行包")
    norm = _normalize_remote_preset_url(str(remote.get("url") or ""))
    if not norm:
        raise RuntimeError(f"{label} 中 defaultRemote.url 缺失、非法或指向回环地址")
    return norm


def validate_private_release_zip(zip_path: Path) -> None:
    """发群/夸克私域完整包硬校验：必含双处有效非回环 hub-presets.json。"""
    required_presets = (
        "BazaarHub/hub-presets.json",
        "payload/BepInEx/config/hub-presets.json",
    )
    if not zip_path.is_file():
        raise FileNotFoundError(f"待校验的私域发布包不存在: {zip_path}")
    with zipfile.ZipFile(zip_path, "r") as zf:
        names = set(zf.namelist())
        for req in required_presets:
            if req not in names:
                raise RuntimeError(f"私域发布包缺少必需预设文件: {req} ({zip_path.name})")
            validate_hub_preset_json_bytes(zf.read(req), f"{zip_path.name}:{req}")


def write_hub_preset_file(dst: Path, preset_obj: dict) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp = dst.with_name(dst.name + ".tmp")
    payload = json.dumps(preset_obj, ensure_ascii=False, indent=2) + "\n"
    tmp.write_text(payload, encoding="utf-8", newline="\n")
    os.replace(tmp, dst)


def build_private_release_zip(
    root: Path,
    public_zip: Path,
    out_zip: Path,
    deploy_cfg_path: Path | None = None,
) -> Path:
    """
    彻底解耦「GitHub 公开脱敏包」与「QQ 群 / 夸克正式发行包」：
    以脱敏后的 GitHub 公开包 TheBazaar-SelfHosted-Full-v<X.Y>.zip 为基底（绝不改动公开包本身），
    替换写入构建期注入版 BazaarLauncher/BazaarHub 产物并注入双处外置 hub-presets.json，
    生成独立的大盗扎-win版-v<X.Y>.zip 并立即执行双预设硬校验。
    """
    if not public_zip.is_file():
        raise FileNotFoundError(f"缺少基底公开完整包: {public_zip}")

    deploy_preset = resolve_deploy_remote_preset(deploy_cfg_path)
    if deploy_preset is None:
        raise RuntimeError(
            "未在本机 ~/.bazaar-deploy.json 找到有效云端预设地址，无法生成私域发行包！"
        )

    dist = root / "dist"
    launcher_dll = dist / "client/payload/BazaarLauncher.dll"
    modsdk_dll = dist / "client/payload/BazaarModSdk.dll"
    preloader_dll = dist / "client/payload/BepInEx/patchers/BazaarPerfPreloader.dll"
    hub_dir = dist / "hub"

    for req_file in (launcher_dll, modsdk_dll, preloader_dll, hub_dir / "BazaarHub.exe", hub_dir / "BazaarHub.dll"):
        if not req_file.is_file():
            raise FileNotFoundError(
                f"缺少本地构建期注入产物 {req_file}，请先运行 bump_and_package.py --package"
            )

    preset_bytes = (json.dumps(deploy_preset, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    replace_exact = {
        "payload/BazaarLauncher.dll",
        "payload/BazaarModSdk.dll",
        "payload/BepInEx/patchers/BazaarPerfPreloader.dll",
        "payload/BepInEx/config/hub-presets.json",
        "BazaarHub/hub-presets.json",
    }

    out_zip.parent.mkdir(parents=True, exist_ok=True)
    tmp_zip = out_zip.with_name(out_zip.name + ".tmp")
    if tmp_zip.exists():
        tmp_zip.unlink()

    try:
        with zipfile.ZipFile(public_zip, "r") as zin, zipfile.ZipFile(
            tmp_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6
        ) as zout:
            for info in zin.infolist():
                norm_name = info.filename.replace("\\", "/")
                if norm_name in replace_exact or norm_name.startswith("BazaarHub/"):
                    continue
                zout.writestr(info, zin.read(info.filename))

            # 写入构建期注入版三客户端 DLL
            zout.write(launcher_dll, arcname="payload/BazaarLauncher.dll")
            zout.write(modsdk_dll, arcname="payload/BazaarModSdk.dll")
            zout.write(preloader_dll, arcname="payload/BepInEx/patchers/BazaarPerfPreloader.dll")

            # 写入构建期注入版自包含 BazaarHub 目录（剔除调试符号，确保无重复 hub-presets.json）
            for p in sorted(
                [x for x in hub_dir.rglob("*") if x.is_file()],
                key=lambda x: x.relative_to(hub_dir).as_posix(),
            ):
                if p.suffix.lower() in (".pdb", ".mdb"):
                    continue
                rel = p.relative_to(hub_dir).as_posix()
                if rel.lower() == "hub-presets.json":
                    continue
                zout.write(p, arcname=f"BazaarHub/{rel}")

            # 强制双保险写入两处外置 hub-presets.json
            zout.writestr("BazaarHub/hub-presets.json", preset_bytes)
            zout.writestr("payload/BepInEx/config/hub-presets.json", preset_bytes)

        validate_private_release_zip(tmp_zip)
        os.replace(tmp_zip, out_zip)
    except Exception:
        if tmp_zip.exists():
            try:
                tmp_zip.unlink()
            except OSError:
                pass
        raise

    print(
        f"[OK] Built private release zip {out_zip.name} "
        f"({out_zip.stat().st_size:,} B, SHA256={sha256_file(out_zip)}, embedded+external presets verified)"
    )
    return out_zip


def package_all(root: Path, steam_dir: Path | None, ensure_gamedata_zip_synced: bool = True) -> None:
    if ensure_gamedata_zip_synced:
        run_gamedata_zip_sync_gate(root)
    dist = root / "dist"
    deploy_preset = resolve_deploy_remote_preset()
    deploy_remote_url = resolve_deploy_remote_url()
    redact_list = [deploy_remote_url] if deploy_remote_url else []

    # 1. Build Release client plugins & preloader（仅本机存在 ~/.bazaar-deploy.json 时注入构建期默认反馈地址，Git 源码恒为空串零泄露）
    launcher_build_cmd = ["dotnet", "build", "src/BazaarLauncher/BazaarLauncher.csproj", "-c", "Release"]
    if deploy_remote_url:
        launcher_build_cmd.append(f"-p:BazaarDefaultRemoteUrl={deploy_remote_url}")
        print("[INFO] Injecting build-time BazaarDefaultRemoteUrl into BazaarLauncher & BazaarHub from ~/.bazaar-deploy.json (source untouched)")
    run_cmd(launcher_build_cmd, root, redact_tokens=redact_list)
    run_cmd(["dotnet", "build", "src/BazaarPerfPreloader/BazaarPerfPreloader.csproj", "-c", "Release"], root)

    # 2. Publish Win/Linux Server & BazaarHub (clean stale binaries & pdbs, preserve server/state & server/dump)
    srv_win = dist / "server"
    srv_win.mkdir(parents=True, exist_ok=True)
    for item in list(srv_win.iterdir()):
        if item.name not in ("state", "dump"):
            if item.is_dir():
                shutil.rmtree(item)
            else:
                item.unlink()
    run_cmd(
        [
            "dotnet", "publish", "src/BazaarServer/BazaarServer.csproj",
            "-c", "Release", "-r", "win-x64", "--self-contained", "true",
            "-p:DebugType=none", "-p:Deterministic=true", "-p:SatelliteResourceLanguages=zh-Hans",
            "-o", str(srv_win),
        ],
        root,
    )

    srv_lin = dist / "server-linux"
    if srv_lin.exists():
        shutil.rmtree(srv_lin)
    srv_lin.mkdir(parents=True, exist_ok=True)
    run_cmd(
        [
            "dotnet", "publish", "src/BazaarServer/BazaarServer.csproj",
            "-c", "Release", "-r", "linux-x64", "--self-contained", "false",
            "-p:DebugType=none", "-p:Deterministic=true", "-o", str(srv_lin),
        ],
        root,
    )

    hub_dir = dist / "hub"
    if hub_dir.exists():
        shutil.rmtree(hub_dir)
    hub_dir.mkdir(parents=True, exist_ok=True)
    hub_publish_cmd = [
        "dotnet", "publish", "src/BazaarHub/BazaarHub.csproj",
        "-c", "Release", "-r", "win-x64", "--self-contained", "true",
        "-p:DebugType=none", "-p:Deterministic=true", "-p:SatelliteResourceLanguages=zh-Hans",
        "-o", str(hub_dir),
    ]
    if deploy_remote_url:
        hub_publish_cmd.append(f"-p:BazaarDefaultRemoteUrl={deploy_remote_url}")
    oss_pub_url, oss_pubkey_b64 = resolve_oss_public_config(root)
    if oss_pub_url:
        hub_publish_cmd.append(f"-p:BazaarDefaultOssPublicUrl={oss_pub_url}")
    if oss_pubkey_b64:
        hub_publish_cmd.append(f"-p:BazaarOssManifestPublicKeyB64={oss_pubkey_b64}")
    if oss_pub_url or oss_pubkey_b64:
        print("[INFO] Injecting build-time OSS public URL & ECDSA verify key into BazaarHub from tools/oss.local.json (zero secrets)")
    run_cmd(hub_publish_cmd, root, redact_tokens=redact_list)

    # 2b. 若本机存在 ~/.bazaar-deploy.json，生成外置 hub-presets.json 写入非 Git 追踪的发布目录与本机运行目录
    #     （严禁写入受 Git 追踪的 dist/client/payload/，且不在日志输出具体 IP/URL，100% 守住公开仓零泄露门禁）
    if deploy_preset is not None:
        write_hub_preset_file(hub_dir / "hub-presets.json", deploy_preset)
        local_app_data = os.environ.get("LOCALAPPDATA")
        if local_app_data:
            write_hub_preset_file(Path(local_app_data) / "BazaarHub" / "hub-presets.json", deploy_preset)
        print("[OK] Generated external hub-presets.json for dist/hub and LOCALAPPDATA (git-tracked payload untouched)")
    else:
        print("[INFO] No ~/.bazaar-deploy.json remote target found; skipping external hub-presets.json injection")

    # 3. Sync client DLLs to dist/client/payload, dist/TheBazaar-自建服客户端, and local Steam dir
    src_launcher = root / "src/BazaarLauncher/bin/Release/netstandard2.1/BazaarLauncher.dll"
    src_modsdk = root / "src/BazaarLauncher/bin/Release/netstandard2.1/BazaarModSdk.dll"
    src_preloader = root / "src/BazaarPerfPreloader/bin/Release/netstandard2.1/BazaarPerfPreloader.dll"

    payload_dir = dist / "client/payload"
    (payload_dir / "BepInEx/patchers").mkdir(parents=True, exist_ok=True)
    shutil.copy2(src_launcher, payload_dir / "BazaarLauncher.dll")
    shutil.copy2(src_modsdk, payload_dir / "BazaarModSdk.dll")
    shutil.copy2(src_preloader, payload_dir / "BepInEx/patchers/BazaarPerfPreloader.dll")
    print("[OK] Synced dist/client/payload")

    client_pkg_dir = dist / "TheBazaar-自建服客户端"
    if client_pkg_dir.is_dir():
        c_pay = client_pkg_dir / "payload"
        (c_pay / "BepInEx/patchers").mkdir(parents=True, exist_ok=True)
        shutil.copy2(src_launcher, c_pay / "BazaarLauncher.dll")
        shutil.copy2(src_modsdk, c_pay / "BazaarModSdk.dll")
        shutil.copy2(src_preloader, c_pay / "BepInEx/patchers/BazaarPerfPreloader.dll")
        src_hist_pack = dist / "data/historical_cards.pack"
        if src_hist_pack.is_file():
            (c_pay / "BepInEx/data").mkdir(parents=True, exist_ok=True)
            shutil.copy2(src_hist_pack, c_pay / "BepInEx/data/historical_cards.pack")
        if deploy_preset is not None:
            write_hub_preset_file(c_pay / "BepInEx/config/hub-presets.json", deploy_preset)

        c_hub = client_pkg_dir / "BazaarHub"
        if c_hub.exists():
            shutil.rmtree(c_hub)
        c_hub.mkdir(parents=True, exist_ok=True)
        for item in hub_dir.rglob("*"):
            if item.is_file() and item.suffix.lower() not in (".pdb", ".mdb"):
                dst_item = c_hub / item.relative_to(hub_dir)
                dst_item.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(item, dst_item)

        # 同步根目录 README，并彻底清理已下线的旧批处理脚本（统一直接双击 BazaarHub\BazaarHub.exe）
        src_readme = dist / "client" / "README.md"
        if src_readme.is_file():
            shutil.copy2(src_readme, client_pkg_dir / "README.md")
        for legacy_bat in ("启动大巴扎.bat", "install.bat", "启动本地单机版.bat"):
            legacy_path = client_pkg_dir / legacy_bat
            if legacy_path.is_file():
                legacy_path.unlink()
        print("[OK] Synced dist/TheBazaar-自建服客户端")

        # Rebuild client zip
        zip_tmp = dist / "TheBazaar-自建服客户端.zip.tmp"
        zip_dst = dist / "TheBazaar-自建服客户端.zip"
        if zip_tmp.exists():
            zip_tmp.unlink()
        with zipfile.ZipFile(zip_tmp, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
            for p in sorted([x for x in client_pkg_dir.rglob("*") if x.is_file()], key=lambda x: x.relative_to(client_pkg_dir).as_posix()):
                zf.write(p, arcname=p.relative_to(client_pkg_dir).as_posix())
        os.replace(zip_tmp, zip_dst)
        print(f"[OK] Rebuilt {zip_dst.name} ({zip_dst.stat().st_size:,} B, SHA256={sha256_file(zip_dst)})")

    # 4. Rebuild dist/bazaar-server.tar.gz with POSIX 0755 on ./BazaarServer
    tar_tmp = dist / "bazaar-server.tar.gz.tmp"
    tar_dst = dist / "bazaar-server.tar.gz"
    if tar_tmp.exists():
        tar_tmp.unlink()
    with tarfile.open(tar_tmp, "w:gz", compresslevel=6) as tf:
        root_ti = tarfile.TarInfo(name="./")
        root_ti.type = tarfile.DIRTYPE
        root_ti.mode = 0o755
        tf.addfile(root_ti)
        for p in sorted(srv_lin.rglob("*"), key=lambda x: x.relative_to(srv_lin).as_posix()):
            rel = p.relative_to(srv_lin).as_posix()
            ti = tf.gettarinfo(str(p), arcname=f"./{rel}")
            if p.is_dir():
                ti.mode = 0o755
                tf.addfile(ti)
            else:
                ti.mode = 0o755 if (rel == "BazaarServer" or rel.endswith(".sh")) else 0o644
                with p.open("rb") as f:
                    tf.addfile(ti, f)
    os.replace(tar_tmp, tar_dst)
    print(f"[OK] Rebuilt {tar_dst.name} ({tar_dst.stat().st_size:,} B, SHA256={sha256_file(tar_dst)})")

    # 5. Install into local Steam client if available (preserving config)
    if steam_dir is not None:
        bep = steam_dir / "BepInEx"
        if bep.is_dir():
            (bep / "plugins").mkdir(parents=True, exist_ok=True)
            (bep / "patchers").mkdir(parents=True, exist_ok=True)
            shutil.copy2(src_launcher, bep / "plugins/BazaarLauncher.dll")
            shutil.copy2(src_modsdk, bep / "plugins/BazaarModSdk.dll")
            shutil.copy2(src_preloader, bep / "patchers/BazaarPerfPreloader.dll")
            src_hist_pack = dist / "data/historical_cards.pack"
            if src_hist_pack.is_file():
                (bep / "data").mkdir(parents=True, exist_ok=True)
                shutil.copy2(src_hist_pack, bep / "data/historical_cards.pack")
            if deploy_preset is not None:
                write_hub_preset_file(bep / "config/hub-presets.json", deploy_preset)
            print("[OK] Installed latest client DLLs to local Steam BepInEx (config preserved)")


def verify_all(root: Path, steam_dir: Path | None) -> None:
    dist = root / "dist"
    errors: list[str] = []

    def check(label: str, actual, expected):
        if actual != expected:
            msg = f"[FAIL] {label}: actual={actual} != expected={expected}"
            print(msg)
            errors.append(msg)
        else:
            print(f"[PASS] {label}: {actual}")

    ref_launcher = sha256_file(root / "src/BazaarLauncher/bin/Release/netstandard2.1/BazaarLauncher.dll")
    ref_modsdk = sha256_file(root / "src/BazaarLauncher/bin/Release/netstandard2.1/BazaarModSdk.dll")
    ref_preloader = sha256_file(root / "src/BazaarPerfPreloader/bin/Release/netstandard2.1/BazaarPerfPreloader.dll")
    ref_hub_dll = sha256_file(dist / "hub/BazaarHub.dll")
    ref_srv_lin_dll = sha256_file(dist / "server-linux/BazaarServer.dll")
    ref_core_dll = sha256_file(dist / "server/BazaarCore.dll")

    check("payload/BazaarLauncher.dll", sha256_file(dist / "client/payload/BazaarLauncher.dll"), ref_launcher)
    check("payload/BazaarModSdk.dll", sha256_file(dist / "client/payload/BazaarModSdk.dll"), ref_modsdk)
    check("payload/.../BazaarPerfPreloader.dll", sha256_file(dist / "client/payload/BepInEx/patchers/BazaarPerfPreloader.dll"), ref_preloader)
    check("dist/server/BazaarServer.dll present", (dist / "server/BazaarServer.dll").is_file() and (dist / "server/BazaarServer.dll").stat().st_size > 0, True)
    check("dist/server self-contained hostfxr.dll", (dist / "server/hostfxr.dll").is_file(), True)
    check("dist/server self-contained coreclr.dll", (dist / "server/coreclr.dll").is_file(), True)
    check("dist/hub self-contained hostfxr.dll", (dist / "hub/hostfxr.dll").is_file(), True)
    check("dist/hub self-contained coreclr.dll", (dist / "hub/coreclr.dll").is_file(), True)
    check("git-tracked payload/hub-presets.json absent", (dist / "client/payload/hub-presets.json").exists(), False)
    check("git-tracked payload/BepInEx/config/hub-presets.json absent", (dist / "client/payload/BepInEx/config/hub-presets.json").exists(), False)
    has_deploy_preset = resolve_deploy_remote_preset() is not None
    if has_deploy_preset:
        check("dist/hub/hub-presets.json present", (dist / "hub/hub-presets.json").is_file(), True)
    check("Win vs Linux BazaarCore.dll", sha256_file(dist / "server-linux/BazaarCore.dll"), ref_core_dll)
    check("dist/server/state/bazaar.db absent", (dist / "server/state/bazaar.db").exists(), False)

    if steam_dir is not None and (steam_dir / "BepInEx").is_dir():
        check("Steam/plugins/BazaarLauncher.dll", sha256_file(steam_dir / "BepInEx/plugins/BazaarLauncher.dll"), ref_launcher)
        check("Steam/plugins/BazaarModSdk.dll", sha256_file(steam_dir / "BepInEx/plugins/BazaarModSdk.dll"), ref_modsdk)
        check("Steam/patchers/BazaarPerfPreloader.dll", sha256_file(steam_dir / "BepInEx/patchers/BazaarPerfPreloader.dll"), ref_preloader)

    with tarfile.open(dist / "bazaar-server.tar.gz", "r:gz") as tf:
        members = {m.name: m for m in tf.getmembers()}
        check("tar ./BazaarServer mode", oct(members["./BazaarServer"].mode), "0o755")
        check("tar ./BazaarServer.dll", sha256_bytes(tf.extractfile("./BazaarServer.dll").read()), ref_srv_lin_dll)
        check("tar pdb count", len([n for n in members if n.lower().endswith(".pdb")]), 0)

    zip_path = dist / "TheBazaar-自建服客户端.zip"
    if zip_path.is_file():
        with zipfile.ZipFile(zip_path, "r") as zf:
            names = set(zf.namelist())
            check("zip payload/BazaarLauncher.dll", sha256_bytes(zf.read("payload/BazaarLauncher.dll")), ref_launcher)
            check("zip payload/BazaarModSdk.dll", sha256_bytes(zf.read("payload/BazaarModSdk.dll")), ref_modsdk)
            check("zip payload/.../BazaarPerfPreloader.dll", sha256_bytes(zf.read("payload/BepInEx/patchers/BazaarPerfPreloader.dll")), ref_preloader)
            check("zip BazaarHub/BazaarHub.exe present", "BazaarHub/BazaarHub.exe" in names, True)
            check("zip BazaarHub/BazaarHub.dll", sha256_bytes(zf.read("BazaarHub/BazaarHub.dll")), ref_hub_dll)
            check("zip BazaarHub/hostfxr.dll", "BazaarHub/hostfxr.dll" in names, True)
            check("zip BazaarHub/coreclr.dll", "BazaarHub/coreclr.dll" in names, True)
            if has_deploy_preset:
                check("zip BazaarHub/hub-presets.json present", "BazaarHub/hub-presets.json" in names, True)
                check("zip payload/BepInEx/config/hub-presets.json present", "payload/BepInEx/config/hub-presets.json" in names, True)
            check("zip README.md present", "README.md" in names, True)
            check("zip legacy 启动大巴扎.bat absent", "启动大巴扎.bat" in names, False)
            check("zip legacy install.bat absent", "install.bat" in names, False)
            check("zip legacy 启动本地单机版.bat absent", "启动本地单机版.bat" in names, False)
            check("zip .bat count", len([n for n in names if n.lower().endswith(".bat")]), 0)

    # Loopback smoke test (强制屏蔽系统 DOTNET_ROOT 验证 Windows 自包含零运行时依赖)
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]

    tmp_root = Path(tempfile.mkdtemp(prefix="bazaar_release_smoke_"))
    (tmp_root / "state").mkdir()
    (tmp_root / "mods").mkdir()
    fake_dotnet_root = tmp_root / "no_system_dotnet"
    env = os.environ.copy()
    env.pop("DOTNET_ROOT(x86)", None)
    env.update({
        "BAZAAR_BIND": "127.0.0.1",
        "BAZAAR_PORT": str(port),
        "BAZAAR_DATA": str(dist / "data"),
        "BAZAAR_STATE": str(tmp_root / "state"),
        "BAZAAR_MODS": str(tmp_root / "mods"),
        "BAZAAR_CLIENT_PAYLOAD": str(dist / "client/payload"),
        "DOTNET_ROOT": str(fake_dotnet_root),
        "DOTNET_MULTILEVEL_LOOKUP": "0",
        "DOTNET_NOLOGO": "1",
    })

    proc = None
    try:
        with (tmp_root / "out.log").open("wb") as out_f, (tmp_root / "err.log").open("wb") as err_f:
            proc = subprocess.Popen(
                [str(dist / "server/BazaarServer.exe")],
                cwd=str(dist / "server"),
                env=env,
                stdout=out_f,
                stderr=err_f,
            )
            base = f"http://127.0.0.1:{port}"
            health = None
            for _ in range(60):
                if proc.poll() is not None:
                    raise RuntimeError(f"Smoke server exited early ({proc.returncode})")
                try:
                    with urllib.request.urlopen(f"{base}/healthz", timeout=5) as r:
                        health = json.loads(r.read().decode("utf-8"))
                        break
                except Exception:
                    time.sleep(0.5)
            if health is None:
                raise RuntimeError("Smoke test timed out waiting for /healthz")

            check("/healthz ok", health.get("ok"), True)
            check("/healthz leechesStartingTier", health.get("leechesStartingTier"), "Silver")
            if (health.get("hero8Items") or 0) < 187:
                errors.append(f"[FAIL] /healthz hero8Items={health.get('hero8Items')} < 187")
            else:
                print(f"[PASS] /healthz hero8Items: {health.get('hero8Items')}")

            with urllib.request.urlopen(f"{base}/api/client-update/manifest", timeout=5) as r:
                manifest = json.loads(r.read().decode("utf-8"))
            files_map = {(f.get("targetPath") or "").replace("\\", "/"): f for f in manifest.get("files", [])}
            check("manifest BazaarLauncher.dll", (files_map.get("BepInEx/plugins/BazaarLauncher.dll", {}).get("sha256") or "").upper(), ref_launcher)
            check("manifest BazaarModSdk.dll", (files_map.get("BepInEx/plugins/BazaarModSdk.dll", {}).get("sha256") or "").upper(), ref_modsdk)
            check("manifest BazaarPerfPreloader.dll", (files_map.get("BepInEx/patchers/BazaarPerfPreloader.dll", {}).get("sha256") or "").upper(), ref_preloader)
    finally:
        if proc is not None and proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=5)
        shutil.rmtree(tmp_root, ignore_errors=True)

    if errors:
        raise RuntimeError("校验未通过:\n" + "\n".join(errors))
    print("[PASS] 全量哈希校验与回环冒烟自检通过！")


def main() -> int:
    parser = argparse.ArgumentParser(description="The Bazaar 自建服发版打包与校验脚本")
    parser.add_argument("--bump", help="升级全端版本号，例如 17.0")
    parser.add_argument("--package", action="store_true", help="编译发布全端产物、重建压缩包并安装到本机 Steam 目录")
    parser.add_argument("--verify", action="store_true", help="执行全量 SHA-256 交叉校验与本地回环冒烟自检")
    parser.add_argument(
        "--build-private-release-zip",
        action="store_true",
        help="以脱敏后的 GitHub 公开包为基底，注入构建期版 DLL 与双处 hub-presets.json 生成私域 QQ 群/夸克完整包",
    )
    parser.add_argument("--version", help="配合 --build-private-release-zip 使用的版本号（默认读 Directory.Build.props）")
    parser.add_argument("--public-zip", help="可选：显式指定基底公开包 TheBazaar-SelfHosted-Full-v<X.Y>.zip 路径")
    parser.add_argument("--out-zip", help="可选：显式指定输出私域完整包 大盗扎-win版-v<X.Y>.zip 路径")
    parser.add_argument("--steam-dir", help="显式指定本机 Steam 游戏目录（默认自动探测或读取 BAZAAR_STEAM_DIR）")
    parser.add_argument("--no-steam", action="store_true", help="跳过本机 Steam 客户端同步安装")
    parser.add_argument("--skip-compat-doctor", action="store_true", help="仅限特殊离线调试时跳过前置 compat_doctor --strict 门禁")
    args = parser.parse_args()

    root = find_repo_root()
    steam_dir = None if args.no_steam else detect_steam_dir(args.steam_dir)

    gamedata_zip_synced = False
    if args.package:
        run_gamedata_zip_sync_gate(root)
        gamedata_zip_synced = True

    if (args.bump or args.package or args.verify) and not args.skip_compat_doctor:
        run_architecture_gate(root)

    if args.bump:
        bump_version(root, args.bump)
    if args.package:
        package_all(root, steam_dir, ensure_gamedata_zip_synced=not gamedata_zip_synced)
    if args.verify:
        verify_all(root, steam_dir)
    if args.build_private_release_zip:
        ver = (args.version or read_current_version(root)).strip().lstrip("vV")
        pub_zip = Path(args.public_zip) if args.public_zip else (
            root / "dist" / "github-release" / f"TheBazaar-SelfHosted-Full-v{ver}.zip"
        )
        out_zip = Path(args.out_zip) if args.out_zip else (
            root / "dist" / f"release-v{ver}" / f"大盗扎-win版-v{ver}.zip"
        )
        build_private_release_zip(root, pub_zip, out_zip)
    return 0


if __name__ == "__main__":
    sys.exit(main())
