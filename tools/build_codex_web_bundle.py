#!/usr/bin/env python3
"""
增量打包 PC 离线图鉴与工坊内嵌资源包（tools/build_codex_web_bundle.py）。

职责：
1. 将 src/BazaarLauncher/WebAssets/*（index.html, tools9.js, db9.js, events, cards, guide 等可编辑文本）
   直接放入目标 ZIP 根目录（绝不额外套子目录）；
2. 若共享多媒体数据包 dist/data/codex_web_assets.zip 存在（含 images/*.webp 与 details/*.json），
   将其流式合并进目标 ZIP（同名文件以 WebAssets 为准覆盖）；
3. 若公开仓/CI 环境未放置 dist/data/codex_web_assets.zip，则安全降级仅打包 WebAssets/*，保证零报错编译；
4. 基于所有输入文件的相对路径、字节长度与 mtime_ns 计算轻量指纹写入 .stamp，未变更时 < 0.05s 直接跳过，
   避免每次编译重复打包 25MB+ 资产。
"""

from __future__ import annotations

import argparse
import hashlib
import os
import pathlib
import sys
import zipfile

REPO_ROOT = pathlib.Path(__file__).resolve().parent.parent
DEFAULT_WEB_ASSETS = REPO_ROOT / "src" / "BazaarLauncher" / "WebAssets"
DEFAULT_SHARED_ZIP = REPO_ROOT / "dist" / "data" / "codex_web_assets.zip"
DEFAULT_OUTPUT_ZIP = REPO_ROOT / "src" / "BazaarLauncher" / "obj" / "web.zip"

ALREADY_COMPRESSED_EXTS = frozenset({".webp", ".png", ".jpg", ".jpeg", ".gif", ".woff2", ".gz", ".zip"})


def collect_web_asset_files(web_dir: pathlib.Path) -> list[tuple[str, pathlib.Path]]:
    if not web_dir.is_dir():
        return []
    items: list[tuple[str, pathlib.Path]] = []
    for p in sorted(web_dir.rglob("*")):
        if p.is_file():
            rel = p.relative_to(web_dir).as_posix()
            items.append((rel, p))
    return items


def compute_fingerprint(
    web_files: list[tuple[str, pathlib.Path]],
    shared_zip: pathlib.Path | None,
) -> str:
    h = hashlib.sha256()
    h.update(b"codex_web_bundle_v1\n")
    for rel, path in web_files:
        st = path.stat()
        h.update(f"W:{rel}:{st.st_size}:{st.st_mtime_ns}\n".encode("utf-8"))
    if shared_zip is not None and shared_zip.is_file():
        st = shared_zip.stat()
        h.update(f"S:{shared_zip.resolve()}:{st.st_size}:{st.st_mtime_ns}\n".encode("utf-8"))
    else:
        h.update(b"S:MISSING\n")
    return h.hexdigest()


def build_bundle(web_dir: pathlib.Path, shared_zip: pathlib.Path | None, output_zip: pathlib.Path) -> int:
    if not web_dir.is_dir():
        print(f"[build_codex_web_bundle] 错误：WebAssets 目录不存在: {web_dir}", file=sys.stderr)
        return 1

    web_files = collect_web_asset_files(web_dir)
    if not web_files:
        print(f"[build_codex_web_bundle] 错误：WebAssets 目录为空: {web_dir}", file=sys.stderr)
        return 1

    output_zip.parent.mkdir(parents=True, exist_ok=True)
    stamp_path = pathlib.Path(str(output_zip) + ".stamp")
    fp = compute_fingerprint(web_files, shared_zip)

    if output_zip.is_file() and output_zip.stat().st_size > 0 and stamp_path.is_file():
        try:
            if stamp_path.read_text(encoding="utf-8").strip() == fp:
                return 0
        except OSError:
            pass

    tmp_zip = pathlib.Path(str(output_zip) + f".tmp.{os.getpid()}")
    web_names = {rel for rel, _ in web_files}
    shared_count = 0

    try:
        with zipfile.ZipFile(tmp_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as out_zf:
            for rel, path in web_files:
                ext = path.suffix.lower()
                comp = zipfile.ZIP_STORED if ext in ALREADY_COMPRESSED_EXTS else zipfile.ZIP_DEFLATED
                out_zf.write(path, arcname=rel, compress_type=comp)

            if shared_zip is not None and shared_zip.is_file():
                with zipfile.ZipFile(shared_zip, "r") as in_zf:
                    for info in in_zf.infolist():
                        if info.is_dir():
                            continue
                        name = info.filename.replace("\\", "/").lstrip("/")
                        if not name or name in web_names:
                            continue
                        ext = pathlib.PurePosixPath(name).suffix.lower()
                        comp = zipfile.ZIP_STORED if ext in ALREADY_COMPRESSED_EXTS else zipfile.ZIP_DEFLATED
                        data = in_zf.read(info)
                        zi = zipfile.ZipInfo(filename=name, date_time=info.date_time)
                        zi.compress_type = comp
                        out_zf.writestr(zi, data, compress_type=comp)
                        shared_count += 1
            else:
                print(
                    f"[build_codex_web_bundle] 提示：未发现共享媒体包 ({shared_zip})，仅打包 {len(web_files)} 个 WebAssets 文本文件。"
                )

        os.replace(tmp_zip, output_zip)
        stamp_path.write_text(fp + "\n", encoding="utf-8")
        print(
            f"[build_codex_web_bundle] 已生成 {output_zip} "
            f"(WebAssets={len(web_files)}, SharedAssets={shared_count}, 大小={output_zip.stat().st_size:,} 字节)"
        )
        return 0
    finally:
        if tmp_zip.exists():
            try:
                tmp_zip.unlink()
            except OSError:
                pass


def main() -> int:
    parser = argparse.ArgumentParser(description="增量合并 WebAssets 与共享多媒体数据包为嵌入式 web.zip")
    parser.add_argument("--web-assets", type=pathlib.Path, default=DEFAULT_WEB_ASSETS, help="可编辑前端文本目录")
    parser.add_argument("--shared-assets", type=pathlib.Path, default=DEFAULT_SHARED_ZIP, help="共享 images/details 数据包路径")
    parser.add_argument("--output", type=pathlib.Path, default=DEFAULT_OUTPUT_ZIP, help="输出 web.zip 路径")
    args = parser.parse_args()
    return build_bundle(args.web_assets, args.shared_assets, args.output)


if __name__ == "__main__":
    sys.exit(main())
