#!/usr/bin/env python3
"""
The Bazaar（大盗扎）双端发版大包 QQ 群直发流水线脚本（100% 脱敏，全配置从 ~/.bazaar-deploy.json 读取）。

职责：
1. 自动定位（或显式指定）本次发版的安卓 Lite 壳包 `大盗扎-安卓-v<ver>.apk` 与 PC 完整包 `大盗扎-win版-v<ver>.zip`；
2. 逐个通过 `scp`（`BatchMode=yes` + `stdin=DEVNULL`）上传至远端群机器人 `/opt/bazaar-group-bot/data/outbound/`；
3. 调用远端本机 `send_outbound_with_progress.py --cleanup` 经 QQ 官方 v2 分片直传通道发送至 QQ 群并实时打印进度；
4. 发送完成后核验返回结果并确认云端 `outbound/` 无临时文件残留。
"""

from __future__ import annotations

import argparse
import ipaddress
import json
import shlex
import subprocess
import sys
import time
import urllib.request
import zipfile
from pathlib import Path
from urllib.parse import urlparse


REQUIRED_PC_PRESET_ENTRIES = (
    "BazaarHub/hub-presets.json",
    "payload/BepInEx/config/hub-presets.json",
)


def find_repo_root() -> Path:
    here = Path(__file__).resolve()
    for p in [here] + list(here.parents):
        if (p / "Bazaar.sln").is_file() and (p / "Directory.Build.props").is_file():
            return p
    return Path.cwd().resolve()


def normalize_version(ver: str) -> str:
    v = ver.strip()
    if v.lower().startswith("v"):
        v = v[1:].strip()
    if not v:
        raise ValueError("版本号不能为空")
    return v


def run_stream(cmd: list[str], desc: str) -> str:
    print(f"[RUN] {desc}: {' '.join(cmd)}", flush=True)
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    lines: list[str] = []
    assert proc.stdout is not None
    for line in proc.stdout:
        print(line, end="", flush=True)
        lines.append(line)
    rc = proc.wait()
    output = "".join(lines)
    if rc != 0:
        raise RuntimeError(f"{desc} 失败 (exit={rc})")
    return output


def _is_valid_non_loopback_remote_url(raw_url: str) -> bool:
    clean = (raw_url or "").strip()
    if not clean:
        return False
    parsed = urlparse(clean)
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        return False
    host = parsed.hostname.strip().lower().strip("[]")
    if host in ("localhost", "127.0.0.1", "::1", "0.0.0.0", "::"):
        return False
    try:
        ip = ipaddress.ip_address(host)
        if ip.is_loopback or ip.is_unspecified:
            return False
    except ValueError:
        pass
    return True


def validate_pc_release_zip_for_qq_group(win_zip_path: Path, ver: str = "") -> None:
    """
    发群前硬门禁：
    禁止把 GitHub 公开脱敏包直接发给 QQ 群！待上传的 大盗扎-win版-v*.zip 必须同时包含
    BazaarHub/hub-presets.json 与 payload/BepInEx/config/hub-presets.json，且两处均包含
    enabled != false 的非空非回环 HTTP/HTTPS url；缺任一项立即中止上传。
    """
    if not win_zip_path.is_file():
        raise FileNotFoundError(f"缺少 PC 完整发布包: {win_zip_path}")

    with zipfile.ZipFile(win_zip_path, "r") as zf:
        names = set(zf.namelist())
        missing = [entry for entry in REQUIRED_PC_PRESET_ENTRIES if entry not in names]
        if missing:
            ver_hint = ver or "<X.Y>"
            raise RuntimeError(
                f"[GATE BLOCK] 待发群 PC 包 {win_zip_path.name} 缺少必需云端反馈预设: {', '.join(missing)}！\n"
                f"严禁直接将 GitHub 公开脱敏包发到 QQ 群。请先执行：\n"
                f"  python .agents/skills/bazaar-release-pipeline/scripts/bump_and_package.py "
                f"--build-private-release-zip --version {ver_hint}"
            )

        for entry in REQUIRED_PC_PRESET_ENTRIES:
            try:
                data = json.loads(zf.read(entry).decode("utf-8-sig"))
            except Exception as ex:
                raise RuntimeError(f"[GATE BLOCK] {win_zip_path.name} 内 {entry} 不是合法 JSON: {ex}") from ex
            remote = data.get("defaultRemote") if isinstance(data, dict) else None
            if not isinstance(remote, dict):
                raise RuntimeError(f"[GATE BLOCK] {win_zip_path.name} 内 {entry} 缺少 defaultRemote 对象")
            if remote.get("enabled") is False:
                raise RuntimeError(f"[GATE BLOCK] {win_zip_path.name} 内 {entry} 显式禁用了 defaultRemote")
            raw_url = str(remote.get("url") or "").strip()
            if not _is_valid_non_loopback_remote_url(raw_url):
                raise RuntimeError(
                    f"[GATE BLOCK] {win_zip_path.name} 内 {entry} 的 defaultRemote.url 为空、非法或指向回环地址"
                )

    print(
        f"[GATE PASS] {win_zip_path.name} 发群前硬校验通过"
        f"（2/2 hub-presets.json 均存在且含有效非回环云端地址）",
        flush=True,
    )


def validate_oss_release_published(repo_root: Path, ver: str, channel: str = "stable") -> None:
    """
    发群前阿里云 OSS 硬门禁（机械防漏锁）：
    只要本机存在 tools/oss.local.json（已配置在线更新 OSS），在向 QQ 群直发双包前强制核验
    线上 {publicBaseUrl}/public/releases/{channel}/latest.json 的 version == ver，
    彻底杜绝“发完群包和公告却忘了推阿里云 OSS 导致大厅检查更新看不到新版”的事故。
    """
    oss_cfg_path = repo_root / "tools" / "oss.local.json"
    if not oss_cfg_path.is_file():
        return
    try:
        oss_cfg = json.loads(oss_cfg_path.read_text(encoding="utf-8-sig"))
    except Exception as ex:
        raise RuntimeError(f"[GATE BLOCK] 读取 tools/oss.local.json 失败: {ex}") from ex

    public_base = str(oss_cfg.get("publicBaseUrl") or "").strip().rstrip("/")
    if not public_base:
        bucket = str(oss_cfg.get("bucket") or "").strip()
        endpoint = str(oss_cfg.get("endpoint") or "").strip().removeprefix("https://").removeprefix("http://").strip("/")
        if bucket and endpoint:
            public_base = f"https://{bucket}.{endpoint}"
    if not public_base:
        return

    manifest_url = f"{public_base}/public/releases/{channel}/latest.json?ts={int(time.time())}"
    try:
        req = urllib.request.Request(manifest_url, headers={"Cache-Control": "no-cache"})
        with urllib.request.urlopen(req, timeout=15) as resp:
            payload = json.loads(resp.read().decode("utf-8-sig"))
    except Exception as ex:
        raise RuntimeError(
            f"[GATE BLOCK] 无法核验阿里云 OSS 线上最新清单（{manifest_url}）: {ex}\n"
            f"请先完成阿里云 OSS 增量发布：\n"
            f"  python -u tools/publish_oss.py --version {ver} --channel {channel} --notes \"<更新摘要>\""
        ) from ex

    live_ver = normalize_version(str(payload.get("version") or "")) if payload.get("version") else ""
    if live_ver != ver:
        raise RuntimeError(
            f"[GATE BLOCK] 阿里云 OSS 线上版本仍为 v{live_ver or '未知'}，尚未发布目标版本 v{ver}！\n"
            f"严禁在未推阿里云 OSS 的情况下直接发 QQ 群包（否则玩家大厅点「检查更新」看不到新版）。\n"
            f"请先执行：\n"
            f"  python -u tools/publish_oss.py --version {ver} --channel {channel} --notes \"<更新摘要>\""
        )

    print(
        f"[GATE PASS] 阿里云 OSS 在线更新硬校验通过（线上 {channel}/latest.json 已为 v{live_ver}）",
        flush=True,
    )


def resolve_default_artifacts(repo_root: Path, ver: str) -> tuple[Path, Path]:
    rel_dir = repo_root / "dist" / f"release-v{ver}"
    apk_candidates = [
        rel_dir / f"大盗扎-安卓-v{ver}.apk",
        repo_root.parent / "thebazaar-android" / "build" / f"release-v{ver}" / f"大盗扎-安卓-v{ver}.apk",
    ]
    # 严禁回退到 GitHub 公开脱敏包（dist/github-release/TheBazaar-SelfHosted-Full-*.zip 不含 hub-presets.json）
    win_path = rel_dir / f"大盗扎-win版-v{ver}.zip"
    apk_path = next((p for p in apk_candidates if p.is_file()), apk_candidates[0])
    return apk_path, win_path


def main() -> int:
    ap = argparse.ArgumentParser(description="将大盗扎双端发版包（安卓 Lite APK + PC 完整包）直传到 QQ 群")
    ap.add_argument("--version", required=True, help="发版版本号（如 16.7 或 v16.7）")
    ap.add_argument("--config", default=str(Path.home() / ".bazaar-deploy.json"), help="本机私有 SSH 部署配置路径")
    ap.add_argument("--apk", default="", help="可选：显式指定安卓 Lite APK 本地路径")
    ap.add_argument("--win-zip", default="", help="可选：显式指定 PC 完整 ZIP 本地路径")
    ap.add_argument("--skip-apk", action="store_true", help="仅发送 PC 完整包")
    ap.add_argument("--skip-win", action="store_true", help="仅发送安卓 Lite APK")
    ap.add_argument("--skip-oss-check", action="store_true", help="紧急跳过发群前阿里云 OSS 线上版本硬校验")
    ap.add_argument("--oss-channel", default="stable", help="校验阿里云 OSS 清单渠道（默认 stable）")
    ap.add_argument("--bot-root", default="/opt/bazaar-group-bot", help="云端群机器人安装根目录")
    args = ap.parse_args()

    ver = normalize_version(args.version)
    cfg_path = Path(args.config)
    if not cfg_path.is_file():
        print(f"[SKIP] 未找到本机私有部署配置: {cfg_path}", flush=True)
        return 2

    cfg = json.loads(cfg_path.read_text(encoding="utf-8"))
    host = cfg["host"]
    port = int(cfg.get("port", 22))
    user = cfg["user"]
    key_file = cfg["identityFile"]
    bot_root = str(cfg.get("groupBotRoot") or args.bot_root).rstrip("/")
    outbound_dir = f"{bot_root}/data/outbound"
    sender_script = f"{bot_root}/deploy/send_outbound_with_progress.py"

    repo_root = find_repo_root()
    if not args.skip_oss_check:
        validate_oss_release_published(repo_root, ver, channel=args.oss_channel)
    default_apk, default_win = resolve_default_artifacts(repo_root, ver)

    queue: list[tuple[Path, str, str]] = []
    if not args.skip_apk:
        apk_path = Path(args.apk).resolve() if args.apk else default_apk.resolve()
        if not apk_path.is_file():
            raise FileNotFoundError(f"缺少安卓成品 APK: {apk_path}")
        queue.append((apk_path, f"v{ver}-android-lite.apk", f"大盗扎-安卓-v{ver}.apk"))
    if not args.skip_win:
        win_path = Path(args.win_zip).resolve() if args.win_zip else default_win.resolve()
        if not win_path.is_file():
            raise FileNotFoundError(
                f"缺少私域 PC 完整发布包: {win_path}（请先执行 bump_and_package.py --build-private-release-zip --version {ver}）"
            )
        validate_pc_release_zip_for_qq_group(win_path, ver)
        queue.append((win_path, f"v{ver}-pc-full.zip", f"大盗扎-win版-v{ver}.zip"))

    if not queue:
        print("[WARN] 未选择任何待发送文件。", flush=True)
        return 0

    ssh_opts = [
        "-i",
        key_file,
        "-o",
        "BatchMode=yes",
        "-o",
        "ConnectTimeout=15",
        "-o",
        "ServerAliveInterval=15",
        "-o",
        "ServerAliveCountMax=4",
    ]
    ssh_base = ["ssh", "-n", "-p", str(port), *ssh_opts, f"{user}@{host}"]
    scp_base = ["scp", "-P", str(port), *ssh_opts]

    run_stream(ssh_base + [f"mkdir -p {shlex.quote(outbound_dir)}"], "确保云端 outbound 目录存在")

    for idx, (local_path, remote_name, display_name) in enumerate(queue, start=1):
        size_mb = local_path.stat().st_size / (1024 * 1024)
        print(f"\n[{idx}/{len(queue)}] 准备发送 {display_name} ({size_mb:.2f} MB)...", flush=True)
        remote_target = f"{user}@{host}:{outbound_dir}/{remote_name}"
        run_stream(scp_base + [str(local_path), remote_target], f"SCP 上传 {display_name}")

        send_cmd = (
            f"python3 -u {shlex.quote(sender_script)} "
            f"--server-file {shlex.quote(remote_name)} "
            f"--filename {shlex.quote(display_name)} --cleanup"
        )
        out = run_stream(ssh_base + [send_cmd], f"QQ 分片直发 {display_name}")
        if '"ok": true' not in out.lower() and '"sent": true' not in out.lower():
            raise RuntimeError(f"{display_name} 分片发送未确认成功，请核查输出日志！")
        print(f"[PASS] {display_name} 已成功直发 QQ 群并完成云端临时文件清理！", flush=True)

    run_stream(
        ssh_base + [f"ls -la {shlex.quote(outbound_dir)}"],
        "复核云端 outbound 目录无残留",
    )
    print(f"\n[ALL PASS] v{ver} 双端成品包 QQ 群直发全流程完成！", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
