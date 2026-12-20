#!/usr/bin/env python3
"""
The Bazaar 自建服远端 Linux 自动热更脚本（100% 脱敏，所有环境参数从 ~/.bazaar-deploy.json 读取）。

执行流程：
1. 读取本机私有配置文件 ~/.bazaar-deploy.json（或 --config 指定路径）；
2. 在远端备份 state/bazaar.db 至 <installRoot>/backups/；
3. 上传 dist/bazaar-server.tar.gz 与最新客户端热更载荷（BazaarLauncher.dll / BazaarModSdk.dll / BepInEx/patchers/BazaarPerfPreloader.dll）；
4. 按配置同步 dist/data/ 增量数据文件（及可选 GameData.db / ghost_pool_balanced.jsonl）；
5. 停止 systemd 服务 → 清理旧 wwwroot/ 与 *.pdb → 解压新服务端 → 清理历史废弃 7 个 JSON → 重启服务；
6. 校验远端 /healthz（ok=true, hero8Items>=187, leechesStartingTier=Silver）与 /api/client-update/manifest 哈希一致。
"""

import argparse
import hashlib
import json
import shlex
import subprocess
import sys
import tarfile
import tempfile
import time
from datetime import datetime
from pathlib import Path


LEGACY_JSONS = [
    "cards.json",
    "monsters.json",
    "levelups.json",
    "gamemodes.json",
    "seasons.json",
    "challenges.json",
    "tooltips.json",
]

# 与安卓端 build_companion_runtime.py::sample_names 严格对齐的内置样例 Mod 白名单；
# 仅增量更新白名单内样例目录，绝不删除远端 <installRoot>/mods/ 下玩家自建或社区导入的 Mod。
BUILTIN_SAMPLE_MODS = [
    "clockwork-forge",
    "mirror-world",
    "wonderland-expeditions",
]


def compute_dir_sha256(mod_dir: Path) -> str:
    """计算单个 Mod 目录内全部有效文件的确定性 SHA-256（跨平台忽略 .DS_Store / __pycache__ / 同步标记文件）。"""
    h = hashlib.sha256()
    files = sorted(
        (
            p for p in mod_dir.rglob("*")
            if p.is_file()
            and p.name not in {".DS_Store", ".builtin_sync_sha256"}
            and "__pycache__" not in p.parts
        ),
        key=lambda p: p.relative_to(mod_dir).as_posix().lower(),
    )
    for f in files:
        rel = f.relative_to(mod_dir).as_posix()
        h.update(rel.encode("utf-8"))
        h.update(b"\0")
        with f.open("rb") as fp:
            for chunk in iter(lambda: fp.read(65536), b""):
                h.update(chunk)
        h.update(b"\0")
    return h.hexdigest().upper()


def pack_mod_dir_tgz(mod_dir: Path, out_tgz: Path) -> None:
    """将单个内置样例 Mod 目录打包为 tar.gz（排除临时缓存文件与同步标记文件）。"""
    with tarfile.open(out_tgz, "w:gz") as tf:
        for f in sorted(
            (
                p for p in mod_dir.rglob("*")
                if p.is_file()
                and p.name not in {".DS_Store", ".builtin_sync_sha256"}
                and "__pycache__" not in p.parts
            ),
            key=lambda p: p.relative_to(mod_dir).as_posix(),
        ):
            arcname = f.relative_to(mod_dir).as_posix()
            tf.add(f, arcname=arcname, recursive=False)


def find_repo_root() -> Path:
    here = Path(__file__).resolve()
    for p in [here] + list(here.parents):
        if (p / "Bazaar.sln").is_file() and (p / "Directory.Build.props").is_file():
            return p
    return Path.cwd().resolve()


def sha256_file(p: Path) -> str:
    h = hashlib.sha256()
    with p.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def run_capture(cmd: list[str]) -> str:
    print(f"[RUN] {' '.join(cmd)}", flush=True)
    res = subprocess.run(
        cmd,
        stdin=subprocess.DEVNULL,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if res.stdout.strip():
        print(res.stdout.strip(), flush=True)
    if res.returncode != 0:
        if res.stderr.strip():
            print(res.stderr.strip(), file=sys.stderr, flush=True)
        raise RuntimeError(f"命令失败 (exit={res.returncode})")
    return res.stdout


def main() -> int:
    parser = argparse.ArgumentParser(description="远端 Linux 自建服热更与健康校验脚本")
    parser.add_argument("--config", default=str(Path.home() / ".bazaar-deploy.json"), help="本机私有部署配置路径")
    parser.add_argument("--tag", default="", help="本次发版标签（用于备份命名）")
    parser.add_argument("--sync-gamedata", action="store_true", help="强制同步 GameData.db（大文件 ~45MB）")
    parser.add_argument("--sync-ghosts", action="store_true", help="强制同步 ghost_pool_balanced.jsonl（大文件 ~68MB）")
    parser.add_argument("--skip-builtin-mods", action="store_true", help="跳过同步内置样例 Mod（mods/mirror-world / clockwork-forge 等）")
    parser.add_argument("--remove-retired-mod", action="append", default=[], help="可选：显式清理已退休的官方内置样例 Mod 目录名（仅删指定目录）")
    args = parser.parse_args()

    cfg_path = Path(args.config)
    if not cfg_path.is_file():
        print(f"[SKIP] 未找到本机私有部署配置: {cfg_path}")
        return 2

    cfg = json.loads(cfg_path.read_text(encoding="utf-8"))
    host = cfg["host"]
    port = int(cfg.get("port", 22))
    user = cfg["user"]
    key_file = cfg["identityFile"]
    install_root = cfg["installRoot"].rstrip("/")
    payload_subdir = cfg.get("payloadSubdir", "payload").strip("/")
    service_name = cfg.get("serviceName", "bazaar")
    health_url = cfg.get("healthUrl", "http://127.0.0.1:8080/healthz")
    sync_gamedata = args.sync_gamedata or bool(cfg.get("syncGameData", False))
    sync_ghosts = args.sync_ghosts or bool(cfg.get("syncGhosts", False))
    sync_builtin_mods = (not args.skip_builtin_mods) and bool(cfg.get("syncBuiltinMods", True))
    clean_legacy = bool(cfg.get("cleanLegacyJsonExports", True))
    extra_data_files = list(cfg.get(
        "syncDataFiles",
        ["valid_card_ids.json", "translations/zh-CN.bytes", "translations/custom_zh_overlay.json", "historical_cards.pack"],
    ))
    # 防止旧版 ~/.bazaar-deploy.json 仅列 custom_zh_overlay.json 而漏同步基础词库 translations/zh-CN.bytes（~823KB，按 SHA-256 幂等跳过）
    if (
        not bool(cfg.get("skipZhCnBytes", False))
        and "translations/zh-CN.bytes" not in extra_data_files
        and any(f.replace("\\", "/").lstrip("/").startswith("translations/") for f in extra_data_files)
    ):
        extra_data_files.insert(0, "translations/zh-CN.bytes")
    # 历史博物馆数据包（~6.35MB，按 SHA-256 幂等跳过，并供远端客户端热更新载荷复用）
    if (
        not bool(cfg.get("skipHistoricalPack", False))
        and "historical_cards.pack" not in extra_data_files
        and (find_repo_root() / "dist" / "data" / "historical_cards.pack").is_file()
    ):
        extra_data_files.append("historical_cards.pack")

    root = find_repo_root()
    dist = root / "dist"
    tar_path = dist / "bazaar-server.tar.gz"
    payload_root = dist / "client/payload"
    for req_file in [
        tar_path,
        payload_root / "BazaarLauncher.dll",
        payload_root / "BazaarModSdk.dll",
        payload_root / "BepInEx/patchers/BazaarPerfPreloader.dll",
    ]:
        if not req_file.is_file():
            raise FileNotFoundError(f"缺少待上传产物: {req_file}")

    ssh_base = [
        "ssh", "-n", "-i", key_file, "-p", str(port),
        "-o", "BatchMode=yes", "-o", "ConnectTimeout=15",
        "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=4",
        f"{user}@{host}",
    ]
    scp_base = [
        "scp", "-i", key_file, "-P", str(port),
        "-o", "BatchMode=yes", "-o", "ConnectTimeout=15",
        "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=4",
    ]

    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    tag_part = f"-{args.tag}" if args.tag else ""
    q_root = shlex.quote(install_root)
    q_payload = shlex.quote(f"{install_root}/{payload_subdir}")
    q_svc = shlex.quote(service_name)

    # 1. Pre-check & backup remote state DB + ensure dirs
    print("[1/5] 备份远端数据库并准备目标目录...")
    backup_cmd = (
        f"mkdir -p {q_root}/backups {q_root}/server {q_root}/data/translations {q_root}/mods {q_payload}/BepInEx/patchers {q_payload}/BepInEx/data && "
        f"if [ -f {q_root}/state/bazaar.db ]; then "
        f"cp -p {q_root}/state/bazaar.db {q_root}/backups/bazaar.db.pre{tag_part}-{stamp}; "
        f"echo 'Backed up state/bazaar.db'; "
        f"fi"
    )
    run_capture(ssh_base + [backup_cmd])

    # 2. Upload server archive & 3 client update DLLs
    print("[2/5] 上传服务端压缩包与最新客户端热更载荷...")
    run_capture(scp_base + [str(tar_path), f"{user}@{host}:/tmp/bazaar-server-deploy.tar.gz"])
    run_capture(scp_base + [
        str(payload_root / "BazaarLauncher.dll"),
        str(payload_root / "BazaarModSdk.dll"),
        f"{user}@{host}:{install_root}/{payload_subdir}/",
    ])
    run_capture(scp_base + [
        str(payload_root / "BepInEx/patchers/BazaarPerfPreloader.dll"),
        f"{user}@{host}:{install_root}/{payload_subdir}/BepInEx/patchers/",
    ])

    # 3. Sync authoritative data files (check remote sha256 first for large files)
    print("[3/5] 同步权威数据文件...")
    data_list = list(extra_data_files)
    if sync_gamedata and "GameData.db" not in data_list:
        data_list.append("GameData.db")
    if sync_ghosts and "ghost_pool_balanced.jsonl" not in data_list:
        data_list.append("ghost_pool_balanced.jsonl")

    for rel in data_list:
        rel_posix = rel.replace("\\", "/").lstrip("/")
        local_f = dist / "data" / rel_posix
        if not local_f.is_file():
            print(f"  [WARN] 跳过不存在的本地数据文件: {local_f}")
            continue
        local_hash = sha256_file(local_f)
        remote_f = f"{install_root}/data/{rel_posix}"
        out = run_capture(ssh_base + [f"sha256sum {shlex.quote(remote_f)} 2>/dev/null | awk '{{print toupper($1)}}' || true"]).strip()
        if out == local_hash:
            print(f"  [SKIP] 远端 {rel_posix} 哈希已最新 ({local_hash[:12]}...)")
            continue
        run_capture(scp_base + [str(local_f), f"{user}@{host}:{remote_f}"])
        print(f"  [SYNC] 已更新远端 {rel_posix}")

    # 3b. 将远端 data/historical_cards.pack 同步链接至客户端热更新 payload/BepInEx/data/，零重复上传
    if (dist / "data" / "historical_cards.pack").is_file() and not bool(cfg.get("skipHistoricalPack", False)):
        link_hist_cmd = (
            f"if [ -f {q_root}/data/historical_cards.pack ]; then "
            f"mkdir -p {q_payload}/BepInEx/data && "
            f"(ln -f {q_root}/data/historical_cards.pack {q_payload}/BepInEx/data/historical_cards.pack 2>/dev/null "
            f"|| cp -f {q_root}/data/historical_cards.pack {q_payload}/BepInEx/data/historical_cards.pack); "
            f"echo 'Synced payload/BepInEx/data/historical_cards.pack'; "
            f"fi"
        )
        run_capture(ssh_base + [link_hist_cmd])

    # 3.5 增量同步内置官方样例 Mod（mirror-world / clockwork-forge 等）
    # 仅按目录原子更新白名单内样例，绝不触碰远端用户自建或社区导入的其他 Mod 目录。
    synced_builtin_mod_ids: list[str] = []
    if sync_builtin_mods:
        mods_root = root / "mods"
        builtin_names = list(BUILTIN_SAMPLE_MODS)
        for extra_name in cfg.get("extraBuiltinMods", []) or []:
            if isinstance(extra_name, str) and extra_name.strip() and extra_name.strip() not in builtin_names:
                builtin_names.append(extra_name.strip())

        print("[3.5/5] 增量同步内置样例 Mod（不触碰远端用户自建 Mod）...")
        for mod_name in builtin_names:
            local_mod_dir = mods_root / mod_name
            if not local_mod_dir.is_dir():
                continue
            if not ((local_mod_dir / "mod.json").is_file() or (local_mod_dir / "manifest.json").is_file()):
                print(f"  [WARN] 跳过无清单的本地样例目录: {local_mod_dir}")
                continue

            synced_builtin_mod_ids.append(mod_name)
            local_mod_hash = compute_dir_sha256(local_mod_dir)
            remote_mod_dir = f"{install_root}/mods/{mod_name}"
            q_mod_dir = shlex.quote(remote_mod_dir)
            check_cmd = (
                f"if [ -f {q_mod_dir}/mod.json ] || [ -f {q_mod_dir}/manifest.json ]; then "
                f"cat {q_mod_dir}/.builtin_sync_sha256 2>/dev/null || true; "
                f"fi"
            )
            remote_mod_hash = run_capture(ssh_base + [check_cmd]).strip().upper()
            if remote_mod_hash == local_mod_hash:
                print(f"  [SKIP] 远端内置样例 mods/{mod_name} 已最新 ({local_mod_hash[:12]}...)")
                continue

            remote_tmp_tgz = f"/tmp/bazaar-mod-{mod_name}-{stamp}.tar.gz"
            q_tmp_tgz = shlex.quote(remote_tmp_tgz)
            q_staging = shlex.quote(f"{remote_mod_dir}.staging-{stamp}")
            with tempfile.TemporaryDirectory(prefix="bazaar-mod-sync-") as tmpd:
                local_tgz = Path(tmpd) / f"{mod_name}.tar.gz"
                pack_mod_dir_tgz(local_mod_dir, local_tgz)
                run_capture(scp_base + [str(local_tgz), f"{user}@{host}:{remote_tmp_tgz}"])

            install_mod_cmd = (
                f"rm -rf {q_staging} && mkdir -p {q_staging} && "
                f"tar -xzf {q_tmp_tgz} -C {q_staging} && "
                f"printf '%s\\n' {shlex.quote(local_mod_hash)} > {q_staging}/.builtin_sync_sha256 && "
                f"rm -rf {q_mod_dir} && mv {q_staging} {q_mod_dir} && "
                f"rm -f {q_tmp_tgz}"
            )
            run_capture(ssh_base + [install_mod_cmd])
            print(f"  [SYNC] 已更新远端内置样例 mods/{mod_name} ({local_mod_hash[:12]}...)")

        for retired_name in (args.remove_retired_mod or []):
            clean_retired = retired_name.strip().strip("/\\")
            if not clean_retired or "/" in clean_retired or "\\" in clean_retired or ".." in clean_retired:
                continue
            q_retired = shlex.quote(f"{install_root}/mods/{clean_retired}")
            run_capture(ssh_base + [f"if [ -d {q_retired} ]; then rm -rf {q_retired} && echo 'Removed retired builtin mod {clean_retired}'; fi"])

    # 4. Stop service, extract new server, clean legacy JSONs, restart
    print("[4/5] 停服替换服务端二进制、清理旧版废弃 JSON 并重启服务...")
    clean_clause = ""
    if clean_legacy:
        legacy_paths = " ".join(shlex.quote(f"{install_root}/data/{name}") for name in LEGACY_JSONS)
        clean_clause = f"rm -f {legacy_paths} && "

    swap_cmd = (
        f"sudo systemctl stop {q_svc} && "
        f"rm -rf {q_root}/server/wwwroot {q_root}/server/*.pdb && "
        f"tar -xzf /tmp/bazaar-server-deploy.tar.gz -C {q_root}/server && "
        f"chmod +x {q_root}/server/BazaarServer && "
        f"rm -f /tmp/bazaar-server-deploy.tar.gz && "
        f"{clean_clause}"
        f"sudo systemctl start {q_svc}"
    )
    run_capture(ssh_base + [swap_cmd])

    # 5. Wait & verify /healthz + /api/client-update/manifest
    print("[5/5] 校验远端 /healthz 与 /api/client-update/manifest...")
    health = None
    for _ in range(25):
        time.sleep(1)
        try:
            raw = run_capture(ssh_base + [f"curl -fsS {shlex.quote(health_url)}"]).strip()
            health = json.loads(raw)
            if health.get("ok") is True:
                break
        except Exception:
            pass
    if not health or health.get("ok") is not True:
        raise RuntimeError("远端 /healthz 健康校验失败！")

    if health.get("leechesStartingTier") != "Silver":
        raise RuntimeError(f"远端 leechesStartingTier 异常: {health.get('leechesStartingTier')}")
    if (health.get("hero8Items") or 0) < 187:
        raise RuntimeError(f"远端 hero8Items 异常: {health.get('hero8Items')}")

    manifest_url = health_url.rsplit("/healthz", 1)[0] + "/api/client-update/manifest"
    raw_m = run_capture(ssh_base + [f"curl -fsS {shlex.quote(manifest_url)}"]).strip()
    manifest = json.loads(raw_m)
    files_map = {(f.get("targetPath") or "").replace("\\", "/"): (f.get("sha256") or "").upper() for f in manifest.get("files", [])}

    expected = {
        "BepInEx/plugins/BazaarLauncher.dll": sha256_file(payload_root / "BazaarLauncher.dll"),
        "BepInEx/plugins/BazaarModSdk.dll": sha256_file(payload_root / "BazaarModSdk.dll"),
        "BepInEx/patchers/BazaarPerfPreloader.dll": sha256_file(payload_root / "BepInEx/patchers/BazaarPerfPreloader.dll"),
    }
    for k, exp_h in expected.items():
        got_h = files_map.get(k)
        if got_h != exp_h:
            raise RuntimeError(f"远端 manifest 哈希不一致 {k}: got={got_h}, expected={exp_h}")
        print(f"  [PASS] manifest {k}: {got_h}")

    print(f"[PASS] 远端服务更新并校验通过！serverVersion={manifest.get('serverVersion')}, hero8Items={health.get('hero8Items')}, leechesStartingTier={health.get('leechesStartingTier')}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
