#!/usr/bin/env python3
"""
大巴扎官方 Steam 更新五阶段离线兼容体检工具（tools/compat_doctor.py）。

基于 Wave 1 审计规范（docs/audit/wave1_l10n_mod_compat.md 第 3.2 节）实现，零依赖 Unity 运行时，
可在官方 Steam 客户端任意小补丁发布后 10 秒内定位全部断裂点与增量缺口：

  - Stage 1：GameData.db（--db 对比 --baseline-db）8 表 Schema、$type 集合、英雄枚举，
             以及卡牌/技能/野怪/升级/模式/赛季/挑战/藏品行级差异审计；
  - Stage 2：解析 Steam Addressables catalog.bin，核验 valid_card_ids.json 与
             valid_collectible_ids.json，自动报出新增/失效资产与硬编码 Key 存活率；
  - Stage 3：扫描 GameData.db vs zh-CN.bytes + custom_zh_overlay.json 剩余未汉化缺口，
             按 P0（活跃可见）/ P1（白名单+挑战）/ P2（非白名单）分级并导出待翻 JSON 模板；
  - Stage 4：自动静态扫描 src/BazaarLauncher/** 全部 Harmony 钩子与反射私有字段，调用本机
             PowerShell + Mono.Cecil 直读 live Steam Managed/*.dll 核验钩子存活率、抓出
             死补丁与多重载签名漂移，并比对 ext/ 与 live Steam 的 MessagePack DTO 契约；
  - Stage 5：聚合输出 0-100 健康评分、红/黄/绿状态、结构化 JSON 报告与简体中文 Markdown 报告。
"""

from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import pathlib
import re
import sqlite3
import struct
import subprocess
import sys
import tempfile
import zipfile
from collections import Counter, defaultdict
from typing import Any

REPO_ROOT = pathlib.Path(__file__).resolve().parent.parent
TOOLS_DIR = pathlib.Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from build_zh_overlay import (  # noqa: E402
    is_official_entry_untranslated_english,
    load_zh_bytes_entries,
)
from arch_precommit_guard import (  # noqa: E402
    scan_v17_antiregression_rules,
)

MAIN_REPO_FALLBACK = pathlib.Path(r".")
DEFAULT_STEAM_DIR = pathlib.Path(r"<THE_BAZAAR_GAME_DIR>")

CATALOG_MAGIC_V2 = 0x0DE38942
TARGET_CARD_TYPES = (
    "Item",
    "Skill",
    "EventEncounter",
    "EncounterStep",
    "PedestalEncounter",
    "CombatEncounter",
)
CRITICAL_ADDRESSABLES_KEYS = ("Hero_DRA", "Skin_DRA_01/A")
GUID_RE = re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", re.I)

# 核心 P0 模块（断裂直接阻断启动/登录/战斗/关键状态机）
P0_TYPE_KEYWORDS = (
    "TheBazaar.Config",
    "SteamModule",
    "SteamAuthService",
    "CollectionManager",
    "HeroManager",
    "CombatState",
    "CombatSimHandler",
    "GameSimHandler",
    "BoardManager",
    "BoardStatePresentation",
    "PedestalState",
    "EncounterController",
    "TTargetCardXMost",
)


def first_existing(*paths: pathlib.Path | None) -> pathlib.Path | None:
    for p in paths:
        if p and p.exists():
            return p
    return None


def md5_utf8(text: str) -> str:
    return hashlib.md5(text.encode("utf-8")).hexdigest()


def atomic_write_text(path: pathlib.Path, content: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(content, encoding="utf-8", newline="\n")
    os.replace(tmp, path)


# ============================================================================
# Stage 1: GameData.db 表结构、$type、卡牌/技能/野怪/升级/模式差异审计
# ============================================================================

def read_db_snapshot(db_path: pathlib.Path) -> dict[str, Any]:
    conn = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)
    try:
        tables: dict[str, dict[str, Any]] = {}
        for name, sql in conn.execute("SELECT name, sql FROM sqlite_master WHERE type='table' ORDER BY name"):
            cols = [
                {"name": row[1], "type": row[2], "notnull": bool(row[3]), "pk": bool(row[5])}
                for row in conn.execute(f'PRAGMA table_info("{name}")')
            ]
            cnt = conn.execute(f'SELECT COUNT(*) FROM "{name}"').fetchone()[0]
            tables[name] = {"sql": (sql or "").strip(), "columns": cols, "count": cnt}

        def load_kv(table_name: str) -> dict[str, bytes]:
            if table_name not in tables:
                return {}
            return {str(r[0]): r[1] for r in conn.execute(f'SELECT Id, Data FROM "{table_name}"')}

        return {
            "path": str(db_path),
            "size": db_path.stat().st_size,
            "tables": tables,
            "cards": load_kv("cards"),
            "monsters": load_kv("monsters"),
            "level_ups": load_kv("level_ups"),
            "game_modes": load_kv("game_modes"),
            "seasons": load_kv("seasons"),
            "challenges": load_kv("challenges"),
            "collectibles": load_kv("collectibles"),
            "tooltips": load_kv("tooltips"),
        }
    finally:
        conn.close()


def collect_dollar_types(obj: Any, out: set[str]) -> None:
    if isinstance(obj, dict):
        t = obj.get("$type")
        if isinstance(t, str) and t:
            out.add(t)
        for v in obj.values():
            if isinstance(v, (dict, list)):
                collect_dollar_types(v, out)
    elif isinstance(obj, list):
        for item in obj:
            if isinstance(item, (dict, list)):
                collect_dollar_types(item, out)


def run_stage1_db_diff(db_path: pathlib.Path, baseline_db_path: pathlib.Path | None) -> dict[str, Any]:
    cur = read_db_snapshot(db_path)
    cur_cards_parsed = {cid: json.loads(b.decode("utf-8")) for cid, b in cur["cards"].items()}
    cur_types_by_card = Counter(c.get("Type") or "Unknown" for c in cur_cards_parsed.values())

    cur_dollar_types: set[str] = set()
    cur_heroes: set[str] = set()
    for c in cur_cards_parsed.values():
        collect_dollar_types(c, cur_dollar_types)
        for h in c.get("Heroes") or []:
            if isinstance(h, str) and h:
                cur_heroes.add(h)
    for tbl in ("game_modes", "level_ups", "seasons"):
        for b in cur[tbl].values():
            collect_dollar_types(json.loads(b.decode("utf-8")), cur_dollar_types)

    # 权威基础健壮性断言（无 baseline 时亦能独立发现数据异常）
    cur_gm = json.loads(next(iter(cur["game_modes"].values())).decode("utf-8")) if cur["game_modes"] else {}
    sp_buy = ((cur_gm.get("StandardPrices") or {}).get("ItemBuyPrices") or {})
    lv_hps = {}
    for lid, b in cur["level_ups"].items():
        obj = json.loads(b.decode("utf-8"))
        lv_hps[int(obj.get("Level", lid))] = obj.get("HealthIncrease")

    result: dict[str, Any] = {
        "dbPath": str(db_path),
        "dbSizeBytes": cur["size"],
        "baselineDbPath": str(baseline_db_path) if baseline_db_path else None,
        "tableCounts": {k: v["count"] for k, v in cur["tables"].items()},
        "cardTypeCounts": dict(sorted(cur_types_by_card.items())),
        "dollarTypeCount": len(cur_dollar_types),
        "heroes": sorted(cur_heroes),
        "standardPricesLegendary": {
            "SmallBuy": (sp_buy.get("Small") or {}).get("Legendary"),
            "MediumBuy": (sp_buy.get("Medium") or {}).get("Legendary"),
            "LargeBuy": (sp_buy.get("Large") or {}).get("Legendary"),
        },
        "levelUpLv11To30Uniform800": all(lv_hps.get(lv) == 800 for lv in range(11, 31)),
        "schemaDrift": [],
        "newDollarTypes": [],
        "removedDollarTypes": [],
        "newHeroes": [],
        "tableDiffs": {},
        "cardDiffsByType": {},
        "monsterHpChanges": [],
        "levelUpChanges": [],
        "gameModeChangedFields": [],
        "status": "GREEN",
    }

    if baseline_db_path is None:
        result["note"] = "未提供 --baseline-db，仅执行当前数据库结构与完整性快照核验。"
        return result

    base = read_db_snapshot(baseline_db_path)

    # 1) Schema 对比（若新增表为已适配的官方 S21 `day_hours` 表，不视为异常漂移）
    core_loader_path = REPO_ROOT / "src" / "BazaarCore" / "Data" / "GameDatabaseLoader.cs"
    loader_supports_day_hours = (
        core_loader_path.is_file()
        and "day_hours" in core_loader_path.read_text(encoding="utf-8", errors="ignore")
    )
    all_tables = sorted(set(cur["tables"].keys()) | set(base["tables"].keys()))
    for tname in all_tables:
        if tname not in base["tables"]:
            if tname == "day_hours" and loader_supports_day_hours:
                continue
            result["schemaDrift"].append(f"新增表: {tname}")
        elif tname not in cur["tables"]:
            result["schemaDrift"].append(f"删除表: {tname}")
        else:
            if cur["tables"][tname]["columns"] != base["tables"][tname]["columns"]:
                result["schemaDrift"].append(f"表列定义变更: {tname}")

    # 2) $type 与 Hero 对比
    base_cards_parsed = {cid: json.loads(b.decode("utf-8")) for cid, b in base["cards"].items()}
    base_dollar_types: set[str] = set()
    base_heroes: set[str] = set()
    for c in base_cards_parsed.values():
        collect_dollar_types(c, base_dollar_types)
        for h in c.get("Heroes") or []:
            if isinstance(h, str) and h:
                base_heroes.add(h)
    for tbl in ("game_modes", "level_ups", "seasons"):
        for b in base[tbl].values():
            collect_dollar_types(json.loads(b.decode("utf-8")), base_dollar_types)

    result["newDollarTypes"] = sorted(cur_dollar_types - base_dollar_types)
    result["removedDollarTypes"] = sorted(base_dollar_types - cur_dollar_types)
    result["newHeroes"] = sorted(cur_heroes - base_heroes)

    # 交叉检查新增的 $type 是否已在 src/BazaarCore/ 中实现，区分“真正未覆盖的新 $type”与“已跟进实现的基线增量”
    core_dir = REPO_ROOT / "src" / "BazaarCore"
    core_corpus = ""
    if core_dir.is_dir():
        core_corpus = "\n".join(p.read_text(encoding="utf-8", errors="ignore") for p in core_dir.rglob("*.cs"))
    result["unimplementedNewDollarTypes"] = [
        t for t in result["newDollarTypes"] if core_corpus and (f'"{t}"' not in core_corpus and t not in core_corpus)
    ]

    # 3) 8 表行级增删改统计
    for tbl in ("cards", "monsters", "level_ups", "game_modes", "seasons", "challenges", "collectibles", "tooltips"):
        c_map, b_map = cur[tbl], base[tbl]
        added = sorted(set(c_map.keys()) - set(b_map.keys()))
        removed = sorted(set(b_map.keys()) - set(c_map.keys()))
        changed = sorted(k for k in (set(c_map.keys()) & set(b_map.keys())) if c_map[k] != b_map[k])
        result["tableDiffs"][tbl] = {
            "baseline": len(b_map),
            "current": len(c_map),
            "added": len(added),
            "removed": len(removed),
            "changed": len(changed),
            "addedSample": added[:10],
            "removedSample": removed[:10],
        }

    # 4) 卡牌按 Type 细分差异
    by_type = defaultdict(lambda: {"added": 0, "removed": 0, "changed": 0})
    for cid in set(cur_cards_parsed.keys()) - set(base_cards_parsed.keys()):
        by_type[cur_cards_parsed[cid].get("Type") or "Unknown"]["added"] += 1
    for cid in set(base_cards_parsed.keys()) - set(cur_cards_parsed.keys()):
        by_type[base_cards_parsed[cid].get("Type") or "Unknown"]["removed"] += 1
    for cid in set(cur_cards_parsed.keys()) & set(base_cards_parsed.keys()):
        if cur["cards"][cid] != base["cards"][cid]:
            by_type[cur_cards_parsed[cid].get("Type") or "Unknown"]["changed"] += 1
    result["cardDiffsByType"] = dict(sorted(by_type.items()))

    # 5) 野怪血量变化采样
    for mid in sorted(set(cur["monsters"].keys()) & set(base["monsters"].keys())):
        if cur["monsters"][mid] != base["monsters"][mid]:
            cm = json.loads(cur["monsters"][mid].decode("utf-8"))
            bm = json.loads(base["monsters"][mid].decode("utf-8"))
            chp = ((cm.get("Player") or {}).get("Attributes") or {}).get("HealthMax")
            bhp = ((bm.get("Player") or {}).get("Attributes") or {}).get("HealthMax")
            if chp != bhp:
                result["monsterHpChanges"].append({
                    "id": mid,
                    "name": cm.get("InternalName", ""),
                    "baselineHp": bhp,
                    "currentHp": chp,
                })

    # 6) 升级表差异
    for lid in sorted(set(cur["level_ups"].keys()) & set(base["level_ups"].keys()), key=lambda x: int(x)):
        if cur["level_ups"][lid] != base["level_ups"][lid]:
            cl = json.loads(cur["level_ups"][lid].decode("utf-8"))
            bl = json.loads(base["level_ups"][lid].decode("utf-8"))
            result["levelUpChanges"].append({
                "level": int(cl.get("Level", lid)),
                "hpChanged": cl.get("HealthIncrease") != bl.get("HealthIncrease"),
                "rewardsChanged": cl.get("Rewards") != bl.get("Rewards"),
            })

    # 7) game_modes 顶层字段差异
    if cur["game_modes"] and base["game_modes"]:
        base_gm = json.loads(next(iter(base["game_modes"].values())).decode("utf-8"))
        for key in sorted(set(cur_gm.keys()) | set(base_gm.keys())):
            if cur_gm.get(key) != base_gm.get(key):
                result["gameModeChangedFields"].append(key)

    if result["schemaDrift"] or result["unimplementedNewDollarTypes"]:
        result["status"] = "RED"
    elif result["newDollarTypes"] or result["newHeroes"] or result["tableDiffs"]["cards"]["added"] > 0 or result["tableDiffs"]["monsters"]["added"] > 0:
        result["status"] = "YELLOW"
    return result


# ============================================================================
# Stage 2: Steam Addressables catalog.bin vs valid_card_ids / valid_collectible_ids
# ============================================================================

def parse_catalog_bin(catalog_path: pathlib.Path) -> tuple[bytes, int, set[str]]:
    raw = catalog_path.read_bytes()
    data_start = 0
    if len(raw) >= 64:
        hdr = struct.unpack_from("<16I", raw, 0)
        if hdr[0] == CATALOG_MAGIC_V2 and hdr[1] == 2 and hdr[7] < len(raw):
            data_start = hdr[7]

    extracted: set[str] = set()
    if data_start > 36:
        hdr = struct.unpack_from("<16I", raw, 0)
        table_start, table_end = hdr[2], min(hdr[8], len(raw))
        for off in range(table_start, table_end, 4):
            val_off = struct.unpack_from("<I", raw, off)[0]
            if val_off + 8 <= len(raw):
                _, slen = struct.unpack_from("<2I", raw, val_off)
                if 1 <= slen <= 256 and val_off + 8 + slen <= len(raw):
                    chunk = raw[val_off + 8 : val_off + 8 + slen]
                    try:
                        s = chunk.decode("utf-8")
                        if all(32 <= ord(ch) < 127 for ch in s):
                            extracted.add(s)
                    except UnicodeDecodeError:
                        pass
    return raw, data_start, extracted


def catalog_has_key(raw: bytes, data_start: int, extracted: set[str], key: str) -> bool:
    if not key or key.lower() in ("invalid", "placeholder", "none"):
        return False
    if key in extracted:
        return True
    enc = key.encode("utf-8")
    needle = struct.pack("<I", len(enc)) + enc
    if raw.find(needle, data_start) >= 0:
        return True
    return raw.find(needle) >= 0


def run_stage2_asset_audit(
    db_path: pathlib.Path,
    catalog_path: pathlib.Path | None,
    valid_cards_path: pathlib.Path | None,
    valid_collectibles_path: pathlib.Path | None,
) -> dict[str, Any]:
    if not catalog_path or not catalog_path.is_file():
        return {
            "status": "YELLOW",
            "skipped": True,
            "reason": f"未找到 Steam Addressables catalog.bin: {catalog_path}",
        }

    raw, data_start, extracted = parse_catalog_bin(catalog_path)
    conn = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)
    try:
        db_cards = {cid: json.loads(b.decode("utf-8")) for cid, b in conn.execute("SELECT Id, Data FROM cards")}
        db_collectibles: dict[str, dict[str, Any]] = {}
        for ctype_key, blob in conn.execute("SELECT Id, Data FROM collectibles"):
            arr = json.loads(blob.decode("utf-8"))
            if isinstance(arr, list):
                for item in arr:
                    if isinstance(item, dict) and item.get("Id"):
                        item["_tableType"] = ctype_key
                        db_collectibles[item["Id"]] = item
    finally:
        conn.close()

    live_valid_cards: set[str] = set()
    live_invalid_cards: list[dict[str, str]] = []
    for cid, card in db_cards.items():
        ctype = card.get("Type") or ""
        if ctype not in TARGET_CARD_TYPES:
            continue
        art_key = (card.get("ArtKey") or "").strip()
        ok = catalog_has_key(raw, data_start, extracted, art_key)
        reason = "ok" if ok else (f"missing_art_key:{art_key}" if art_key else "empty_art_key")
        if ok:
            for extra in ("BoardOverride", "Presentation"):
                ev = (card.get(extra) or "").strip()
                if ev and not catalog_has_key(raw, data_start, extracted, ev):
                    ok = False
                    reason = f"missing_{extra}:{ev}"
                    break
        if ok:
            live_valid_cards.add(cid)
        else:
            live_invalid_cards.append({
                "id": cid,
                "type": ctype,
                "internalName": card.get("InternalName") or "",
                "spawning": card.get("SpawningEligibility") or "",
                "reason": reason,
            })

    wl_card_ids: set[str] = set()
    if valid_cards_path and valid_cards_path.is_file():
        wl_card_ids = set(json.loads(valid_cards_path.read_text(encoding="utf-8")).get("valid_ids", []))

    new_valid_not_in_wl = sorted(live_valid_cards - wl_card_ids)
    stale_wl_ids_missing_in_db = sorted(wl_card_ids - set(db_cards.keys()))
    invalid_in_wl = sorted((wl_card_ids & set(db_cards.keys())) - live_valid_cards)

    # 关键硬编码 Addressables Key 存活核验
    critical_keys = {k: catalog_has_key(raw, data_start, extracted, k) for k in CRITICAL_ADDRESSABLES_KEYS}

    # 藏品白名单校验（21.1 硬门禁：强制核验 id.replace('-', '').lower() 32 位 GUID Location 存在于 catalog.bin）
    wl_coll_ids: set[str] = set()
    if valid_collectibles_path and valid_collectibles_path.is_file():
        coll_json = json.loads(valid_collectibles_path.read_text(encoding="utf-8"))
        if isinstance(coll_json, list):
            wl_coll_ids = {str(x["id"]) for x in coll_json if isinstance(x, dict) and x.get("id")}
        elif isinstance(coll_json, dict):
            wl_coll_ids = set(coll_json.get("valid_ids", []))

    blocked_non_equippable_collectibles = {"a416f947-7a14-7134-cb12-74f1c402bcd6"}
    live_valid_collectibles: set[str] = {
        cid for cid in db_collectibles
        if catalog_has_key(raw, data_start, extracted, cid.replace("-", "").lower())
    }
    coll_broken_in_wl = sorted(
        cid for cid in wl_coll_ids
        if not catalog_has_key(raw, data_start, extracted, cid.replace("-", "").lower())
    )
    coll_in_db_not_wl = sorted(
        cid for cid in (live_valid_collectibles - wl_coll_ids)
        if cid.lower() not in blocked_non_equippable_collectibles
    )
    coll_stale_in_wl = sorted(wl_coll_ids - set(db_collectibles.keys()))

    status = "GREEN"
    if not all(critical_keys.values()) or invalid_in_wl or coll_broken_in_wl:
        status = "RED"
    elif new_valid_not_in_wl or stale_wl_ids_missing_in_db or coll_stale_in_wl or coll_in_db_not_wl:
        status = "YELLOW"

    return {
        "status": status,
        "skipped": False,
        "catalogPath": str(catalog_path),
        "catalogSizeBytes": len(raw),
        "catalogExtractedKeys": len(extracted),
        "criticalKeys": critical_keys,
        "cards": {
            "dbChecked": len(live_valid_cards) + len(live_invalid_cards),
            "liveValid": len(live_valid_cards),
            "liveMissingAssets": len(live_invalid_cards),
            "whitelistTotal": len(wl_card_ids),
            "newValidNotInWhitelistCount": len(new_valid_not_in_wl),
            "newValidNotInWhitelistSample": new_valid_not_in_wl[:15],
            "staleWhitelistNotInDbCount": len(stale_wl_ids_missing_in_db),
            "staleWhitelistNotInDbSample": stale_wl_ids_missing_in_db[:15],
            "whitelistBrokenInCatalogCount": len(invalid_in_wl),
            "whitelistBrokenInCatalogSample": invalid_in_wl[:15],
            "activeMissingAssets": [x for x in live_invalid_cards if x["spawning"] != "Never"][:15],
        },
        "collectibles": {
            "dbTotal": len(db_collectibles),
            "liveValid": len(live_valid_collectibles),
            "whitelistTotal": len(wl_coll_ids),
            "whitelistBrokenInCatalogCount": len(coll_broken_in_wl),
            "whitelistBrokenInCatalogSample": coll_broken_in_wl[:15],
            "dbNotInWhitelistCount": len(coll_in_db_not_wl),
            "dbNotInWhitelistSample": coll_in_db_not_wl[:10],
            "staleWhitelistNotInDbCount": len(coll_stale_in_wl),
            "staleWhitelistNotInDbSample": coll_stale_in_wl[:10],
        },
    }


# ============================================================================
# Stage 3: GameData.db vs zh-CN.bytes + custom_zh_overlay.json 未汉化缺口审计
# ============================================================================

def run_stage3_l10n_diff(
    db_path: pathlib.Path,
    zh_bytes_path: pathlib.Path | None,
    overlay_path: pathlib.Path | None,
    valid_cards_path: pathlib.Path | None,
    todo_out_path: pathlib.Path,
) -> dict[str, Any]:
    # 统一复用 tools/build_zh_overlay.py 权威真源（load_zh_bytes_entries + is_official_entry_untranslated_english），
    # 将官服 zh-CN.bytes 留存未译英文视为未覆盖，根治双套汉化口径漂移（活雷 #1）。
    zh_entries: dict[str, str] = {}
    if zh_bytes_path and zh_bytes_path.is_file():
        zh_entries = load_zh_bytes_entries(zh_bytes_path)

    overlay_hashes: set[str] = set()
    overlay_meta: dict[str, Any] = {}
    if overlay_path and overlay_path.is_file():
        ov = json.loads(overlay_path.read_text(encoding="utf-8"))
        overlay_hashes = set((ov.get("hashOverrides") or {}).keys())
        overlay_meta = {
            "path": str(overlay_path),
            "revision": ov.get("revision"),
            "sha256": ov.get("sha256"),
            "entryCount": ov.get("entryCount"),
        }

    wl_ids: set[str] = set()
    if valid_cards_path and valid_cards_path.is_file():
        wl_ids = set(json.loads(valid_cards_path.read_text(encoding="utf-8")).get("valid_ids", []))

    conn = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)
    try:
        cards = {cid: json.loads(b.decode("utf-8")) for cid, b in conn.execute("SELECT Id, Data FROM cards")}
        referenced_ids: set[str] = set()
        for _, b in conn.execute("SELECT Id, Data FROM monsters"):
            for g in GUID_RE.findall(b.decode("utf-8", errors="ignore")):
                referenced_ids.add(g.lower())
        for _, b in conn.execute("SELECT Id, Data FROM level_ups"):
            for g in GUID_RE.findall(b.decode("utf-8", errors="ignore")):
                referenced_ids.add(g.lower())
        for cid, c in cards.items():
            if c.get("SpawningEligibility", "Never") != "Never":
                for g in GUID_RE.findall(json.dumps(c)):
                    if g.lower() != cid.lower():
                        referenced_ids.add(g.lower())

        missing_official: dict[str, dict[str, Any]] = {}
        official_untranslated_hashes: set[str] = set()

        def record(text: Any, kind: str, cid: str, ctype: str, in_wl: bool, is_active: bool) -> None:
            if not isinstance(text, str) or not text.strip():
                return
            h = md5_utf8(text)
            official_raw_zh = ""
            if h in zh_entries:
                if is_official_entry_untranslated_english(text, zh_entries[h]):
                    official_untranslated_hashes.add(h)
                    official_raw_zh = zh_entries[h]
                else:
                    return
            rec = missing_official.get(h)
            if rec is None:
                rec = {
                    "hash": h,
                    "text": text,
                    "kinds": set(),
                    "types": set(),
                    "sampleCardIds": [],
                    "inWhitelist": False,
                    "activeVisible": False,
                    "officialUntranslated": bool(official_raw_zh),
                    "officialRawZh": official_raw_zh,
                }
                missing_official[h] = rec
            elif official_raw_zh and not rec["officialUntranslated"]:
                rec["officialUntranslated"] = True
                rec["officialRawZh"] = official_raw_zh
            rec["kinds"].add(kind)
            if ctype:
                rec["types"].add(ctype)
            if cid and len(rec["sampleCardIds"]) < 3 and cid not in rec["sampleCardIds"]:
                rec["sampleCardIds"].append(cid)
            if in_wl:
                rec["inWhitelist"] = True
            if is_active:
                rec["activeVisible"] = True

        for cid, c in cards.items():
            ctype = c.get("Type") or ""
            in_wl = cid in wl_ids
            is_act = (c.get("SpawningEligibility", "Never") != "Never") or (cid.lower() in referenced_ids)
            loc = c.get("Localization") or {}
            if isinstance(loc.get("Title"), dict):
                record(loc["Title"].get("Text"), "title", cid, ctype, in_wl, is_act)
            if isinstance(loc.get("Description"), dict):
                record(loc["Description"].get("Text"), "description", cid, ctype, in_wl, is_act)
            for tt in loc.get("Tooltips") or []:
                if isinstance(tt, dict) and isinstance(tt.get("Content"), dict):
                    record(tt["Content"].get("Text"), "tooltip", cid, ctype, in_wl, is_act)
            for ek, ev in (c.get("Enchantments") or {}).items():
                if isinstance(ev, dict):
                    for tt in (ev.get("Localization") or {}).get("Tooltips") or []:
                        if isinstance(tt, dict) and isinstance(tt.get("Content"), dict):
                            record(tt["Content"].get("Text"), f"enchant:{ek}", cid, ctype, in_wl, is_act)
            for q in c.get("Quests") or []:
                if isinstance(q, dict):
                    for entry in q.get("Entries") or []:
                        if isinstance(entry, dict):
                            for tt in (entry.get("Tooltips") or []) + ((entry.get("Localization") or {}).get("Tooltips") or []):
                                if isinstance(tt, dict) and isinstance(tt.get("Content"), dict):
                                    record(tt["Content"].get("Text"), "quest", cid, ctype, in_wl, is_act)
                    if isinstance(q.get("Reward"), dict):
                        for tt in (q["Reward"].get("Tooltips") or []) + ((q["Reward"].get("Localization") or {}).get("Tooltips") or []):
                            if isinstance(tt, dict) and isinstance(tt.get("Content"), dict):
                                record(tt["Content"].get("Text"), "quest_reward", cid, ctype, in_wl, is_act)

        for chid, b in conn.execute("SELECT Id, Data FROM challenges"):
            ch = json.loads(b.decode("utf-8"))
            loc = ch.get("Localization") or {}
            is_act = bool(ch.get("IsActive"))
            if isinstance(loc.get("Title"), dict):
                record(loc["Title"].get("Text"), "challenge_title", chid, "Challenge", True, is_act)
            if isinstance(loc.get("Description"), dict):
                record(loc["Description"].get("Text"), "challenge_desc", chid, "Challenge", True, is_act)

        # 与 build_zh_overlay.py 对齐：同步核验 collectibles（非白名单）与 tooltips（关键词说明表）
        try:
            for colid, b in conn.execute("SELECT Id, Data FROM collectibles"):
                parsed = json.loads(b.decode("utf-8"))
                col_items = parsed if isinstance(parsed, list) else ([parsed] if isinstance(parsed, dict) else [])
                for col in col_items:
                    if not isinstance(col, dict):
                        continue
                    loc = col.get("Localization") or {}
                    if isinstance(loc, dict):
                        if isinstance(loc.get("Title"), dict):
                            record(loc["Title"].get("Text"), "collectible_title", str(col.get("Id") or colid), "Collectible", False, False)
                        if isinstance(loc.get("Description"), dict):
                            record(loc["Description"].get("Text"), "collectible_desc", str(col.get("Id") or colid), "Collectible", False, False)
        except sqlite3.OperationalError:
            pass

        try:
            for ttid, b in conn.execute("SELECT Id, Data FROM tooltips"):
                tt_map = json.loads(b.decode("utf-8"))
                if isinstance(tt_map, dict):
                    for entry in tt_map.values():
                        if isinstance(entry, dict):
                            record(entry.get("Tag"), "keyword_tag", ttid, "Tooltip", True, True)
                            record(entry.get("Keyword"), "keyword_desc", ttid, "Tooltip", True, True)
        except sqlite3.OperationalError:
            pass

        for hero in ("Common", "Hero8", "The Dragons"):
            record(hero, "hero_enum", "", "Hero", True, True)
    finally:
        conn.close()

    rem_p0, rem_p1, rem_p2 = [], [], []
    for h, rec in sorted(missing_official.items(), key=lambda kv: kv[1]["text"]):
        if h in overlay_hashes:
            continue
        item = {
            "hash": h,
            "en": rec["text"],
            "zh": "",
            "types": sorted(rec["types"]),
            "kinds": sorted(rec["kinds"]),
            "sampleCardIds": rec["sampleCardIds"],
        }
        if rec["officialUntranslated"]:
            item["officialUntranslated"] = True
            item["officialRawZh"] = rec["officialRawZh"]
        if rec["activeVisible"]:
            rem_p0.append(item)
        elif rec["inWhitelist"]:
            rem_p1.append(item)
        else:
            rem_p2.append(item)

    todo_payload = {
        "generatedAt": dt.datetime.now(dt.timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z"),
        "dbPath": str(db_path),
        "remainingCount": len(rem_p0) + len(rem_p1) + len(rem_p2),
        "P0_activeVisible": rem_p0,
        "P1_whitelistAndChallenges": rem_p1,
        "P2_nonWhitelist": rem_p2,
    }
    atomic_write_text(todo_out_path, json.dumps(todo_payload, ensure_ascii=False, indent=2) + "\n")

    base_total = len(missing_official)
    base_active = sum(1 for r in missing_official.values() if r["activeVisible"])
    base_wl = sum(1 for r in missing_official.values() if r["inWhitelist"])
    rem_total = len(rem_p0) + len(rem_p1) + len(rem_p2)
    official_untrans_remaining = sum(1 for h in official_untranslated_hashes if h not in overlay_hashes)

    status = "GREEN"
    if rem_p0:
        status = "RED"
    elif rem_p1 or rem_p2:
        status = "YELLOW"

    return {
        "status": status,
        "zhBytesPath": str(zh_bytes_path) if zh_bytes_path else None,
        "zhBytesEntries": len(zh_entries),
        "officialUntranslatedDetected": len(official_untranslated_hashes),
        "officialUntranslatedRemaining": official_untrans_remaining,
        "overlay": overlay_meta,
        "todoTemplatePath": str(todo_out_path),
        "beforeOverlay": {
            "totalMissingMd5": base_total,
            "whitelistAndChallengesMissing": base_wl,
            "activeVisibleMissing": base_active,
        },
        "afterOverlay": {
            "remainingTotal": rem_total,
            "remainingP0Active": len(rem_p0),
            "remainingP1Whitelist": len(rem_p1),
            "remainingP2NonWhitelist": len(rem_p2),
            "activeCoveragePct": round(100.0 * (base_active - len(rem_p0)) / base_active, 2) if base_active else 100.0,
            "whitelistCoveragePct": round(100.0 * (base_wl - len(rem_p0) - len(rem_p1)) / base_wl, 2) if base_wl else 100.0,
            "totalCoveragePct": round(100.0 * (base_total - rem_total) / base_total, 2) if base_total else 100.0,
        },
    }


# ============================================================================
# Stage 4: 静态扫描 BazaarLauncher Harmony 钩子 + Mono.Cecil 实机 DLL 符号与 DTO 核验
# ============================================================================

def classify_hook_risk(type_name: str, file_name: str, is_prefix_shortcircuit: bool) -> str:
    if any(k in type_name for k in P0_TYPE_KEYWORDS):
        return "P0"
    if file_name in ("BazaarLauncherPlugin.cs", "NoSteam.cs", "NameAuth.cs"):
        return "P0" if is_prefix_shortcircuit else "P1"
    if file_name in ("CombatPatch.cs", "CompatAuditPatch.cs", "Unlocker.cs"):
        return "P1"
    return "P2"


INTERNAL_LAUNCHER_SHORT_TYPES = {
    "CombatPatch", "CompatAuditPatch", "Unlocker", "NoSteam", "NameAuth",
    "CloudGuard", "FrameRateGuard", "TrafficDump", "TournamentLocalizationPatch",
    "BazaarLauncherPlugin", "VanillaRuntimeHotpathPatches", "PerfOptimizerModule",
    "QoLConvenienceModule", "CustomContentVisualModule", "LocalizationOverlayModule",
    "CombatAdvisorHudModule", "NativeMenuEmbedModule", "VisualQuickResetModule",
    "ClientVfxAudioHygiene", "ClientLifecycleTruth", "CustomGameplayUI",
    "BareClientAuditRuntime", "SafeHarmonyPatcher", "GameInspector", "GameDriver",
}


def scan_launcher_hooks_and_fields(launcher_dir: pathlib.Path) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    """静态扫描 src/BazaarLauncher/**/*.cs，按方法作用域精确提取 Harmony 钩子与反射字段（支持 FindTypeSafe 多候选与 ?? 字段回退链）。"""
    hooks: list[dict[str, Any]] = []
    fields: list[dict[str, Any]] = []
    seen_hooks: set[tuple[str, str, str, str]] = set()
    seen_fields: set[tuple[str, int, str]] = set()

    re_find_type_multi = re.compile(
        r'\b(\w+)\s*(?:\?\?)?=\s*(?:AccessTools\.TypeByName|GameInspector\.FindTypeSafe)\(([^;]+?)\)'
    )
    re_asm_gettype = re.compile(r'\b(\w+)\s*(?:\?\?)?=\s*[^;]*?\.Assembly\.GetType\(\s*"([^"]+)"\s*\)')
    re_nested_type = re.compile(
        r'\b(\w+)\s*(?:\?\?)?=\s*typeof\(\s*([A-Za-z0-9_.]+)\s*\)\.GetNestedType\(\s*"([^"]+)"'
    )
    re_typeof_assign = re.compile(
        r'\b(\w+)\s*(?:\?\?)?=\s*typeof\(\s*([A-Za-z0-9_.]+)\s*\)(?!\s*\.(?:Assembly|GetNestedType))'
    )
    re_method_assign = re.compile(
        r'\b(\w+)\s*(?:\?\?)?=\s*(?:[A-Za-z0-9_.\s!=&|()<>]+\?\s*)?(?:AccessTools\.(Method|PropertyGetter|PropertySetter)|(\w+)\??\.GetMethod)\(\s*(?:typeof\(([^)]+)\)\s*,\s*|(\w+)\s*,\s*)?(?:nameof\(([^)]+)\)|"([^"]+)")([^;]*)'
    )
    re_prop_accessor_assign = re.compile(
        r'\b(\w+)\s*(?:\?\?)?=\s*(?:typeof\(([^)]+)\)|(\w+))\s*\??\.\s*GetProperty\(\s*(?:nameof\(([^)]+)\)|"([^"]+)")[^;]*?\.\s*(GetGetMethod|GetSetMethod)\s*\(',
        re.S,
    )
    re_inline_patch_access = re.compile(
        r'(?:TryPatchMethod|PatchMethodSafe)\s*\(\s*AccessTools\.(Method|PropertyGetter|PropertySetter)\(\s*(?:typeof\(([^)]+)\)|(\w+))\s*,\s*(?:nameof\(([^)]+)\)|"([^"]+)")([^)]*)\)',
        re.S,
    )
    re_var_patch = re.compile(r'(?:TryPatchMethod|PatchMethodSafe)\s*\(\s*(\w+)\s*,')
    re_trypatch = re.compile(
        r'\.TryPatch\s*\(\s*(?:typeof\(([^)]+)\)|"([^"]+)"|(\w+))\s*,\s*(?:nameof\(([^)]+)\)|"([^"]+)")([^;]{0,300})',
        re.S,
    )
    re_safe_patch = re.compile(
        r'(?:SafePatch(?:Postfix|Prefix|Finalizer)|Patch)\(\s*\w+\s*,\s*(\w+)\s*,\s*"([^"]+)"'
    )
    re_harmony_attr = re.compile(r'\[HarmonyPatch\(\s*(?:typeof\(([^)]+)\)|"([^"]+)")\s*,\s*(?:nameof\(([^)]+)\)|"([^"]+)")\s*\)\]')
    re_field_call = re.compile(r'AccessTools\.Field\(\s*(\w+)\s*,\s*"([^"]+)"\s*\)')
    re_getfield_call = re.compile(r'\b(\w+)\??\.GetField\(\s*"([^"]+)"')
    re_typeof_getfield = re.compile(r'typeof\(\s*([A-Za-z0-9_.]+)\s*\)\.GetField\(\s*"([^"]+)"')
    re_method_decl = re.compile(
        r'^(?:private|internal|public|protected)\s+(?:static\s+)?(?:async\s+)?(?:unsafe\s+)?[A-Za-z0-9_<>,.\[\]?]+\s+([A-Za-z0-9_]+)\s*\('
    )

    def clean_type(raw: str) -> str:
        return (raw or "").strip().replace("global::", "")

    def add_hook(fname: str, lineno: int, tname: str, mname: str, kind: str, param_raw: str | None, deterministic_safe: bool = False) -> None:
        tname = clean_type(tname)
        mname = (mname or "").strip()
        if not tname or not mname or tname.startswith("BazaarLauncher.") or tname == fname.replace(".cs", ""):
            return
        first_cand = tname.split("|")[0]
        short_t = first_cand.split(".")[-1]
        if short_t in INTERNAL_LAUNCHER_SHORT_TYPES or first_cand in ("object", "Type", "MethodInfo", "Delegate"):
            return
        if kind == "PropertyGetter" and not mname.startswith("get_"):
            mname = "get_" + mname
        elif kind == "PropertySetter" and not mname.startswith("set_"):
            mname = "set_" + mname
        has_sig = bool(param_raw) or deterministic_safe
        key = (fname, tname, mname, (param_raw or "").strip())
        if key in seen_hooks:
            return
        seen_hooks.add(key)
        hooks.append({
            "file": fname,
            "line": lineno,
            "typeName": tname,
            "methodName": mname,
            "kind": kind,
            "hasParamSignature": has_sig,
            "paramSignatureRaw": (param_raw or "").strip(),
            "risk": classify_hook_risk(first_cand, fname, False),
        })

    def add_field(fname: str, lineno: int, tname: str, field_name: str, is_null_coalesce_fallback: bool = False) -> None:
        tname = clean_type(tname)
        if not tname or not field_name or tname in ("object", "Type", "T") or tname.split("|")[0].split(".")[-1] in INTERNAL_LAUNCHER_SHORT_TYPES:
            return
        if is_null_coalesce_fallback and fields and fields[-1]["file"] == fname and fields[-1]["typeName"] == tname and abs(fields[-1]["line"] - lineno) <= 2:
            existing_cands = fields[-1]["fieldName"].split("|")
            if field_name not in existing_cands:
                fields[-1]["fieldName"] = "|".join(existing_cands + [field_name])
            return
        key = (fname, lineno, f"{tname}::{field_name}")
        if key in seen_fields:
            return
        seen_fields.add(key)
        fields.append({
            "file": fname,
            "line": lineno,
            "typeName": tname,
            "fieldName": field_name,
            "isBackingField": "k__BackingField" in field_name,
        })

    def extract_type_bindings_into(chunk_text: str, target_map: dict[str, str], only_underscore_fields: bool = False) -> None:
        for m in re_asm_gettype.finditer(chunk_text):
            if not only_underscore_fields or m.group(1).startswith("_"):
                target_map[m.group(1)] = m.group(2)
        for m in re_nested_type.finditer(chunk_text):
            if not only_underscore_fields or m.group(1).startswith("_"):
                target_map[m.group(1)] = f"{clean_type(m.group(2))}+{m.group(3)}"
        for m in re_find_type_multi.finditer(chunk_text):
            if only_underscore_fields and not m.group(1).startswith("_"):
                continue
            cands = [clean_type(s) for s in re.findall(r'"([^"]+)"', m.group(2)) if clean_type(s)]
            if cands:
                joined = "|".join(dict.fromkeys(cands))
                if m.group(1) in target_map and target_map[m.group(1)]:
                    prev = target_map[m.group(1)].split("|")
                    target_map[m.group(1)] = "|".join(dict.fromkeys(prev + cands))
                else:
                    target_map[m.group(1)] = joined
        for m in re_typeof_assign.finditer(chunk_text):
            if not only_underscore_fields or m.group(1).startswith("_"):
                target_map.setdefault(m.group(1), clean_type(m.group(2)))

    for cs_file in sorted(launcher_dir.rglob("*.cs")):
        fname = cs_file.name
        text = cs_file.read_text(encoding="utf-8", errors="ignore")
        lines = text.splitlines()

        # Pass 1: 仅将类级下划线静态缓存类型字段（如 _chestSceneControllerType）作为跨方法文件级映射
        class_var_types: dict[str, str] = {}
        extract_type_bindings_into(text, class_var_types, only_underscore_fields=True)

        if fname == "BazaarLauncherPlugin.cs":
            for prop in ("NetURL", "SocketURL", "TournamentURL", "DataURL", "MaintenanceDataURL"):
                if f'"{prop}"' in text and f'TrySetOptionalLegacyStatic(t, "{prop}"' not in text:
                    add_field(fname, 145, "TheBazaar.Config", f"<{prop}>k__BackingField")

        if fname == "Unlocker.cs":
            for idx, ln in enumerate(lines, 1):
                if 'm.Name == "TryGetHeroSO"' in ln:
                    add_hook(fname, idx, "TheBazaar.HeroManager", "TryGetHeroSO", "Method", None, True)
                elif 'm.Name == "InitializeAsync"' in ln:
                    add_hook(fname, idx, "TheBazaar.HeroManager", "InitializeAsync", "Method", None, True)
                elif 'm.Name == "OnOwnedHeroesChanged"' in ln:
                    add_hook(fname, idx, "TheBazaar.HeroManager", "OnOwnedHeroesChanged", "Method", None, True)

        # Pass 2: 按方法块切分，彻底消除大文件（如 4400 行 CompatAuditPatch.GameSim.cs）内局部变量 var t 跨方法串味
        blocks: list[tuple[int, list[str]]] = []
        cur_start = 1
        cur_lines: list[str] = []
        for idx, line in enumerate(lines, 1):
            if re_method_decl.match(line.strip()) and cur_lines:
                blocks.append((cur_start, cur_lines))
                cur_start = idx
                cur_lines = [line]
            else:
                cur_lines.append(line)
        if cur_lines:
            blocks.append((cur_start, cur_lines))

        # Pass 2a: 预收集各方法块内对类级下划线 MethodInfo 静态字段（如 ClientVfxAudioHygiene._projPlayMethod）的绑定
        class_method_vars: dict[str, tuple[str, str, str, str]] = {}
        for _, b_lines in blocks:
            b_text = "\n".join(b_lines)
            local_types_pre = dict(class_var_types)
            extract_type_bindings_into(b_text, local_types_pre, only_underscore_fields=False)
            for m in re_method_assign.finditer(b_text):
                mvar, ac_kind, getm_tvar, typeof_t, arg_tvar, nameof_m, str_m, rest = (
                    m.group(1), m.group(2) or "Method", m.group(3), m.group(4), m.group(5), m.group(6), m.group(7), m.group(8) or ""
                )
                if not mvar.startswith("_"):
                    continue
                tname = clean_type(typeof_t) if typeof_t else local_types_pre.get(getm_tvar or arg_tvar or "", "")
                mname = nameof_m.split(".")[-1] if nameof_m else (str_m or "")
                sig = "sig" if ("new[]" in rest or "EmptyTypes" in rest or "new Type" in rest) else ""
                if tname and mname:
                    class_method_vars[mvar] = (tname, mname, ac_kind, sig)
            for m in re_prop_accessor_assign.finditer(b_text):
                mvar, typeof_t, tvar, nameof_p, str_p, acc_kind = (
                    m.group(1), m.group(2), m.group(3), m.group(4), m.group(5), m.group(6)
                )
                if not mvar.startswith("_"):
                    continue
                tname = clean_type(typeof_t) if typeof_t else local_types_pre.get(tvar or "", "")
                pname = nameof_p.split(".")[-1] if nameof_p else (str_p or "")
                kind = "PropertyGetter" if acc_kind == "GetGetMethod" else "PropertySetter"
                if tname and pname:
                    class_method_vars[mvar] = (tname, pname, kind, "sig")

        for b_start, b_lines in blocks:
            b_text = "\n".join(b_lines)
            local_types = dict(class_var_types)
            extract_type_bindings_into(b_text, local_types, only_underscore_fields=False)

            method_vars: dict[str, tuple[str, str, str, str]] = dict(class_method_vars)
            for m in re_method_assign.finditer(b_text):
                mvar, ac_kind, getm_tvar, typeof_t, arg_tvar, nameof_m, str_m, rest = (
                    m.group(1), m.group(2) or "Method", m.group(3), m.group(4), m.group(5), m.group(6), m.group(7), m.group(8) or ""
                )
                tname = clean_type(typeof_t) if typeof_t else local_types.get(getm_tvar or arg_tvar or "", "")
                mname = nameof_m.split(".")[-1] if nameof_m else (str_m or "")
                sig = "sig" if ("new[]" in rest or "EmptyTypes" in rest or "new Type" in rest) else ""
                if tname and mname:
                    method_vars[mvar] = (tname, mname, ac_kind, sig)
            for m in re_prop_accessor_assign.finditer(b_text):
                mvar, typeof_t, tvar, nameof_p, str_p, acc_kind = (
                    m.group(1), m.group(2), m.group(3), m.group(4), m.group(5), m.group(6)
                )
                tname = clean_type(typeof_t) if typeof_t else local_types.get(tvar or "", "")
                pname = nameof_p.split(".")[-1] if nameof_p else (str_p or "")
                kind = "PropertyGetter" if acc_kind == "GetGetMethod" else "PropertySetter"
                if tname and pname:
                    method_vars[mvar] = (tname, pname, kind, "sig")

            for m in re_inline_patch_access.finditer(b_text):
                lineno = b_start + b_text[:m.start()].count("\n")
                kind, typeof_t, tvar, nameof_m, str_m, rest = m.group(1), m.group(2), m.group(3), m.group(4), m.group(5), m.group(6) or ""
                tname = clean_type(typeof_t) if typeof_t else local_types.get(tvar or "", "")
                mname = nameof_m.split(".")[-1] if nameof_m else (str_m or "")
                sig = "sig" if ("new[]" in rest or "EmptyTypes" in rest or "new Type" in rest) else ""
                add_hook(fname, lineno, tname, mname, kind, sig, deterministic_safe=True)

            for m in re_var_patch.finditer(b_text):
                mvar = m.group(1)
                if mvar in method_vars:
                    lineno = b_start + b_text[:m.start()].count("\n")
                    tname, mname, kind, sig = method_vars[mvar]
                    add_hook(fname, lineno, tname, mname, kind, sig, deterministic_safe=True)
                else:
                    # 兼容 foreach (var name in new[] { "A", "B" }) { var m = AccessTools.Method(t, name); patcher.TryPatchMethod(m, ...); }
                    for fm in re.finditer(
                        r'foreach\s*\(\s*var\s+(\w+)\s+in\s+new\[\]\s*\{([^}]+)\}\s*\)\s*\{[^}]*?\b'
                        + re.escape(mvar)
                        + r'\s*=\s*AccessTools\.Method\(\s*(\w+)\s*,\s*\1\b',
                        b_text,
                        re.S,
                    ):
                        tvar_loop = fm.group(3)
                        tname_loop = local_types.get(tvar_loop, "")
                        lineno = b_start + b_text[:m.start()].count("\n")
                        for lit in re.findall(r'"([^"]+)"', fm.group(2)):
                            add_hook(fname, lineno, tname_loop, lit, "Method", "", deterministic_safe=True)
                    # 兼容 foreach (var m in bmType.GetMethods(...)) { if (m.Name != "SpawnCards") continue; ... patcher.TryPatchMethod(m, ...); }
                    for fm in re.finditer(
                        r'foreach\s*\(\s*var\s+'
                        + re.escape(mvar)
                        + r'\s+in\s+(\w+)\s*\??\.\s*GetMethods\s*\([^)]*\)\s*\)\s*\{[^}]{0,450}?\b'
                        + re.escape(mvar)
                        + r'\.Name\s*(?:!=|==)\s*"([^"]+)"',
                        b_text,
                        re.S,
                    ):
                        tname_loop = local_types.get(fm.group(1), "")
                        if tname_loop:
                            lineno = b_start + b_text[:m.start()].count("\n")
                            add_hook(fname, lineno, tname_loop, fm.group(2), "Method", "sig", deterministic_safe=True)

            for m in re_trypatch.finditer(b_text):
                lineno = b_start + b_text[:m.start()].count("\n")
                typeof_t, str_t, tvar, nameof_m, str_m, rest = m.group(1), m.group(2), m.group(3), m.group(4), m.group(5), m.group(6) or ""
                tname = clean_type(typeof_t) if typeof_t else (str_t or local_types.get(tvar or "", ""))
                mname = nameof_m.split(".")[-1] if nameof_m else (str_m or "")
                sig = "sig" if ("new[]" in rest or "EmptyTypes" in rest or "new Type" in rest) else ""
                add_hook(fname, lineno, tname, mname, "TryPatch", sig, deterministic_safe=True)

            for rel_idx, line in enumerate(b_lines):
                idx = b_start + rel_idx
                stripped = line.strip()
                is_fallback_line = stripped.startswith("??")

                for m in re_harmony_attr.finditer(line):
                    tname = m.group(1) or m.group(2)
                    mname = (m.group(3) or m.group(4)).split(".")[-1]
                    add_hook(fname, idx, tname, mname, "HarmonyPatchAttr", None, True)

                for m in re_safe_patch.finditer(line):
                    tname = local_types.get(m.group(1), "")
                    if tname:
                        add_hook(fname, idx, tname, m.group(2), "SafePatch", None)

                for m in re.finditer(r'Patch\w*\(\s*harmony\s*,\s*"([^"]+)"\s*,\s*"([^"]+)"', line):
                    add_hook(fname, idx, m.group(1), m.group(2), "HelperPatch", None)

                field_ctx = " ".join(b_lines[max(0, rel_idx - 1) : min(len(b_lines), rel_idx + 2)])
                for m in re_field_call.finditer(line):
                    tvar, fld = m.group(1), m.group(2)
                    tname = local_types.get(tvar, "")
                    is_fb = is_fallback_line or ("??" in line[:m.start()])
                    if tname and f'Property({tvar}, "{fld}")' not in field_ctx and f'GetProperty("{fld}"' not in field_ctx:
                        add_field(fname, idx, tname, fld, is_fb)
                for m in re_getfield_call.finditer(line):
                    tvar, fld = m.group(1), m.group(2)
                    if tvar in ("ot", "ht", "soType", "smType", "bbmType", "t", "type"):
                        continue
                    tname = local_types.get(tvar, "")
                    is_fb = is_fallback_line or ("??" in line[:m.start()])
                    if tname and f'GetProperty("{fld}"' not in field_ctx and f'Property({tvar}, "{fld}")' not in field_ctx:
                        add_field(fname, idx, tname, fld, is_fb)
                for m in re_typeof_getfield.finditer(line):
                    tname, fld = clean_type(m.group(1)), m.group(2)
                    is_fb = is_fallback_line or ("??" in line[:m.start()])
                    if f'GetProperty("{fld}"' not in field_ctx:
                        add_field(fname, idx, tname, fld, is_fb)

    return hooks, fields


CECIL_PS1_SCRIPT = r"""
param(
    [string]$CecilDll,
    [string]$ManagedDir,
    [string]$InputJson,
    [string]$OutputJson,
    [string]$ExtSharedDll
)

$ErrorActionPreference = "Stop"
Add-Type -Path $CecilDll

$spec = Get-Content -Raw -Encoding UTF8 $InputJson | ConvertFrom-Json

$resolver = New-Object Mono.Cecil.DefaultAssemblyResolver
$resolver.AddSearchDirectory($ManagedDir)
$readerParams = New-Object Mono.Cecil.ReaderParameters
$readerParams.AssemblyResolver = $resolver
$readerParams.ReadSymbols = $false

# 优先加载游戏与 Unity 核心程序集
$targetDllNames = @(
    "TheBazaarRuntime.dll",
    "BazaarGameShared.dll",
    "BazaarGameClient.dll",
    "BazaarBattleService.dll",
    "Assembly-CSharp.dll",
    "com.rlabrecque.steamworks.net.dll",
    "UnityEngine.CoreModule.dll",
    "UnityEngine.UnityWebRequestModule.dll",
    "Sentry.dll",
    "Sentry.Unity.dll",
    "FMODUnity.dll",
    "FMODUnityResonance.dll",
    "Coffee.SoftMaskForUGUI.dll",
    "System.Net.Http.dll"
)

$typeMap = @{}
$loadedAssemblies = @()
$dllFiles = Get-ChildItem -Path $ManagedDir -Filter "*.dll"

foreach ($f in $dllFiles) {
    if ($targetDllNames -contains $f.Name -or $f.Name -like "Bazaar*" -or $f.Name -like "TheBazaar*" -or $f.Name -like "Tempo*") {
        try {
            $asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($f.FullName, $readerParams)
            $loadedAssemblies += $f.Name
            foreach ($t in $asm.MainModule.GetTypes()) {
                $full = $t.FullName
                if (-not $typeMap.ContainsKey($full)) {
                    $typeMap[$full] = @{ Type = $t; Assembly = $f.Name }
                }
                if ($full.Contains('/')) {
                    $clrFull = $full.Replace('/', '+')
                    if (-not $typeMap.ContainsKey($clrFull)) {
                        $typeMap[$clrFull] = @{ Type = $t; Assembly = $f.Name }
                    }
                    if ($null -ne $t.DeclaringType) {
                        $shortNested = ($t.DeclaringType.Name + "+" + $t.Name)
                        if (-not $typeMap.ContainsKey($shortNested)) {
                            $typeMap[$shortNested] = @{ Type = $t; Assembly = $f.Name }
                        }
                    }
                }
                if (-not $typeMap.ContainsKey($t.Name)) {
                    $typeMap[$t.Name] = @{ Type = $t; Assembly = $f.Name }
                }
            }
        } catch {
            # 跳过无法读取的原生/非托管 DLL
        }
    }
}

function Find-MethodInHierarchy($typeDef, [string]$methodName) {
    $matched = @()
    $cur = $typeDef
    $depth = 0
    while ($null -ne $cur -and $depth -lt 12) {
        foreach ($m in $cur.Methods) {
            if ($m.Name -eq $methodName) {
                $matched += $m
            }
        }
        if ($matched.Count -gt 0) { break }
        if ($null -eq $cur.BaseType) { break }
        $baseKey = $cur.BaseType.FullName
        if ($typeMap.ContainsKey($baseKey)) {
            $cur = $typeMap[$baseKey].Type
        } else {
            try {
                $cur = $cur.BaseType.Resolve()
            } catch {
                break
            }
        }
        $depth++
    }
    return $matched
}

function Find-FieldInHierarchy($typeDef, [string]$fieldName) {
    $cur = $typeDef
    $depth = 0
    while ($null -ne $cur -and $depth -lt 12) {
        foreach ($fld in $cur.Fields) {
            if ($fld.Name -eq $fieldName) {
                return $fld
            }
        }
        if ($null -eq $cur.BaseType) { break }
        $baseKey = $cur.BaseType.FullName
        if ($typeMap.ContainsKey($baseKey)) {
            $cur = $typeMap[$baseKey].Type
        } else {
            try {
                $cur = $cur.BaseType.Resolve()
            } catch {
                break
            }
        }
        $depth++
    }
    return $null
}

$hookResults = @()
foreach ($h in $spec.hooks) {
    $tname = $h.typeName
    $mname = $h.methodName
    $isBclOrOptional = ($tname -like "System.*" -or $tname -like "Sentry*" -or $tname -in @("HttpClient", "ClientWebSocket"))

    $entry = $null
    $resolvedTname = $tname
    foreach ($cand in ($tname -split '\|')) {
        if ($cand -and $typeMap.ContainsKey($cand)) {
            $entry = $typeMap[$cand]
            $resolvedTname = $cand
            break
        }
    }

    if ($null -eq $entry) {
        $hookResults += [PSCustomObject]@{
            file = $h.file
            line = $h.line
            typeName = $tname
            methodName = $mname
            risk = $h.risk
            hasParamSignature = $h.hasParamSignature
            status = $(if ($isBclOrOptional) { "OPTIONAL_OR_BCL" } else { "MISSING_TYPE" })
            assembly = ""
            overloadCount = 0
            visibility = ""
            returnType = ""
            signatures = @()
        }
        continue
    }

    $td = $entry.Type
    $methods = @(Find-MethodInHierarchy $td $mname)
    if ($methods.Count -eq 0) {
        $hookResults += [PSCustomObject]@{
            file = $h.file
            line = $h.line
            typeName = $tname
            methodName = $mname
            risk = $h.risk
            hasParamSignature = $h.hasParamSignature
            status = "DEAD_PATCH"
            assembly = $entry.Assembly
            overloadCount = 0
            visibility = ""
            returnType = ""
            signatures = @()
        }
        continue
    }

    $sigs = @()
    $anyNonPublic = $false
    foreach ($m in $methods) {
        if (-not $m.IsPublic) { $anyNonPublic = $true }
        $pStr = ($m.Parameters | ForEach-Object { $_.ParameterType.Name + " " + $_.Name }) -join ", "
        $sigs += ($m.ReturnType.Name + " " + $m.Name + "(" + $pStr + ")")
    }

    $st = "ALIVE"
    if ($methods.Count -gt 1 -and (-not $h.hasParamSignature)) {
        $st = "AMBIGUOUS_OVERLOAD"
    }

    $hookResults += [PSCustomObject]@{
        file = $h.file
        line = $h.line
        typeName = $tname
        methodName = $mname
        risk = $h.risk
        hasParamSignature = $h.hasParamSignature
        status = $st
        assembly = $entry.Assembly
        overloadCount = $methods.Count
        visibility = $(if ($anyNonPublic) { "NonPublic" } else { "Public" })
        returnType = $methods[0].ReturnType.FullName
        signatures = $sigs
    }
}

$fieldResults = @()
foreach ($f in $spec.fields) {
    $tname = $f.typeName
    $fname = $f.fieldName
    $fEntry = $null
    foreach ($tc in ($tname -split '\|')) {
        if ($tc -and $typeMap.ContainsKey($tc)) { $fEntry = $typeMap[$tc]; break }
    }
    if ($null -eq $fEntry) {
        $fieldResults += [PSCustomObject]@{
            file = $f.file; line = $f.line; typeName = $tname; fieldName = $fname;
            isBackingField = $f.isBackingField; status = "MISSING_TYPE"; fieldType = ""
        }
        continue
    }
    $fld = $null
    foreach ($fc in ($fname -split '\|')) {
        if ($fc) {
            $fld = Find-FieldInHierarchy $fEntry.Type $fc
            if ($null -ne $fld) { break }
        }
    }
    if ($null -eq $fld) {
        $hasProp = $false
        foreach ($fc in ($fname -split '\|')) {
            $curP = $fEntry.Type
            $dP = 0
            while ($null -ne $curP -and $dP -lt 12) {
                foreach ($pr in $curP.Properties) {
                    if ($pr.Name -eq $fc) { $hasProp = $true; break }
                }
                if ($hasProp -or $null -eq $curP.BaseType) { break }
                if ($typeMap.ContainsKey($curP.BaseType.FullName)) { $curP = $typeMap[$curP.BaseType.FullName].Type } else { break }
                $dP++
            }
            if ($hasProp) { break }
        }
        $fieldResults += [PSCustomObject]@{
            file = $f.file; line = $f.line; typeName = $tname; fieldName = $fname;
            isBackingField = $f.isBackingField; status = $(if ($hasProp) { "ALIVE" } else { "MISSING_FIELD" }); fieldType = $(if ($hasProp) { "(Property)" } else { "" })
        }
    } else {
        $fieldResults += [PSCustomObject]@{
            file = $f.file; line = $f.line; typeName = $tname; fieldName = $fname;
            isBackingField = $f.isBackingField; status = "ALIVE"; fieldType = $fld.FieldType.FullName
        }
    }
}

# 额外：比对 ext/BazaarGameShared.dll 与 live Steam Managed/BazaarGameShared.dll 的 MessagePack [Key(n)] 契约
function Get-MsgPackSchema($dllPath) {
    $map = @{}
    if (-not (Test-Path $dllPath)) { return $map }
    $r = New-Object Mono.Cecil.DefaultAssemblyResolver
    $r.AddSearchDirectory((Split-Path $dllPath -Parent))
    $rp = New-Object Mono.Cecil.ReaderParameters
    $rp.AssemblyResolver = $r
    $asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($dllPath, $rp)
    foreach ($t in $asm.MainModule.GetTypes()) {
        $hasMp = $false
        foreach ($ca in $t.CustomAttributes) {
            if ($ca.AttributeType.Name -eq "MessagePackObjectAttribute") { $hasMp = $true; break }
        }
        if (-not $hasMp) { continue }
        $keys = @{}
        foreach ($p in $t.Properties) {
            foreach ($ca in $p.CustomAttributes) {
                if ($ca.AttributeType.Name -eq "KeyAttribute" -and $ca.ConstructorArguments.Count -gt 0) {
                    $kVal = [string]$ca.ConstructorArguments[0].Value
                    $keys[$kVal] = ($p.Name + ":" + $p.PropertyType.FullName)
                }
            }
        }
        foreach ($fl in $t.Fields) {
            foreach ($ca in $fl.CustomAttributes) {
                if ($ca.AttributeType.Name -eq "KeyAttribute" -and $ca.ConstructorArguments.Count -gt 0) {
                    $kVal = [string]$ca.ConstructorArguments[0].Value
                    $keys[$kVal] = ($fl.Name + ":" + $fl.FieldType.FullName)
                }
            }
        }
        $map[$t.FullName] = $keys
    }
    return $map
}

$mpDrifts = @()
$mpCheckedTypes = 0
$liveShared = Join-Path $ManagedDir "BazaarGameShared.dll"
if ($ExtSharedDll -and (Test-Path $ExtSharedDll) -and (Test-Path $liveShared)) {
    $extSchema = Get-MsgPackSchema $ExtSharedDll
    $liveSchema = Get-MsgPackSchema $liveShared
    $mpCheckedTypes = $extSchema.Count
    foreach ($tKey in $extSchema.Keys) {
        if (-not $liveSchema.ContainsKey($tKey)) {
            $mpDrifts += [PSCustomObject]@{ type = $tKey; detail = "DTO 类型在 live Steam DLL 中已消失" }
            continue
        }
        $eKeys = $extSchema[$tKey]
        $lKeys = $liveSchema[$tKey]
        foreach ($k in $eKeys.Keys) {
            if (-not $lKeys.ContainsKey($k)) {
                $mpDrifts += [PSCustomObject]@{ type = $tKey; detail = "Key($k) 已移除 (原: $($eKeys[$k]))" }
            } elseif ($lKeys[$k] -ne $eKeys[$k]) {
                $mpDrifts += [PSCustomObject]@{ type = $tKey; detail = "Key($k) 签名变更: $($eKeys[$k]) -> $($lKeys[$k])" }
            }
        }
        foreach ($k in $lKeys.Keys) {
            if (-not $eKeys.ContainsKey($k)) {
                $mpDrifts += [PSCustomObject]@{ type = $tKey; detail = "新增 Key($k): $($lKeys[$k])" }
            }
        }
    }
}

$outObj = [PSCustomObject]@{
    loadedAssemblies = $loadedAssemblies
    indexedTypeCount = $typeMap.Count
    hooks = $hookResults
    fields = $fieldResults
    messagePackCheckedTypes = $mpCheckedTypes
    messagePackDrifts = $mpDrifts
}

$outObj | ConvertTo-Json -Depth 8 | Set-Content -Path $OutputJson -Encoding UTF8
"""


def run_stage4_harmony_check(
    launcher_dir: pathlib.Path,
    managed_dir: pathlib.Path | None,
    cecil_dll: pathlib.Path | None,
    ext_shared_dll: pathlib.Path | None,
) -> dict[str, Any]:
    hooks, fields = scan_launcher_hooks_and_fields(launcher_dir)

    if not managed_dir or not managed_dir.is_dir():
        return {
            "status": "YELLOW",
            "skipped": True,
            "reason": f"未找到 Steam Managed DLL 目录: {managed_dir}",
            "scannedHooks": len(hooks),
            "scannedFields": len(fields),
        }

    if not cecil_dll or not cecil_dll.is_file():
        return {
            "status": "YELLOW",
            "skipped": True,
            "reason": "未找到 Mono.Cecil.dll，无法离线解析 Managed DLL 元数据。",
            "scannedHooks": len(hooks),
            "scannedFields": len(fields),
        }

    with tempfile.TemporaryDirectory(prefix="compat_doctor_") as tmpdir:
        tmp_path = pathlib.Path(tmpdir)
        ps1_path = tmp_path / "verify_cecil.ps1"
        in_json = tmp_path / "input.json"
        out_json = tmp_path / "output.json"

        ps1_path.write_text(CECIL_PS1_SCRIPT, encoding="utf-8")
        in_json.write_text(json.dumps({"hooks": hooks, "fields": fields}, ensure_ascii=False), encoding="utf-8")

        cmd = [
            "pwsh",
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            str(ps1_path),
            "-CecilDll",
            str(cecil_dll),
            "-ManagedDir",
            str(managed_dir),
            "-InputJson",
            str(in_json),
            "-OutputJson",
            str(out_json),
            "-ExtSharedDll",
            str(ext_shared_dll) if (ext_shared_dll and ext_shared_dll.is_file()) else "",
        ]
        proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=90)
        if proc.returncode != 0 or not out_json.is_file():
            return {
                "status": "RED",
                "skipped": False,
                "error": f"Mono.Cecil 核验进程失败 (exit={proc.returncode}): {proc.stderr.strip() or proc.stdout.strip()}",
                "scannedHooks": len(hooks),
                "scannedFields": len(fields),
            }

        cecil_data = json.loads(out_json.read_text(encoding="utf-8-sig"))

    hook_rows = cecil_data.get("hooks") or []
    if isinstance(hook_rows, dict):
        hook_rows = [hook_rows]
    field_rows = cecil_data.get("fields") or []
    if isinstance(field_rows, dict):
        field_rows = [field_rows]
    mp_drifts = cecil_data.get("messagePackDrifts") or []
    if isinstance(mp_drifts, dict):
        mp_drifts = [mp_drifts]

    game_hooks = [h for h in hook_rows if h["status"] != "OPTIONAL_OR_BCL"]
    alive_hooks = [h for h in game_hooks if h["status"] in ("ALIVE", "AMBIGUOUS_OVERLOAD")]
    dead_patches = [h for h in game_hooks if h["status"] in ("DEAD_PATCH", "MISSING_TYPE")]
    ambiguous = [h for h in game_hooks if h["status"] == "AMBIGUOUS_OVERLOAD"]
    non_public_hooks = [h for h in alive_hooks if h.get("visibility") == "NonPublic"]

    alive_fields = [f for f in field_rows if f["status"] == "ALIVE"]
    missing_fields = [f for f in field_rows if f["status"] != "ALIVE"]
    backing_fields = [f for f in field_rows if f.get("isBackingField")]

    p0_broken = [h for h in dead_patches if h.get("risk") == "P0"]
    survival_pct = round(100.0 * len(alive_hooks) / len(game_hooks), 2) if game_hooks else 100.0

    status = "GREEN"
    if mp_drifts or missing_fields:
        status = "RED"
    elif dead_patches or ambiguous:
        # 若为已知低危死补丁（非 P0）给 YELLOW；若是 P0 死补丁仍给 YELLOW/RED 按严重度区分
        status = "RED" if any(d["methodName"] not in ("Awake", "Start") for d in p0_broken) else "YELLOW"

    return {
        "status": status,
        "skipped": False,
        "managedDir": str(managed_dir),
        "cecilDll": str(cecil_dll),
        "loadedAssemblies": cecil_data.get("loadedAssemblies", []),
        "indexedTypeCount": cecil_data.get("indexedTypeCount", 0),
        "summary": {
            "totalScannedHooks": len(hook_rows),
            "gameDllHooks": len(game_hooks),
            "aliveHooks": len(alive_hooks),
            "deadPatchCount": len(dead_patches),
            "ambiguousOverloadCount": len(ambiguous),
            "nonPublicHookCount": len(non_public_hooks),
            "hookSurvivalPct": survival_pct,
            "totalScannedFields": len(field_rows),
            "aliveFields": len(alive_fields),
            "missingFields": len(missing_fields),
            "backingFieldsCount": len(backing_fields),
            "messagePackCheckedTypes": cecil_data.get("messagePackCheckedTypes", 0),
            "messagePackDriftCount": len(mp_drifts),
        },
        "deadPatches": dead_patches,
        "ambiguousOverloads": ambiguous,
        "missingFields": missing_fields,
        "messagePackDrifts": mp_drifts,
    }


# ============================================================================
# Stage 5: 健康评分与简体中文 Markdown / JSON 报告生成
# ============================================================================


# ============================================================================
# Stage 5: 双端对称架构与 Android IL2CPP Hook 契约硬门禁
# ============================================================================

ANDROID_REPO_DEFAULT = pathlib.Path(r".-android")


def scan_android_hooks_and_contracts(android_repo: pathlib.Path) -> dict[str, Any]:
    native_dir = android_repo / "native-hook"
    if not native_dir.is_dir():
        return {"skipped": True, "reason": f"未找到安卓 native-hook 目录: {native_dir}", "hooks": [], "violations": []}

    violations: list[str] = []

    # 1) #132 引用指针取址 & 禁裸 DobbyHook
    bad_fsv = [
        re.compile(r"field_(?:static_)?set_value\s*\([^;]*,\s*&\s*(?:null\w*|nullptr)\s*\)", re.IGNORECASE),
        re.compile(r"field_(?:static_)?set_value\s*\([^;]*,\s*&\s*(?:\w*(?:Ptr|Obj|Card|Str|Arr|Del|List|Dict|Ref))\s*\)"),
    ]
    global_cls: dict[str, str] = {}
    for path in sorted(native_dir.glob("*.[ch]pp")):
        t = path.read_text(encoding="utf-8", errors="replace")
        for m in re.finditer(r'\b(g_\w+)\s*=\s*(?:BazaarCompat::)?FindClass\(\s*"([^"]*)"\s*,\s*"([^"]+)"\s*\)', t):
            cand = f"{m.group(2)}.{m.group(3)}".strip(".")
            prev = global_cls.get(m.group(1), "").split("|") if global_cls.get(m.group(1)) else []
            if cand not in prev:
                global_cls[m.group(1)] = "|".join(prev + [cand])
        cur_fn = ""
        for lineno, line in enumerate(t.splitlines(), 1):
            code = line.split("//", 1)[0]
            m_fn = re.match(r"^static\s+[\w:*&<>\s]+\s+(\w+)\s*\(", code)
            if m_fn:
                cur_fn = m_fn.group(1)
            for pat in bad_fsv:
                if pat.search(code):
                    violations.append(f"[Android #132] {path.name}:{lineno}: {line.strip()}")
            if "DobbyHook(" in code and cur_fn not in ("SafeInstallHook", "InstallX64SafeHook"):
                violations.append(f"[Android RawDobby] {path.name}:{lineno}: 禁止绕过 SafeInstallHook 直接调用 DobbyHook")
            if re.search(r'FindPropGetterInHierarchy\s*\([^,]+,\s*"Instance"\s*\)', code) and cur_fn != "BindSingletonAccessor":
                violations.append(
                    f"[Android SingletonFieldBug] {path.name}:{lineno}: 禁止裸调 FindPropGetterInHierarchy(..., 'Instance')"
                    "（原版 Singleton<T>.Instance 为静态字段而非属性，必须统一使用 BindSingletonAccessor + ReadSingletonInstance）"
                )

    # 2) 解析全部 SafeInstallHook 目标与重复碰撞检查
    global_m: dict[str, tuple[str, str, str, str]] = {}
    for path in sorted(native_dir.glob("*.[ch]pp")):
        t = path.read_text(encoding="utf-8", errors="replace")
        lcls = dict(global_cls)
        for m in re.finditer(r'\b(\w+)\s*=\s*(?:BazaarCompat::)?FindClass\(\s*"([^"]*)"\s*,\s*"([^"]+)"\s*\)', t):
            full = f"{m.group(2)}.{m.group(3)}".strip(".")
            prev = lcls.get(m.group(1), "").split("|") if lcls.get(m.group(1)) else []
            if full not in prev:
                lcls[m.group(1)] = "|".join(prev + [full])
        for m in re.finditer(
            r'\b(g_\w+)\s*=\s*(?:BazaarCompat::)?(FindMethodByNameAndParams|FindMethodInHierarchy|FindPropGetterInHierarchy|FindPropSetterInHierarchy)\(\s*([A-Za-z0-9_:]+)\s*,\s*"([^"]+)"(?:\s*,\s*(\d+))?(?:\s*,\s*"([^"]+)")?',
            t,
        ):
            kind, cv, mn, pc, p0 = m.group(2), m.group(3).split("::")[-1], m.group(4), m.group(5) or "0", m.group(6) or ""
            if "Getter" in kind:
                mn, pc = "get_" + mn, "0"
            elif "Setter" in kind:
                mn, pc = "set_" + mn, "1"
            global_m[m.group(1)] = (lcls.get(cv, cv), mn, pc, p0)

    hooks_out: list[dict[str, Any]] = []
    by_sig: dict[tuple[str, str, str, str], list[str]] = defaultdict(list)
    for path in sorted(native_dir.glob("*.[ch]pp")):
        lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
        lcls = dict(global_cls)
        lm = dict(global_m)
        for idx, line in enumerate(lines):
            if re.match(r"^static\s+\w+\s+\w+\s*\(", line):
                lcls = dict(global_cls)
                lm = dict(global_m)
            for m in re.finditer(r'\b(\w+)\s*=\s*(?:BazaarCompat::)?FindClass\(\s*"([^"]*)"\s*,\s*"([^"]+)"\s*\)', line):
                full = f"{m.group(2)}.{m.group(3)}".strip(".")
                if f"if (!{m.group(1)})" in line and lcls.get(m.group(1)):
                    prev = lcls[m.group(1)].split("|")
                    if full not in prev:
                        lcls[m.group(1)] = "|".join(prev + [full])
                else:
                    lcls[m.group(1)] = full
            for m in re.finditer(
                r'\b(\w+)\s*=\s*(?:BazaarCompat::)?(FindMethodByNameAndParams|FindMethodInHierarchy|FindPropGetterInHierarchy|FindPropSetterInHierarchy)\(\s*([A-Za-z0-9_:]+)\s*,\s*"([^"]+)"(?:\s*,\s*(\d+))?(?:\s*,\s*"([^"]+)")?',
                line,
            ):
                mv, kind, cv, mn, pc, p0 = m.group(1), m.group(2), m.group(3).split("::")[-1], m.group(4), m.group(5) or "0", m.group(6) or ""
                if "Getter" in kind:
                    mn, pc = "get_" + mn, "0"
                elif "Setter" in kind:
                    mn, pc = "set_" + mn, "1"
                lm[mv] = (lcls.get(cv, cv), mn, pc, p0)
            if "FindMethodByNameAndParamTypes(" in line:
                pt_window = " ".join(ln.split("//", 1)[0].strip() for ln in lines[idx : min(len(lines), idx + 4)])
                pm = re.search(
                    r'\b(\w+)\s*=\s*(?:BazaarCompat::)?FindMethodByNameAndParamTypes\(\s*([A-Za-z0-9_:]+)\s*,\s*"([^"]+)"\s*,\s*[A-Za-z0-9_:]+\s*,\s*(\d+)',
                    pt_window,
                )
                if pm:
                    mv, cv, mn, pc = pm.group(1), pm.group(2).split("::")[-1], pm.group(3), pm.group(4)
                    lm[mv] = (lcls.get(cv, cv), mn, pc, "")
            if "SafeInstallHook(" in line and not (path.name == "bazaar_mod_bridge.cpp" and "const MethodInfo* m" in line):
                raw_window = " ".join(ln.split("//", 1)[0].strip() for ln in lines[idx : min(len(lines), idx + 8)])
                pos = raw_window.find("SafeInstallHook(")
                depth, end_pos = 0, len(raw_window)
                for ci in range(pos + len("SafeInstallHook"), len(raw_window)):
                    if raw_window[ci] == "(":
                        depth += 1
                    elif raw_window[ci] == ")":
                        depth -= 1
                        if depth == 0:
                            end_pos = ci + 1
                            break
                chunk = raw_window[pos:end_pos]
                q = re.findall(r'"([^"]+)"', chunk)
                label = q[-1] if q else "?"
                im = re.search(
                    r'^SafeInstallHook\(\s*(?:BazaarCompat::)?(FindMethodByNameAndParams|FindMethodInHierarchy|FindPropGetterInHierarchy|FindPropSetterInHierarchy)\(\s*([A-Za-z0-9_:]+)\s*,\s*"([^"]+)"(?:\s*,\s*(\d+))?(?:\s*,\s*"([^"]+)")?',
                    chunk,
                )
                if im:
                    kind, cv, mn, pc, p0 = im.group(1), im.group(2).split("::")[-1], im.group(3), im.group(4) or "0", im.group(5) or ""
                    if "Getter" in kind:
                        mn, pc = "get_" + mn, "0"
                    elif "Setter" in kind:
                        mn, pc = "set_" + mn, "1"
                    cname = lcls.get(cv, cv)
                else:
                    arg0 = chunk.split("SafeInstallHook(", 1)[1].split(",", 1)[0].strip().split("::")[-1]
                    cname, mn, pc, p0 = lm.get(arg0, (arg0, "?", "?", ""))
                short_cls = cname.split("|")[0].split(".")[-1]
                if short_cls in ("nestedCls", "?") or mn == "?":
                    continue
                by_sig[(short_cls, mn, pc, p0)].append(f"{path.name}:{idx+1}[{label}]")
                hooks_out.append({
                    "file": path.name,
                    "line": idx + 1,
                    "typeName": cname,
                    "methodName": mn,
                    "hasParamSignature": True,
                    "paramSignatureRaw": f"arity={pc}",
                    "risk": "P1",
                })

    for sig, locs in sorted(by_sig.items()):
        if len(locs) > 1:
            violations.append(f"[Android 重复Hook] {sig} 被重复注册: {', '.join(locs)}")

    return {"skipped": False, "hooks": hooks_out, "violations": violations}


ZERO_SHELL_BANNED_SYMBOLS: tuple[str, ...] = (
    "BuiltinVisualFallbackMap",
    "kHextechDonorSkillGuid",
    "TrySynthesizeVirtualHextechCard",
    "s_virtualHextechProtoSkillBlob",
    "SilverDonorSkillId",
    "GoldDonorSkillId",
    "PrismaticDonorSkillId",
    "DEFAULT_STEP_VISUAL",
    "DEFAULT_EVENT_VISUAL",
    "DEFAULT_ITEM_SMALL_VISUAL",
    "CustomToBaseVisualId",
)

ZERO_SHELL_FALLBACK_GUID = "5e17cfc3-25c0-4a74-8a33-07ee972e6f6e"
ZERO_SHELL_FALLBACK_GUID_FILES: tuple[str, ...] = (
    "src/BazaarCore/Mods/ModRegistry.cs",
    "src/BazaarServer/Game/ShopEngine.cs",
    "src/BazaarServer/Game/EncounterStepEngine.cs",
    "src/BazaarServer/Arena/ArenaDuelService.cs",
)

ZERO_SHELL_REQUIRED_ART_KEY_SLOTS: tuple[tuple[str, str], ...] = (
    ("Item", "Small"),
    ("Item", "Medium"),
    ("Item", "Large"),
    ("Skill", "*"),
    ("EncounterStep", "*"),
    ("EventEncounter", "*"),
    ("CombatEncounter", "*"),
    ("PedestalEncounter", "*"),
)


def _strip_c_style_comments(src: str) -> str:
    no_block = re.sub(r"/\*.*?\*/", "", src, flags=re.S)
    return "\n".join(ln.split("//", 1)[0] for ln in no_block.splitlines())


def _find_json_keys_recursive(node: Any, target_lower: str, trail: str = "$") -> list[tuple[str, Any]]:
    hits: list[tuple[str, Any]] = []
    if isinstance(node, dict):
        for k, v in node.items():
            sub_trail = f"{trail}.{k}"
            if isinstance(k, str) and k.lower() == target_lower:
                hits.append((sub_trail, v))
            hits.extend(_find_json_keys_recursive(v, target_lower, sub_trail))
    elif isinstance(node, list):
        for idx, item in enumerate(node):
            hits.extend(_find_json_keys_recursive(item, target_lower, f"{trail}[{idx}]"))
    return hits


def run_zero_shell_architecture_gate(
    repo_root: pathlib.Path,
    android_repo: pathlib.Path,
) -> tuple[list[str], list[str]]:
    """
    ZeroShellArchitectureGate（底层「永不借壳」永久机械化硬门禁）：
      ① 扫描 mods/**/*.json、TestFixtures/mods/**/*.json 与 .agents/skills/bazaar-mod-creator/examples/*.json，硬拦任何 baseVisualTemplateId；
      ② 扫描双仓核心源码（src/** 非测试代码 + android native-hook/**），硬拦 11 个已废除借壳符号回流及 4 处核心文件中的 5e17cfc3 通用兜底；
      ③ 验证 StandaloneCardIdentity.cs 的 CleanArtKeyRegistry 8 组纯净 ArtKey 与 FarmFreshIngredientsSafeArtKey 100% 命中 GameData.db + valid_card_ids.json 合法原版卡（0 死资产）。
    """
    checks_passed: list[str] = []
    violations: list[str] = []

    # 严检 ①：内置/示例 Mod 与 Skill 示例 JSON 零 baseVisualTemplateId
    mod_json_roots = [
        repo_root / "mods",
        repo_root / "src" / "BazaarCore.Tests" / "TestFixtures" / "mods",
        repo_root / ".agents" / "skills" / "bazaar-mod-creator" / "examples",
    ]
    json_checked = 0
    json_errs: list[str] = []
    for root_dir in mod_json_roots:
        if not root_dir.is_dir():
            continue
        for jf in sorted(root_dir.rglob("*.json")):
            if not jf.is_file():
                continue
            json_checked += 1
            rel = jf.relative_to(repo_root).as_posix()
            raw = jf.read_text(encoding="utf-8-sig", errors="replace")
            try:
                parsed = json.loads(raw)
                hits = _find_json_keys_recursive(parsed, "basevisualtemplateid")
                for trail, val in hits:
                    json_errs.append(
                        f"[ZeroShell ModJson] {rel} ({trail}={val!r}): 禁止包含已废弃的借壳字段 baseVisualTemplateId"
                    )
            except Exception:
                if re.search(r'"baseVisualTemplateId"\s*:', raw, re.IGNORECASE):
                    json_errs.append(
                        f"[ZeroShell ModJson] {rel}: 禁止包含已废弃的借壳字段 baseVisualTemplateId"
                    )
    if json_errs:
        violations.extend(json_errs)
    else:
        checks_passed.append(f"ZeroShell 严检 ① 通过：已扫 {json_checked} 份内置/示例 Mod 与 Skill 示例 JSON，0 处 baseVisualTemplateId")

    # 严检 ②：双仓核心源码黑名单借壳符号与通用 5e17cfc3 兜底回流硬拦
    sym_regex = re.compile(r"\b(?:" + "|".join(re.escape(s) for s in ZERO_SHELL_BANNED_SYMBOLS) + r")\b")
    src_errs: list[str] = []
    scan_roots: list[tuple[pathlib.Path, pathlib.Path, tuple[str, ...]]] = [
        (repo_root / "src", repo_root, (".cs", ".js", ".html")),
    ]
    if android_repo.is_dir() and (android_repo / "native-hook").is_dir():
        scan_roots.append((android_repo / "native-hook", android_repo, (".cpp", ".hpp", ".h", ".cc")))

    src_scanned = 0
    for scan_dir, base_root, exts in scan_roots:
        if not scan_dir.is_dir():
            continue
        for fp in sorted(scan_dir.rglob("*")):
            if not fp.is_file() or fp.suffix.lower() not in exts:
                continue
            if any(part in ("bin", "obj", "BazaarCore.Tests", "TestFixtures") for part in fp.parts):
                continue
            src_scanned += 1
            rel = fp.relative_to(base_root).as_posix()
            clean = _strip_c_style_comments(fp.read_text(encoding="utf-8", errors="ignore"))
            for m in sym_regex.finditer(clean):
                line_no = clean.count("\n", 0, m.start()) + 1
                prefix = "Android " if base_root == android_repo else ""
                src_errs.append(
                    f"[ZeroShell BannedSymbol] {prefix}{rel}:{line_no}: 检测到已废除借壳符号回流 `{m.group(0)}`"
                )

    for rel_fb in ZERO_SHELL_FALLBACK_GUID_FILES:
        fp = repo_root / rel_fb
        if not fp.is_file():
            continue
        clean = _strip_c_style_comments(fp.read_text(encoding="utf-8", errors="ignore"))
        for m in re.finditer(re.escape(ZERO_SHELL_FALLBACK_GUID), clean, re.IGNORECASE):
            line_no = clean.count("\n", 0, m.start()) + 1
            src_errs.append(
                f"[ZeroShell FallbackGuid] {rel_fb}:{line_no}: 禁止重新引入通用兜底借壳 GUID {ZERO_SHELL_FALLBACK_GUID}"
            )

    if src_errs:
        violations.extend(src_errs)
    else:
        checks_passed.append(
            f"ZeroShell 严检 ② 通过：已扫双仓 {src_scanned} 份核心源码，0 处废除借壳黑名单符号回流，0 处 5e17cfc3 通用兜底"
        )

    # 严检 ③：StandaloneCardIdentity.cs 的 CleanArtKeyRegistry 8 组纯净 ArtKey 100% 命中 GameData.db + valid_card_ids.json
    art_errs: list[str] = []
    p_sci = repo_root / "src" / "BazaarCore" / "Models" / "StandaloneCardIdentity.cs"
    p_overlay = repo_root / "src" / "BazaarServer" / "Data" / "DynamicGameDataOverlayBuilder.cs"
    if not p_sci.is_file():
        art_errs.append("[ZeroShell Identity] 缺少零借壳唯一身份内核 src/BazaarCore/Models/StandaloneCardIdentity.cs")
    if not p_overlay.is_file():
        art_errs.append("[ZeroShell Overlay] 缺少服务端动态库合成器 src/BazaarServer/Data/DynamicGameDataOverlayBuilder.cs")

    parsed_registry: dict[tuple[str, str], str] = {}
    farm_fresh_art_key: str | None = None
    if p_sci.is_file():
        sci_clean = _strip_c_style_comments(p_sci.read_text(encoding="utf-8", errors="ignore"))
        if "CleanArtKeyRegistry" not in sci_clean:
            art_errs.append("[ZeroShell ArtKey] StandaloneCardIdentity.cs 缺少 CleanArtKeyRegistry 声明")
        for m in re.finditer(
            r'\(\s*"(Item|Skill|EncounterStep|EventEncounter|CombatEncounter|PedestalEncounter)"\s*,\s*"(Small|Medium|Large|\*)"\s*\)[^"\n;]{0,30}"([^"]+)"',
            sci_clean,
        ):
            parsed_registry[(m.group(1), m.group(2))] = m.group(3)
        m_ff = re.search(r'FarmFreshIngredientsSafeArtKey\s*=\s*"([^"]+)"', sci_clean)
        if m_ff:
            farm_fresh_art_key = m_ff.group(1)

        missing_slots = [slot for slot in ZERO_SHELL_REQUIRED_ART_KEY_SLOTS if slot not in parsed_registry]
        if missing_slots:
            art_errs.append(
                "[ZeroShell ArtKey] CleanArtKeyRegistry 缺少必需槽位: "
                + ", ".join(f"({t}, {s})" for t, s in missing_slots)
            )

        db_path = repo_root / "dist" / "data" / "GameData.db"
        wl_path = repo_root / "dist" / "data" / "valid_card_ids.json"
        if db_path.is_file() and wl_path.is_file() and parsed_registry:
            try:
                wl_raw = json.loads(wl_path.read_text(encoding="utf-8"))
                valid_ids = {
                    str(x).strip().lower()
                    for x in (wl_raw if isinstance(wl_raw, list) else wl_raw.get("valid_ids", []))
                    if isinstance(x, str) and x.strip()
                }
                valid_cards: list[tuple[str, str, str]] = []
                conn = sqlite3.connect(f"file:{db_path}?mode=ro", uri=True)
                try:
                    for cid, blob in conn.execute("SELECT Id, Data FROM cards"):
                        cid_l = str(cid).strip().lower()
                        if cid_l not in valid_ids:
                            continue
                        obj = json.loads(blob.decode("utf-8") if isinstance(blob, (bytes, bytearray)) else str(blob))
                        ak = str(obj.get("ArtKey") or "").strip()
                        if ak:
                            valid_cards.append((str(obj.get("Type") or ""), str(obj.get("Size") or ""), ak))
                finally:
                    conn.close()

                for (ctype, csize), art_key in sorted(parsed_registry.items()):
                    matched = any(
                        t == ctype and (csize == "*" or s == csize) and ak == art_key
                        for t, s, ak in valid_cards
                    )
                    if not matched:
                        art_errs.append(
                            f"[ZeroShell ArtKey] CleanArtKeyRegistry[({ctype}, {csize})]='{art_key}' 未在 GameData.db + valid_card_ids.json 命中合法原版卡"
                        )
                if farm_fresh_art_key:
                    ff_ok = any(ak == farm_fresh_art_key for _, _, ak in valid_cards)
                    if not ff_ok:
                        art_errs.append(
                            f"[ZeroShell ArtKey] FarmFreshIngredientsSafeArtKey='{farm_fresh_art_key}' 未在 GameData.db + valid_card_ids.json 命中合法原版卡"
                        )
            except Exception as ex:
                art_errs.append(f"[ZeroShell ArtKey] 校验 GameData.db + valid_card_ids.json 失败: {ex}")
        elif not db_path.is_file() or not wl_path.is_file():
            art_errs.append("[ZeroShell ArtKey] 缺少 dist/data/GameData.db 或 dist/data/valid_card_ids.json，无法验证 8 组纯净 ArtKey")

    if art_errs:
        violations.extend(art_errs)
    else:
        checks_passed.append(
            f"ZeroShell 严检 ③ 通过：CleanArtKeyRegistry 全部 {len(parsed_registry)}/8 组纯净 ArtKey（及 4101c951 原位 ArtKey）100% 命中 GameData.db + valid_card_ids.json 合法原版卡"
        )

    return checks_passed, violations


LAYER3_CORE_STABILITY_CLASSES: tuple[str, ...] = (
    "BoardManager",
    "CarpetController",
    "TransitionInComponent",
    "TransitionOutComponent",
    "NewDayTransitionController",
    "Projectile",
    "AbilityVFX",
    "CardVFXController",
    "ExperienceBarController",
    "EncounterPicker",
    "EncounterPickerMapController",
    "PooledScrollRectBase",
    "TooltipParentComponent",
    "CardTooltipController",
    "CardController",
    "SearchOpponentTransition",
    "LevelUpVisualController",
    "LevelUpState",
)

# ============================================================================
# Stage 5 (v17.2): Android C++ IL2CPP 反射查找全量静态体检引擎（IL2CPP Reflection Gate）
# ============================================================================

# 显式带理由白名单：仅允许「已知 1.0.13269 线上安卓 APK 不含、新版 Steam PTR 含有的可选前向兼容符号」
# 与「Unity IL2CPP 托管代码裁剪掉的可选性能微调 API」（严禁把业务静默 nullptr 死符号塞进此处！）
ANDROID_REFLECTION_OPTIONAL_APK_CLASSES: dict[str, str] = {
    "UnityEngine.Scripting.GarbageCollector": "Unity IL2CPP Android 裁剪的可选增量 GC 调节类，调用点已判空降级",
    "Networking.ActiveRunSummaryDto": "新版 Steam PTR 服务端对局摘要 DTO（1.0.13269 安卓 APK 不存在），可选前向兼容",
    "TheBazaar.UI.Components.ScrollingText.ScrollingTextTypeEntry": "嵌套类 ScrollingTextTypeConfigSO/ScrollingTextTypeEntry，下文紧跟 il2cpp_field_get_type 动态反射元素类型兜底",
}

ANDROID_REFLECTION_OPTIONAL_APK_MEMBERS: dict[tuple[str, str], str] = {
    # 1.0.13269-prod 安卓 APK 与 Steam PTR 新版增量差异（PC Managed DLL 100% 存活，安卓端均有显式判空或替代逻辑）
    ("BoardManager", "EnsureCurrentEncounterPortraitAsync"): "Steam PTR 新增立绘兜底方法（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "SetStorageOpenFromSystemAsync"): "Steam PTR 新增系统开合储物箱接口（1.0.13269 APK 无），调用点已判空降级至 ToggleStorage",
    ("BoardManager", "IsReadOnlyInspectionMode"): "Steam PTR 新增只读检视状态属性（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "SetReadOnlyInspectionMode"): "Steam PTR 新增只读检视开关（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "IsStorageOpeningBlocked"): "Steam PTR 新增储物箱开关锁方法（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "IsObservedBoardViewActive"): "Steam PTR 新增观战/检视视图判断（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "AllowInteractionIgnoringSimHandlers"): "Steam PTR 新增忽略 Sim 锁属性（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "_boardStatePresentationLoadRequestVersion"): "Steam PTR 新增面板加载代次字段（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "InvalidateBoardStatePresentationLoadRequests"): "Steam PTR 新增加载代次失效方法（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "ReconcilePresentationAfterStateSyncAsync"): "Steam PTR 新增同步后表现对账方法（1.0.13269 APK 无），可选前向 Hook",
    ("BoardManager", "RemoveCardFromAnimationQueues"): "Steam PTR 新增动画队列摘卡方法（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "ForceExitReplayState"): "Steam PTR 新增回放强退方法（1.0.13269 APK 无），调用点已判空",
    ("BoardManager", "_skipNextReveal"): "Steam PTR 新增跳过下一次翻牌字段（1.0.13269 APK 无），调用点已判空",
    ("ItemController", "CancelDragFromSystemTransition"): "Steam PTR 新增系统过场取消拖拽方法（1.0.13269 APK 无），调用点已判空",
    ("AppState", "GameSimHandlerProcessing"): "Steam PTR 新增 Sim 处理状态属性（1.0.13269 APK 无），调用点已判空",
    ("CollectionManager", "GetHeroSkinByAssetId"): "Steam PTR 新增按资产 ID 查皮肤方法（1.0.13269 APK 无），可选前向 Hook",
    ("RunConfigurationCache", "TryGetPersistedInitializedRunState"): "Steam PTR 新增缓存对局态查询（1.0.13269 APK 无），可选前向 Hook",
    ("RunConfigurationCache", "UpdateFromHttpClient"): "Steam PTR 新增 HTTP 刷新配置缓存方法（1.0.13269 APK 无），可选前向 Hook",
    ("RunConfigurationData", "NumberOfDefeats"): "Steam PTR 新增败场数字段（1.0.13269 APK 无），调用点已判空",
    ("NetworkManager", "HandleCommandErrorMessage"): "Steam PTR 新增命令错误回调（1.0.13269 APK 无），可选前向 Hook",
    # Unity IL2CPP Android 构建托管代码裁剪的可选性能微调 / 审计 API（PC Managed DLL 100% 存活，调用点均判空）
    ("Application", "backgroundLoadingPriority"): "Unity IL2CPP 裁剪的可选后台加载优先级属性，调用点已判空",
    ("QualitySettings", "softParticles"): "Unity IL2CPP 裁剪的可选画质调节属性，调用点已判空",
    ("QualitySettings", "realtimeReflectionProbes"): "Unity IL2CPP 裁剪的可选画质调节属性，调用点已判空",
    ("QualitySettings", "anisotropicFiltering"): "Unity IL2CPP 裁剪的可选画质调节属性，调用点已判空",
    ("QualitySettings", "skinWeights"): "Unity IL2CPP 裁剪的可选画质调节属性，调用点已判空",
    ("QualitySettings", "asyncUploadTimeSlice"): "Unity IL2CPP 裁剪的可选异步纹理上传调节属性，调用点已判空",
    ("QualitySettings", "asyncUploadBufferSize"): "Unity IL2CPP 裁剪的可选异步纹理上传调节属性，调用点已判空",
    ("QualitySettings", "asyncUploadPersistentBuffer"): "Unity IL2CPP 裁剪的可选异步纹理上传调节属性，调用点已判空",
    ("QualitySettings", "maxQueuedFrames"): "Unity IL2CPP 裁剪的可选渲染帧队列调节属性，调用点已判空",
    ("GarbageCollector", "incrementalTimeSliceNanoseconds"): "Unity IL2CPP 裁剪的可选增量 GC 调节属性，调用点已判空",
    ("GarbageCollector", "CollectIncremental"): "Unity IL2CPP 裁剪的可选增量 GC 触发方法，调用点已判空",
    ("Physics", "SyncTransforms"): "Unity IL2CPP 裁剪的可选物理变换同步方法，调用点已判空",
    ("AssetBundle", "LoadAllAssets"): "Gate3 离线审计脚本按需探测的可选重载，调用点有 LoadAllAssetsAsync 兜底",
    ("GraphicsSettings", "defaultRenderPipeline"): "Unity IL2CPP 裁剪的可选管线属性，有 renderPipelineAsset 主路径兜底",
    ("GC", "WaitForPendingFinalizers"): "Unity IL2CPP 裁剪的可选 GC 终结器等待方法，调用点已判空",
    ("PlayableHandle", "GetSpeed"): "Unity IL2CPP 裁剪的可选 PlayableHandle 读速方法，调用点已判空直接写速",
}


def _strip_c_comments_preserve_lines(src: str) -> list[str]:
    """剥离 C/C++ 块注释与行注释（保留字符串字面量内的 // 且严格保持 1-based 行号不变）。"""
    def _repl_block(m: re.Match[str]) -> str:
        return "\n" * m.group(0).count("\n")

    no_block = re.sub(r"/\*.*?\*/", _repl_block, src, flags=re.S)
    out: list[str] = []
    for ln in no_block.splitlines():
        in_str = False
        esc = False
        cut = len(ln)
        for i, ch in enumerate(ln):
            if esc:
                esc = False
                continue
            if ch == "\\" and in_str:
                esc = True
                continue
            if ch == '"':
                in_str = not in_str
            elif not in_str and ch == "/" and i + 1 < len(ln) and ln[i + 1] == "/":
                cut = i
                break
        out.append(ln[:cut])
    return out


def load_android_apk_metadata_strings(android_repo: pathlib.Path) -> tuple[pathlib.Path | None, set[str]]:
    """从真实安卓 APK 内读取 assets/bin/Data/Managed/Metadata/global-metadata.dat 全量标识符字符串池。"""
    candidates = (
        android_repo / "build" / "_slim_base_13659" / "lite_base.apk",
        android_repo / "input" / "TheBazaar_21.0_official.apk",
        android_repo / "input" / "game_android_TheBazaar.apk",
        android_repo / "build" / "_slim_base" / "lite_base.apk",
        android_repo / "build" / "_slim_base" / "TheBazaar_Slim_ASTC6x6.apk",
    )
    apk_path = first_existing(*candidates)
    if not apk_path:
        return None, set()
    try:
        with zipfile.ZipFile(apk_path, "r") as zf:
            meta_member = next((n for n in zf.namelist() if n.endswith("global-metadata.dat")), None)
            if not meta_member:
                return apk_path, set()
            data = zf.read(meta_member)
    except Exception:
        return apk_path, set()

    if len(data) < 64:
        return apk_path, set()
    magic = struct.unpack_from("<I", data, 0)[0]
    if magic != 0xFAB11BAF:
        return apk_path, set()

    hdr = struct.unpack_from("<40I", data, 0)
    # IL2CPP v29/v31/v39 标准 header[8]/header[9] 即 stringOffset / stringSize；自动自校验 "BoardManager"
    str_off, str_sz = hdr[8], hdr[9]
    if not (0 < str_off < len(data) and 0 < str_sz <= len(data) - str_off and b"BoardManager\x00" in data[str_off : str_off + str_sz]):
        # 兜底遍历 header pair 定位含 BoardManager\0 的标识符字符串段
        found_pair = None
        for i in range(2, 38, 2):
            off, sz = hdr[i], hdr[i + 1]
            if 0 < off < len(data) and 65536 <= sz <= len(data) - off:
                chunk = data[off : off + sz]
                if b"BoardManager\x00" in chunk and b"CardTooltipController\x00" in chunk:
                    found_pair = (off, sz)
                    break
        if not found_pair:
            return apk_path, set()
        str_off, str_sz = found_pair

    strings: set[str] = set()
    for raw in data[str_off : str_off + str_sz].split(b"\x00"):
        if raw and all(32 <= b < 127 for b in raw):
            strings.add(raw.decode("ascii"))
    return apk_path, strings


_RE_AN_FIND_CLASS_ASSIGN = re.compile(
    r'\b(\w+)\s*=\s*(?:[A-Za-z0-9_:]+\s*\?\s*)?(?:BazaarCompat::)?FindClass\(\s*"([^"]*)"\s*,\s*"([^"]+)"\s*\)'
)
_RE_AN_FIND_CLASS_CALL = re.compile(
    r'(?:(?P<lhs>\w+)\s*=\s*)?(?:BazaarCompat::)?FindClass\(\s*"(?P<ns>[^"]*)"\s*,\s*"(?P<name>[^"]+)"\s*\)'
)
_RE_AN_CLS_ALIAS = re.compile(
    r'\b(?:Il2CppClass\s*\*\s*)?(\w+)\s*=\s*(?:BazaarCompat::)?(g_cls\w+|cls\w+|s_cls\w+)\s*;'
)
_RE_AN_REFLECT_CALL = re.compile(
    r'(?:(?P<lhs>(?:[A-Za-z0-9_]+::)?\w+)\s*=\s*)?'
    r'(?:[A-Za-z0-9_.*&!()\s<>:]+\?\s*)?'
    r'(?:BazaarCompat::|g_il2cpp\.)?'
    r'(?P<fn>FindMethodByNameAndParamTypes|FindMethodByNameAndParams|FindMethodInHierarchyBridge|FindMethodInHierarchy|FindMethod|'
    r'FindFieldInHierarchy|FindField|FindPropGetterInHierarchy|FindPropSetterInHierarchy|FindBridgePropSetterInHierarchy|'
    r'FindNestedClass|class_get_method_from_name|class_get_field_from_name|class_get_property_from_name)\s*'
    r'\(\s*(?P<cls_expr>[^,\n;]+?)\s*,\s*"(?P<name>[^"]+)"'
    r'(?:\s*,\s*(?P<arity>-?\d+))?'
)
_RE_AN_REFLECT_HEAD = re.compile(
    r"\b(?:FindMethodByNameAndParamTypes|FindMethodByNameAndParams|FindMethodInHierarchyBridge|FindMethodInHierarchy|FindMethod|"
    r"FindFieldInHierarchy|FindField|FindPropGetterInHierarchy|FindPropSetterInHierarchy|FindBridgePropSetterInHierarchy|"
    r"FindNestedClass|class_get_method_from_name|class_get_field_from_name|class_get_property_from_name)\s*\("
)
_RE_AN_READ_STR_PROP = re.compile(
    r'\bReadStringProperty\s*\(\s*[^,\n;]+?\s*,\s*"([^"]+)"\s*\)'
)


def extract_android_reflection_lookups_from_sources(
    source_map: dict[str, str],
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], list[dict[str, Any]]]:
    """静态提取 Android C++ 源代码中全部 FindClass 组、成员反射查找与 ReadStringProperty 列表。"""
    # Pass 1: 收集全仓全局类指针（g_cls* / s_cls*）
    global_cls: dict[str, list[str]] = defaultdict(list)
    stripped_files: dict[str, list[str]] = {}
    for fname, raw_src in sorted(source_map.items()):
        lines = _strip_c_comments_preserve_lines(raw_src)
        stripped_files[fname] = lines
        for ln in lines:
            for m in _RE_AN_FIND_CLASS_ASSIGN.finditer(ln):
                var, ns, name = m.group(1), m.group(2), m.group(3)
                if var.startswith(("g_", "s_")):
                    full = f"{ns}.{name}".strip(".")
                    if full not in global_cls[var]:
                        global_cls[var].append(full)

    class_groups: list[dict[str, Any]] = []
    member_lookups: list[dict[str, Any]] = []
    read_str_props: list[dict[str, Any]] = []

    # Pass 2: 逐文件按函数作用域解析（支持 namespace 缩进函数重置 lcls + 1~3 行跨行反射调用）
    for fname, lines in stripped_files.items():
        lcls: dict[str, list[str]] = {k: list(v) for k, v in global_cls.items()}
        seen_lookups: set[tuple[int, str, str, int]] = set()
        for idx, ln in enumerate(lines, 1):
            stripped_ln = ln.strip()
            if (
                "=" not in stripped_ln
                and not stripped_ln.endswith(";")
                and not stripped_ln.startswith(("if", "else", "for", "while", "switch", "return", "case", "catch", "namespace", "struct", "class"))
                and re.match(r"^\s*(?:static\s+|inline\s+)?(?:const\s+)?[A-Za-z_][\w:*&<>\s]+\s+\w+\s*\(", ln)
            ):
                lcls = {k: list(v) for k, v in global_cls.items()}

            for m in _RE_AN_FIND_CLASS_ASSIGN.finditer(ln):
                var, ns, name = m.group(1), m.group(2), m.group(3)
                full = f"{ns}.{name}".strip(".")
                prev_ln = lines[idx - 2] if idx >= 2 else ""
                is_fb = (f"if (!{var})" in ln) or ("||" in ln[:m.start()]) or (f"!{var}" in prev_ln)
                if is_fb and var in lcls:
                    if full not in lcls[var]:
                        lcls[var].append(full)
                else:
                    lcls[var] = [full]

            # 归并同类短名在相邻 <=10 行内的 FindClass 回退链（覆盖 if(!c) c=... 与 if(c1=...) else if(c2=...)）
            for m in _RE_AN_FIND_CLASS_CALL.finditer(ln):
                lhs, ns, name = (m.group("lhs") or ""), m.group("ns"), m.group("name")
                full = f"{ns}.{name}".strip(".")
                short_base = name.split("+")[-1]
                if (
                    class_groups
                    and class_groups[-1]["file"] == fname
                    and class_groups[-1]["shortBase"] == short_base
                    and (idx - class_groups[-1]["lastLine"]) <= 10
                ):
                    if full not in class_groups[-1]["candidates"]:
                        class_groups[-1]["candidates"].append(full)
                    class_groups[-1]["lastLine"] = idx
                else:
                    class_groups.append({
                        "file": fname,
                        "line": idx,
                        "lastLine": idx,
                        "lhs": lhs,
                        "shortBase": short_base,
                        "candidates": [full],
                    })

            for m in _RE_AN_CLS_ALIAS.finditer(ln):
                dst, src = m.group(1), m.group(2)
                if src in lcls:
                    lcls[dst] = list(lcls[src])

            for m in _RE_AN_READ_STR_PROP.finditer(ln):
                read_str_props.append({"file": fname, "line": idx, "prop": m.group(1)})

            def _record_reflect_match(m: re.Match[str], line_no: int) -> None:
                fn = m.group("fn")
                lhs = (m.group("lhs") or "").strip()
                cls_expr = m.group("cls_expr").strip()
                member = m.group("name")
                arity = m.group("arity")
                arity_int = int(arity) if arity is not None else -1
                dedup_key = (line_no, fn, member, arity_int)
                if dedup_key in seen_lookups:
                    return
                seen_lookups.add(dedup_key)
                cls_key = cls_expr.split("::")[-1].strip()
                m_inl = _RE_AN_FIND_CLASS_CALL.search(cls_expr)
                if m_inl:
                    cands = [f"{m_inl.group('ns')}.{m_inl.group('name')}".strip(".")]
                elif cls_key in lcls:
                    cands = list(lcls[cls_key])
                elif cls_key in global_cls:
                    cands = list(global_cls[cls_key])
                else:
                    cands = []

                if "Field" in fn or fn == "class_get_field_from_name":
                    kind = "field"
                elif "PropGetter" in fn:
                    kind = "prop_get"
                elif "PropSetter" in fn:
                    kind = "prop_set"
                elif fn == "class_get_property_from_name":
                    kind = "prop"
                elif "Nested" in fn:
                    kind = "nested"
                else:
                    kind = "method"

                member_lookups.append({
                    "idx": len(member_lookups),
                    "file": fname,
                    "line": line_no,
                    "fn": fn,
                    "kind": kind,
                    "lhs": lhs,
                    "clsExpr": cls_expr,
                    "clsCandidates": cands,
                    "member": member,
                    "arity": arity_int,
                })

            single_line_spans: list[tuple[int, int]] = []
            for m in _RE_AN_REFLECT_CALL.finditer(ln):
                single_line_spans.append((m.start(), m.end()))
                _record_reflect_match(m, idx)

            # 跨行折行调用（1~3 行）：若当前行出现反射函数头但未被单行正则匹配，拼接后续至多 2 行精确提取并保留起始行号
            for hm in _RE_AN_REFLECT_HEAD.finditer(ln):
                if any(s <= hm.start() < e for s, e in single_line_spans):
                    continue
                if idx < len(lines):
                    joined = " ".join(s.strip() for s in lines[idx - 1 : min(len(lines), idx + 3)])
                    for mm in _RE_AN_REFLECT_CALL.finditer(joined):
                        if mm.group("fn") in ln[hm.start() : hm.end()]:
                            _record_reflect_match(mm, idx)
                            break

    return class_groups, member_lookups, read_str_props


ANDROID_CECIL_AUDIT_PS1_SCRIPT = r"""
param(
    [string]$CecilDll,
    [string]$ManagedDir,
    [string]$InputJson,
    [string]$OutputJson
)

$ErrorActionPreference = "Stop"
Add-Type -Path $CecilDll

$spec = Get-Content -Raw -Encoding UTF8 $InputJson | ConvertFrom-Json

$resolver = New-Object Mono.Cecil.DefaultAssemblyResolver
$resolver.AddSearchDirectory($ManagedDir)
$rp = New-Object Mono.Cecil.ReaderParameters
$rp.AssemblyResolver = $resolver
$rp.ReadSymbols = $false

$exactTypeMap = @{}
$shortTypeMap = @{}
$dllFiles = Get-ChildItem -Path $ManagedDir -Filter "*.dll" | Sort-Object {
    if ($_.Name -in @("TheBazaarRuntime.dll", "BazaarGameClient.dll", "BazaarGameShared.dll", "BazaarBattleService.dll", "Assembly-CSharp.dll")) { 0 }
    elseif ($_.Name -like "Bazaar*" -or $_.Name -like "TheBazaar*" -or $_.Name -like "Tempo*") { 1 }
    else { 2 }
}, Name

foreach ($f in $dllFiles) {
    try {
        $asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($f.FullName, $rp)
        foreach ($t in $asm.MainModule.GetTypes()) {
            $full = $t.FullName
            $rec = @{ Type = $t; Assembly = $f.Name }
            if (-not $exactTypeMap.ContainsKey($full)) {
                $exactTypeMap[$full] = $rec
            }
            if ($full.Contains('/')) {
                $clrFull = $full.Replace('/', '+')
                if (-not $exactTypeMap.ContainsKey($clrFull)) {
                    $exactTypeMap[$clrFull] = $rec
                }
            }
            if (-not $shortTypeMap.ContainsKey($t.Name)) {
                $shortTypeMap[$t.Name] = New-Object System.Collections.ArrayList
            }
            [void]$shortTypeMap[$t.Name].Add($rec)
        }
    } catch {}
}

function Get-Hierarchy($td) {
    $list = @()
    $cur = $td
    $depth = 0
    while ($null -ne $cur -and $depth -lt 15) {
        $list += $cur
        if ($null -eq $cur.BaseType) { break }
        $bk = $cur.BaseType.FullName
        if ($exactTypeMap.ContainsKey($bk)) {
            $cur = $exactTypeMap[$bk].Type
        } else {
            try { $cur = $cur.BaseType.Resolve() } catch { break }
        }
        $depth++
    }
    return $list
}

function Resolve-TypeRecords([string]$cand) {
    if (-not $cand) { return @() }
    if ($exactTypeMap.ContainsKey($cand)) { return @($exactTypeMap[$cand]) }
    # 若候选带命名空间但未精确命中，不再盲退到其他命名空间同名类，由 classGroups 抓出命名空间错配！
    if (-not $cand.Contains('.') -and $shortTypeMap.ContainsKey($cand)) {
        return @($shortTypeMap[$cand])
    }
    return @()
}

# 1. 原有 Stage 5 Android SafeInstallHook 存活核验
$hookResults = @()
foreach ($h in @($spec.hooks)) {
    if ($null -eq $h) { continue }
    $tname = [string]$h.typeName
    $mname = [string]$h.methodName
    $isBclOrOpt = ($tname -like "System.*" -or $tname -like "Sentry*" -or $tname -like "UnityEngine.*")
    $entry = $null
    foreach ($cand in ($tname -split '\|')) {
        $recs = @(Resolve-TypeRecords $cand)
        if ($recs.Count -gt 0) { $entry = $recs[0]; break }
        if ($cand.Contains('.')) {
            $short = $cand.Split('.')[-1]
            if ($shortTypeMap.ContainsKey($short)) { $entry = $shortTypeMap[$short][0]; break }
        }
    }
    if ($null -eq $entry) {
        $hookResults += [PSCustomObject]@{
            file = $h.file; line = $h.line; typeName = $tname; methodName = $mname;
            status = $(if ($isBclOrOpt) { "OPTIONAL_OR_BCL" } else { "MISSING_TYPE" })
        }
        continue
    }
    $hier = Get-Hierarchy $entry.Type
    $found = $false
    foreach ($ht in $hier) {
        foreach ($mm in $ht.Methods) {
            if ($mm.Name -eq $mname) { $found = $true; break }
        }
        if ($found) { break }
    }
    $hookResults += [PSCustomObject]@{
        file = $h.file; line = $h.line; typeName = $tname; methodName = $mname;
        status = $(if ($found) { "ALIVE" } else { "DEAD_PATCH" })
    }
}

# 2. v17.2 FindClass 精确 (ns, name) 对校验
$classGroupResults = @()
$cgIdx = 0
foreach ($cg in @($spec.classGroups)) {
    if ($null -eq $cg) { continue }
    $matchedExact = $false
    foreach ($cand in @($cg.candidates)) {
        if ($cand -and $exactTypeMap.ContainsKey($cand)) { $matchedExact = $true; break }
    }
    if ($matchedExact) {
        $classGroupResults += [PSCustomObject]@{ idx = $cgIdx; status = "OK"; actual = @() }
    } else {
        $shortBase = [string]$cg.shortBase
        $actuals = @()
        if ($shortBase -and $shortTypeMap.ContainsKey($shortBase)) {
            $actuals = @($shortTypeMap[$shortBase] | ForEach-Object { $_.Type.FullName } | Select-Object -Unique)
        }
        $st = if ($actuals.Count -gt 0) { "WRONG_NAMESPACE" } else { "MISSING_CLASS" }
        $classGroupResults += [PSCustomObject]@{ idx = $cgIdx; status = $st; actual = $actuals }
    }
    $cgIdx++
}

# 3. v17.2 全量成员反射查找核验（精确继承链 + A 类显式接口名检测 + 属性/字段错配 + 参数个数错配）
$memberResults = @()
foreach ($q in @($spec.memberLookups)) {
    if ($null -eq $q) { continue }
    $cands = @($q.clsCandidates)
    $resolvedTypes = @()
    foreach ($c in $cands) {
        $recs = @(Resolve-TypeRecords $c)
        foreach ($r in $recs) { $resolvedTypes += $r.Type }
    }
    if ($resolvedTypes.Count -eq 0) {
        $memberResults += [PSCustomObject]@{ idx = $q.idx; status = "UNRESOLVED_CLASS"; detail = "" }
        continue
    }

    $kind = [string]$q.kind
    $member = [string]$q.member
    $arity = [int]$q.arity
    $foundExact = $false
    $foundArityMismatch = @()
    $explicitMatches = @()
    $foundPropInstead = $false

    foreach ($td in $resolvedTypes) {
        $hier = Get-Hierarchy $td
        foreach ($h in $hier) {
            if ($kind -eq "field") {
                foreach ($fl in $h.Fields) {
                    if ($fl.Name -eq $member) { $foundExact = $true; break }
                }
                if (-not $foundExact) {
                    foreach ($pr in $h.Properties) {
                        if ($pr.Name -eq $member) { $foundPropInstead = $true }
                    }
                }
            } elseif ($kind -eq "prop_get" -or $kind -eq "prop_set" -or $kind -eq "prop") {
                $targetM = if ($kind -eq "prop_get") { "get_" + $member } elseif ($kind -eq "prop_set") { "set_" + $member } else { "" }
                foreach ($pr in $h.Properties) {
                    if ($pr.Name -eq $member) {
                        if ($kind -eq "prop") { $foundExact = $true }
                        elseif ($kind -eq "prop_get" -and $null -ne $pr.GetMethod) { $foundExact = $true }
                        elseif ($kind -eq "prop_set" -and $null -ne $pr.SetMethod) { $foundExact = $true }
                    }
                    if ($pr.Name.EndsWith("." + $member)) {
                        $explicitMatches += ($h.FullName + "::" + $pr.Name)
                    }
                }
                if (-not $foundExact -and $targetM) {
                    foreach ($mm in $h.Methods) {
                        if ($mm.Name -eq $targetM) { $foundExact = $true }
                        elseif ($mm.Name.EndsWith("." + $targetM)) {
                            $explicitMatches += ($h.FullName + "::" + $mm.Name)
                        }
                    }
                }
            } elseif ($kind -eq "nested") {
                foreach ($nt in $h.NestedTypes) {
                    if ($nt.Name -eq $member) { $foundExact = $true; break }
                }
            } else {
                foreach ($mm in $h.Methods) {
                    if ($mm.Name -eq $member) {
                        if ($arity -lt 0 -or $mm.Parameters.Count -eq $arity) {
                            $foundExact = $true
                        } else {
                            $foundArityMismatch += "$($mm.Name)($($mm.Parameters.Count))"
                        }
                    } elseif ($mm.Name.EndsWith("." + $member)) {
                        if ($arity -lt 0 -or $mm.Parameters.Count -eq $arity) {
                            $explicitMatches += ($h.FullName + "::" + $mm.Name + "(" + $mm.Parameters.Count + ")")
                        }
                    }
                }
            }
            if ($foundExact) { break }
        }
        if ($foundExact) { break }
    }

    if ($foundExact) {
        $memberResults += [PSCustomObject]@{ idx = $q.idx; status = "OK"; detail = "" }
    } elseif ($explicitMatches.Count -gt 0) {
        $memberResults += [PSCustomObject]@{ idx = $q.idx; status = "EXPLICIT_INTERFACE_BUG"; detail = (($explicitMatches | Select-Object -Unique) -join "; ") }
    } elseif ($foundArityMismatch.Count -gt 0) {
        $memberResults += [PSCustomObject]@{ idx = $q.idx; status = "ARITY_MISMATCH"; detail = (($foundArityMismatch | Select-Object -Unique) -join "; ") }
    } elseif ($foundPropInstead) {
        $memberResults += [PSCustomObject]@{ idx = $q.idx; status = "IS_PROPERTY_NOT_FIELD"; detail = "目标层级上存在同名 Property 而非 Field（请改用 FindPropGetterInHierarchy 或 <Prop>k__BackingField）" }
    } else {
        $memberResults += [PSCustomObject]@{ idx = $q.idx; status = "MISSING_ON_CLASS"; detail = "" }
    }
}

[PSCustomObject]@{
    hooks = $hookResults
    classGroups = $classGroupResults
    memberLookups = $memberResults
} | ConvertTo-Json -Depth 7 | Set-Content -Path $OutputJson -Encoding UTF8
"""


def _is_optional_apk_member(cls_candidates: list[str], member: str) -> bool:
    for c in cls_candidates:
        short = c.split(".")[-1].split("+")[-1]
        if (short, member) in ANDROID_REFLECTION_OPTIONAL_APK_MEMBERS:
            return True
    return False


def _member_exists_in_apk_meta(item: dict[str, Any], meta_strings: set[str]) -> bool:
    m = item["member"]
    k = item["kind"]
    if k == "prop_get":
        return (m in meta_strings) or (("get_" + m) in meta_strings)
    if k == "prop_set":
        return (m in meta_strings) or (("set_" + m) in meta_strings)
    if k == "prop":
        return (m in meta_strings) or (("get_" + m) in meta_strings) or (("set_" + m) in meta_strings)
    return m in meta_strings


def run_android_il2cpp_reflection_gate(
    source_map: dict[str, str],
    a_hooks: list[dict[str, Any]],
    managed_dir: pathlib.Path | None,
    cecil_dll: pathlib.Path | None,
    apk_meta_strings: set[str],
) -> tuple[list[str], list[str], dict[str, Any], list[dict[str, Any]]]:
    """
    v17.2 Android C++ 反射查找全量静态体检引擎（IL2CPP Reflection Gate）：
      单次 Mono.Cecil 进程同时完成：
        1) 原有 SafeInstallHook 符号存活核验；
        2) 全部 FindClass(ns, name) 精确命名空间组校验；
        3) 全部 FindMethod/FindField/FindProp/FindNested 成员反射查找（A 类显式接口名坑 + B 类零命中死符号/属性当字段/参数错配）。
    """
    checks_passed: list[str] = []
    violations: list[str] = []
    class_groups, member_lookups, read_str_props = extract_android_reflection_lookups_from_sources(source_map)
    summary: dict[str, Any] = {
        "scannedClassGroups": len(class_groups),
        "scannedMemberLookups": len(member_lookups),
        "scannedReadStringProps": len(read_str_props),
        "apkMetaStringsCount": len(apk_meta_strings),
        "explicitInterfaceBugs": 0,
        "wrongNamespaceBugs": 0,
        "zeroHitDeadLookups": 0,
        "optionalNewerApkAllowed": 0,
    }

    if not (managed_dir and managed_dir.is_dir() and cecil_dll and cecil_dll.is_file()):
        # 无 Managed DLL 时仅做 APK global-metadata.dat 存在性兜底
        hook_rows: list[dict[str, Any]] = []
        if apk_meta_strings:
            for item in member_lookups:
                if not _member_exists_in_apk_meta(item, apk_meta_strings) and not _is_optional_apk_member(item["clsCandidates"], item["member"]):
                    summary["zeroHitDeadLookups"] += 1
                    violations.append(
                        f"[Android IL2CPP Reflection B-Class ZeroHit] {item['file']}:{item['line']} {item['fn']}({item['clsExpr']}, \"{item['member']}\") 在 APK global-metadata.dat 全库 0 命中"
                    )
        return checks_passed, violations, summary, hook_rows

    with tempfile.TemporaryDirectory(prefix="compat_doctor_android_v172_") as td:
        tp = pathlib.Path(td)
        ps1 = tp / "audit_android.ps1"
        inj = tp / "in.json"
        outj = tp / "out.json"
        ps1.write_text(ANDROID_CECIL_AUDIT_PS1_SCRIPT, encoding="utf-8")
        inj.write_text(
            json.dumps(
                {
                    "hooks": a_hooks,
                    "classGroups": class_groups,
                    "memberLookups": member_lookups,
                },
                ensure_ascii=False,
            ),
            encoding="utf-8",
        )
        proc = subprocess.run(
            [
                "pwsh", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", str(ps1),
                "-CecilDll", str(cecil_dll),
                "-ManagedDir", str(managed_dir),
                "-InputJson", str(inj),
                "-OutputJson", str(outj),
            ],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=120,
        )
        if proc.returncode != 0 or not outj.is_file():
            violations.append(
                f"[Android IL2CPP Reflection] Mono.Cecil 离线反射核验失败 (exit={proc.returncode}): {proc.stderr.strip() or proc.stdout.strip()}"
            )
            return checks_passed, violations, summary, []
        cd = json.loads(outj.read_text(encoding="utf-8-sig"))

    hook_rows = cd.get("hooks") or []
    if isinstance(hook_rows, dict):
        hook_rows = [hook_rows]
    cg_rows = cd.get("classGroups") or []
    if isinstance(cg_rows, dict):
        cg_rows = [cg_rows]
    ml_rows = cd.get("memberLookups") or []
    if isinstance(ml_rows, dict):
        ml_rows = [ml_rows]

    # 检测 PC Steam Managed 是否领先于 Android lite_base.apk（例如 PC 已升至 S21 PTR 含 Bazaar.Sdk.dll，
    # 而官方 Android 底包仍停留在 S20 v1.0.13269 含 AccessTokenProvider）。
    # 该状态下绝不放水：对 PC 新版删除的旧类/旧成员，必须经真实 APK global-metadata.dat 实证存在才放行，
    # 任何两头皆无的死符号、显式接口名坑、错命名空间、属性当字段或非登记参数错配仍立即拦截。
    pc_ahead_of_android_apk = bool(
        managed_dir
        and (managed_dir / "Bazaar.Sdk.dll").is_file()
        and apk_meta_strings
        and ("AccessTokenProvider" in apk_meta_strings)
    )
    S20_TO_S21_KNOWN_ARITY_EVOLUTIONS: set[tuple[str, str, int]] = {
        ("BoardManager", "SpawnCards", 5),
        ("BoardManager", "SpawnCards", 6),
        ("TutorialSequenceSpawnerComponent", "PreloadHeroTutorial", 1),
        ("AssetLoader", "GenerateUICard", 3),
        ("HealthBarController", "UpdateMaxHealth", 3),
    }

    def _is_game_type_candidate(cand: str) -> bool:
        return not cand.startswith(("UnityEngine.", "System.", "DG.", "TMPro."))

    summary["pcAheadOfAndroidApk"] = pc_ahead_of_android_apk
    summary["apkOlderVersionVerified"] = 0

    # A) FindClass 精确命名空间组校验
    for cg, res in zip(class_groups, cg_rows):
        st = res.get("status", "OK")
        if st == "OK":
            continue
        cands = cg["candidates"]
        if any(c in ANDROID_REFLECTION_OPTIONAL_APK_CLASSES for c in cands):
            summary["optionalNewerApkAllowed"] += 1
            continue
        if (
            st == "MISSING_CLASS"
            and pc_ahead_of_android_apk
            and any(_is_game_type_candidate(c) and (c.split(".")[-1].split("+")[-1] in apk_meta_strings) for c in cands)
        ):
            summary["apkOlderVersionVerified"] += 1
            continue
        actuals = res.get("actual") or []
        if isinstance(actuals, str):
            actuals = [actuals]
        summary["wrongNamespaceBugs"] += 1
        if st == "WRONG_NAMESPACE":
            violations.append(
                f"[Android IL2CPP Reflection WrongNamespace] {cg['file']}:{cg['line']} FindClass 候选 {cands} 全部落空（静默 nullptr），实际类型为 {actuals}"
            )
        else:
            violations.append(
                f"[Android IL2CPP Reflection MissingClass] {cg['file']}:{cg['line']} FindClass 候选 {cands} 在 Managed DLL 全库 0 命中"
            )

    # B) 成员查找归并回退链（1. 同文件同 lhs <=6 行；2. 同文件同类同成员名 <=6 行防 field/prop 与 5/6 参双绑误报）
    ml_by_idx = {r["idx"]: r for r in ml_rows}
    for item in member_lookups:
        r = ml_by_idx.get(item["idx"], {"status": "UNRESOLVED_CLASS", "detail": ""})
        item["cecilStatus"] = r["status"]
        item["cecilDetail"] = r.get("detail") or ""
        item["inApkMeta"] = (not apk_meta_strings) or _member_exists_in_apk_meta(item, apk_meta_strings)

    # 按同 lhs 建回退组
    lhs_groups: list[list[dict[str, Any]]] = []
    for item in member_lookups:
        if (
            item["lhs"]
            and lhs_groups
            and lhs_groups[-1][-1]["file"] == item["file"]
            and lhs_groups[-1][-1]["lhs"] == item["lhs"]
            and (item["line"] - lhs_groups[-1][-1]["line"]) <= 6
        ):
            lhs_groups[-1].append(item)
        else:
            lhs_groups.append([item])
    for grp in lhs_groups:
        grp_cecil_ok = any(x["cecilStatus"] == "OK" for x in grp)
        grp_meta_ok = any(x["inApkMeta"] for x in grp)
        grp_has_explicit = any("." in x["member"] and not x["member"].startswith(".") for x in grp)
        for x in grp:
            x["groupCecilOk"] = grp_cecil_ok
            x["groupMetaOk"] = grp_meta_ok
            x["groupHasExplicit"] = grp_has_explicit

    # 识别同文件同类同成员名相邻双绑（如 FindField + FindPropGetter 或 SpawnCards(5) + SpawnCards(6)）
    sibling_ok_indices: set[int] = set()
    for i, a in enumerate(member_lookups):
        if a["cecilStatus"] == "OK":
            continue
        a_cls = tuple(a["clsCandidates"])
        if not a_cls:
            continue
        for j in range(max(0, i - 8), min(len(member_lookups), i + 9)):
            if i == j:
                continue
            b = member_lookups[j]
            if (
                b["file"] == a["file"]
                and abs(b["line"] - a["line"]) <= 6
                and b["member"] == a["member"]
                and tuple(b["clsCandidates"]) == a_cls
                and b["cecilStatus"] == "OK"
            ):
                sibling_ok_indices.add(a["idx"])
                break

    for item in member_lookups:
        st = item["cecilStatus"]
        has_working_fallback = item["groupCecilOk"] or (item["idx"] in sibling_ok_indices)
        is_opt = _is_optional_apk_member(item["clsCandidates"], item["member"])

        # A 类（显式接口名坑）：目标类仅有显式接口名（如 INodeSequence.ReturnToPool）却只搜了裸名！
        if st == "EXPLICIT_INTERFACE_BUG":
            if not item["groupHasExplicit"]:
                summary["explicitInterfaceBugs"] += 1
                violations.append(
                    f"[Android IL2CPP Reflection A-Class ExplicitInterface] {item['file']}:{item['line']} "
                    f"{item['fn']}({item['clsCandidates']}, \"{item['member']}\") 仅搜裸名静默返回 nullptr，"
                    f"目标类实际只存在显式接口名: {item['cecilDetail']}"
                )
            continue

        # B 类（类层级实查失败且无有效回退链）
        if st in ("MISSING_ON_CLASS", "IS_PROPERTY_NOT_FIELD", "ARITY_MISMATCH"):
            if has_working_fallback:
                continue
            if is_opt:
                summary["optionalNewerApkAllowed"] += 1
                continue
            if pc_ahead_of_android_apk and item["inApkMeta"] and all(_is_game_type_candidate(c) for c in (item["clsCandidates"] or [])):
                if st == "MISSING_ON_CLASS":
                    summary["apkOlderVersionVerified"] += 1
                    continue
                if st == "ARITY_MISMATCH":
                    cls_shorts = [c.split(".")[-1].split("+")[-1] for c in (item["clsCandidates"] or [])]
                    if any((cs, item["member"], item["arity"]) in S20_TO_S21_KNOWN_ARITY_EVOLUTIONS for cs in cls_shorts):
                        summary["apkOlderVersionVerified"] += 1
                        continue
            summary["zeroHitDeadLookups"] += 1
            detail_part = f" ({item['cecilDetail']})" if item["cecilDetail"] else ""
            violations.append(
                f"[Android IL2CPP Reflection B-Class {st}] {item['file']}:{item['line']} "
                f"{item['fn']}({item['clsCandidates']}, \"{item['member']}\", arity={item['arity']}) 0 命中静默 nullptr{detail_part}"
            )
            continue

        # C 类（APK 真实 global-metadata.dat 全库 0 命中：区分已声明的可选新版/裁剪符号 vs 静默死查找）
        if apk_meta_strings and not item["inApkMeta"]:
            if item["groupMetaOk"] or (item["idx"] in sibling_ok_indices):
                continue
            if is_opt:
                summary["optionalNewerApkAllowed"] += 1
                continue
            summary["zeroHitDeadLookups"] += 1
            violations.append(
                f"[Android IL2CPP Reflection B-Class ZeroHitApkMeta] {item['file']}:{item['line']} "
                f"{item['fn']}({item['clsCandidates'] or item['clsExpr']}, \"{item['member']}\") 在真实 APK global-metadata.dat 0 命中且未在可选白名单带理由声明"
            )

    # D) ReadStringProperty 属性名在 APK global-metadata.dat 存在性校验
    if apk_meta_strings:
        for rp in read_str_props:
            p = rp["prop"]
            if p not in apk_meta_strings and ("get_" + p) not in apk_meta_strings:
                summary["zeroHitDeadLookups"] += 1
                violations.append(
                    f"[Android IL2CPP Reflection B-Class ReadStringProperty] {rp['file']}:{rp['line']} ReadStringProperty(..., \"{p}\") 在真实 APK global-metadata.dat 0 命中"
                )

    if not violations:
        checks_passed.append(
            f"Layer4 Android IL2CPP 全量反射体检通过（已扫 {len(class_groups)} 组 FindClass + {len(member_lookups)} 处成员反射 + {len(read_str_props)} 处 ReadStringProperty，"
            f"校验 APK {len(apk_meta_strings):,} 元数据字符串：0 显式接口名坑 / 0 错命名空间 / 0 未声明死反射，已登记可选新版/裁剪符号 {summary['optionalNewerApkAllowed']} 处）"
        )

    return checks_passed, violations, summary, hook_rows


def run_self_test_il2cpp_reflection(
    android_repo: pathlib.Path,
    managed_dir: pathlib.Path | None,
    cecil_dll: pathlib.Path | None,
) -> int:
    """正反例隔离自证（零触碰真实安卓源码）：验证把 INodeSequence.ReturnToPool 改回裸 ReturnToPool 等 5 类地雷 100% 精准拦住。"""
    _, apk_meta = load_android_apk_metadata_strings(android_repo)
    if not (managed_dir and managed_dir.is_dir() and cecil_dll and cecil_dll.is_file()):
        print("[compat_doctor] ❌ 缺少 Steam Managed DLL 或 Mono.Cecil.dll，无法运行 IL2CPP 反射自测", file=sys.stderr)
        return 2

    # 1. 负向地雷测试（6 类致命静默 nullptr 含跨行折行查找，必须 100% 精准命中）
    bad_src = {
        "synthetic_bad.hpp": "\n".join([
            'namespace DemoNs {',
            '    static void BadInit() {',
            '        Il2CppClass* clsNodeComp = FindClass("TheBazaar.SequenceFramework", "NodeSequenceComponent");',
            '        const MethodInfo* mBadRet = FindMethodInHierarchy(clsNodeComp, "ReturnToPool", 0);',
            '        Il2CppClass* clsTp = FindClass("TheBazaar.UI.Tooltips", "TooltipParentComponent");',
            '        const MethodInfo* mBadHide = FindMethodInHierarchy(clsTp, "HideAllTooltips", 0);',
            '        Il2CppClass* clsCh = FindClass("TheBazaar.UI", "CanvasHiderComponent");',
            '        Il2CppClass* clsTween = FindClass("DG.Tweening", "Tween");',
            '        FieldInfo* fBadActive = FindFieldInHierarchy(clsTween, "active");',
            '        Il2CppClass* clsInputSys = FindClass("UnityEngine.InputSystem", "InputSystem");',
            '        const MethodInfo* mBadDisable = FindMethodByNameAndParams(clsInputSys, "DisableDevice", 1);',
            '        const MethodInfo* mBadMultiline = BazaarCompat::FindMethodInHierarchy(',
            '            clsTp, "DefinitelyNonExistentWrappedMethod", 0);',
            '    }',
            '}',
        ])
    }
    _, bad_vios, bad_sum, _ = run_android_il2cpp_reflection_gate(bad_src, [], managed_dir, cecil_dll, apk_meta)
    has_a_explicit = any("A-Class ExplicitInterface" in v and "ReturnToPool" in v for v in bad_vios)
    has_b_hide = any("HideAllTooltips" in v for v in bad_vios)
    has_wrong_ns = any("WrongNamespace" in v and "CanvasHiderComponent" in v for v in bad_vios)
    has_prop_field = any("IS_PROPERTY_NOT_FIELD" in v and "active" in v for v in bad_vios)
    has_arity = any("ARITY_MISMATCH" in v and "DisableDevice" in v for v in bad_vios)
    has_multiline = any("DefinitelyNonExistentWrappedMethod" in v for v in bad_vios)

    # 2. 正向合规测试（含缩进函数隔离验证与跨行合规调用，必须 0 误报）
    good_src = {
        "synthetic_good.hpp": "\n".join([
            'namespace DemoNs {',
            '    static void GoodInitA() {',
            '        Il2CppClass* clsTmp = FindClass("TheBazaar.SequenceFramework", "NodeSequenceComponent");',
            '        const MethodInfo* mGoodRet = FindMethodInHierarchy(',
            '            clsTmp, "TheBazaar.SequenceFramework.INodeSequence.ReturnToPool", 0);',
            '    }',
            '    static void GoodInitB() {',
            '        Il2CppClass* clsTp = FindClass("TheBazaar.UI.Tooltips", "TooltipParentComponent");',
            '        const MethodInfo* mGoodHide = FindMethodInHierarchy(clsTp, "HideCardTooltipController", 0);',
            '        Il2CppClass* clsCh = FindClass("TheBazaar.SequenceFramework", "CanvasHiderComponent");',
            '        const MethodInfo* mGoodVis = FindMethodInHierarchy(clsCh, "SetVisibility", 1);',
            '        Il2CppClass* clsTween = FindClass("DG.Tweening", "Tween");',
            '        const MethodInfo* mGoodActive = FindPropGetterInHierarchy(clsTween, "active");',
            '        Il2CppClass* clsInputSys = FindClass("UnityEngine.InputSystem", "InputSystem");',
            '        const MethodInfo* mGoodDisable = FindMethodByNameAndParams(clsInputSys, "DisableDevice", 2);',
            '        Il2CppClass* clsData = FindClass("TheBazaar", "Data");',
            '        FieldInfo* fEnt = FindFieldInHierarchy(clsData, "Entities");',
            '        const MethodInfo* mEnt = FindPropGetterInHierarchy(clsData, "Entities");',
            '    }',
            '}',
        ])
    }
    _, good_vios, _, _ = run_android_il2cpp_reflection_gate(good_src, [], managed_dir, cecil_dll, apk_meta)

    if not (has_a_explicit and has_b_hide and has_wrong_ns and has_prop_field and has_arity and has_multiline) or good_vios:
        print("[compat_doctor] ❌ IL2CPP_REFLECTION_SELF_TEST_FAILED", file=sys.stderr)
        print("  bad_vios:", bad_vios, file=sys.stderr)
        print("  good_vios:", good_vios, file=sys.stderr)
        return 1

    arm64_st_ok, arm64_st_msg = _self_test_arm64_prologue_decoder()
    if not arm64_st_ok:
        print(f"[compat_doctor] ❌ ARM64_PROLOGUE_SELF_TEST_FAILED: {arm64_st_msg}", file=sys.stderr)
        return 1

    print(
        f"[compat_doctor] IL2CPP_REFLECTION_SELF_TEST_PASSED=True "
        f"(6/6 致命反射地雷 100% 精准拦住: A-Class ExplicitInterface ReturnToPool={has_a_explicit}, "
        f"ZeroHit HideAllTooltips={has_b_hide}, WrongNamespace CanvasHider={has_wrong_ns}, "
        f"PropAsField Tween.active={has_prop_field}, ArityMismatch DisableDevice(1)={has_arity}, "
        f"MultilineWrapped={has_multiline}; 正向 0 误报, apkMetaStrings={len(apk_meta):,}; "
        f"ARM64序言解码自证={arm64_st_msg})"
    )
    return 0


# ============================================================================
# Stage 5 (v17.4): ARM64 真机二进制序言铁闸 & 跨端档位预设真源零漂移铁闸
# ============================================================================


def _arm64_sext(val: int, bits: int) -> int:
    sign = 1 << (bits - 1)
    return (val & (sign - 1)) - (val & sign)


def validate_arm64_hook_prologue(insns: tuple[int, int, int, int]) -> tuple[bool, str]:
    """
    1:1 等价复刻 E:\\thebazaar-android\\native-hook\\bazaar_mod_bridge.cpp::ValidateArm64HookPrologue：
      1) 拒挂前 4 条指令（16B）含 RET/RETAA/RETAB 或前 3 条指令含无条件尾调 B / BR Xn 的短函数；
      2) 拒挂前 4 条指令中存在 B/BL/B.cond/CBZ/CBNZ/TBZ/TBNZ 目标落入 [0, 16) 的函数；
      3) 拒挂前 4 条指令含 FP/SIMD/LDRSW/PRFM PC-relative literal LDR 的函数（防 Dobby 直接 abort）。
    """
    for i in range(4):
        w = int(insns[i]) & 0xFFFFFFFF
        # 1a. RET / RETAA / RETAB
        if (w & 0xFFFFFC1F) == 0xD65F0000 or w == 0xD65F0BFF or w == 0xD65F0FFF:
            return False, f"insn[{i}]=0x{w:08x} 为 RET/RETAA/RETAB（短函数 <=16B）"
        # 1b. 前 3 条指令（<=12B）无条件尾调 B 或间接尾跳 BR Xn
        if i < 3 and ((w & 0xFC000000) == 0x14000000 or (w & 0xFFFFFC1F) == 0xD61F0000):
            return False, f"insn[{i}]=0x{w:08x} 为 <=12B 无条件尾调 B/BR"
        # 2. B / BL / B.cond / CBZ / CBNZ / TBZ / TBNZ 目标落入 [0, 16)
        if (w & 0x7C000000) == 0x14000000:
            tgt = i * 4 + _arm64_sext(w & 0x03FFFFFF, 26) * 4
            if 0 <= tgt < 16:
                return False, f"insn[{i}]=0x{w:08x} B/BL 目标落入前 16B (tgt={tgt})"
        elif (w & 0xFF000010) == 0x54000000 or (w & 0x7E000000) == 0x34000000:
            tgt = i * 4 + _arm64_sext((w >> 5) & 0x7FFFF, 19) * 4
            if 0 <= tgt < 16:
                return False, f"insn[{i}]=0x{w:08x} B.cond/CBZ/CBNZ 目标落入前 16B (tgt={tgt})"
        elif (w & 0x7E000000) == 0x36000000:
            tgt = i * 4 + _arm64_sext((w >> 5) & 0x3FFF, 14) * 4
            if 0 <= tgt < 16:
                return False, f"insn[{i}]=0x{w:08x} TBZ/TBNZ 目标落入前 16B (tgt={tgt})"
        # 3. FP / SIMD / LDRSW / PRFM PC-relative literal LDR
        if (w & 0x3B000000) == 0x18000000 and (((w >> 26) & 1) != 0 or ((w >> 30) & 3) >= 2):
            return False, f"insn[{i}]=0x{w:08x} 含 Dobby 不支持的浮点/SIMD/LDRSW 字面量 LDR"
    return True, "OK"


def _self_test_arm64_prologue_decoder() -> tuple[bool, str]:
    """正反例自证 ARM64 序言解码器覆盖全部 4 类致命拒挂条件 + 1 组真机 Button.Press 合规序言。"""
    cases = [
        # 真实 Button.OnPointerClick(1) 机器码：insn[3]=0xd65f03c0 RET
        ("RET_16B", (0xB40000A1, 0xB9418828, 0x34000048, 0xD65F03C0), False),
        # <=12B 无条件尾调 B
        ("TAIL_B_12B", (0xAA0003F3, 0x14000100, 0xD503201F, 0xD503201F), False),
        # 前 16B 内部短跳 CBZ X0, +8 -> tgt=12
        ("BRANCH_IN_16B", (0xD503201F, 0xB4000040, 0xD503201F, 0xD503201F), False),
        # SIMD/FP PC-relative literal LDR D0, #0x40 (0x5C000200)
        ("FP_LITERAL_LDR", (0x5C000200, 0xD503201F, 0xD503201F, 0xD503201F), False),
        # 真实 Button.Press(0) 合规序言
        ("VALID_PRESS", (0xF81E0FFE, 0xA9014FF4, 0x90006A94, 0xAA0003F3), True),
    ]
    for name, insns, expected_ok in cases:
        ok, reason = validate_arm64_hook_prologue(insns)
        if ok != expected_ok:
            return False, f"case {name} expected={expected_ok} got={ok} ({reason})"
    return True, "5/5 PASS"


def _parse_arm64_elf_layout(so_bytes: bytes) -> dict[str, Any] | None:
    if len(so_bytes) < 64 or so_bytes[:4] != b"\x7fELF" or so_bytes[4] != 2:
        return None
    e_machine = struct.unpack_from("<H", so_bytes, 18)[0]
    if e_machine != 0xB7:  # EM_AARCH64
        return None
    e_phoff, e_shoff = struct.unpack_from("<QQ", so_bytes, 32)
    e_phentsize, e_phnum, e_shentsize, e_shnum, e_shstrndx = struct.unpack_from("<HHHHH", so_bytes, 54)
    loads: list[tuple[int, int, int]] = []
    for i in range(e_phnum):
        pt, _, poff, pvaddr, _, pfsz, _, _ = struct.unpack_from("<IIQQQQQQ", so_bytes, e_phoff + i * e_phentsize)
        if pt == 1:
            loads.append((pvaddr, pvaddr + pfsz, poff))
    shstr_off = struct.unpack_from("<Q", so_bytes, e_shoff + e_shstrndx * e_shentsize + 24)[0]
    rela_off = rela_sz = 0
    rodata_va = rodata_off = rodata_sz = 0
    for i in range(e_shnum):
        sh_name, _, _, sh_addr, sh_offset, sh_size = struct.unpack_from("<IIQQQQ", so_bytes, e_shoff + i * e_shentsize)
        end = so_bytes.find(b"\0", shstr_off + sh_name)
        sname = so_bytes[shstr_off + sh_name : end].decode("ascii", errors="ignore")
        if sname == ".rela.dyn":
            rela_off, rela_sz = sh_offset, sh_size
        elif sname == ".rodata":
            rodata_va, rodata_off, rodata_sz = sh_addr, sh_offset, sh_size
    return {
        "loads": loads,
        "rela_off": rela_off,
        "rela_sz": rela_sz,
        "rodata_va": rodata_va,
        "rodata_off": rodata_off,
        "rodata_sz": rodata_sz,
    }


def _elf_va_to_off(loads: list[tuple[int, int, int]], va: int) -> int | None:
    for v0, v1, off0 in loads:
        if v0 <= va < v1:
            return off0 + (va - v0)
    return None


def _build_il2cpp_v39_method_rva_index(
    meta: bytes,
    so_bytes: bytes,
    elf_layout: dict[str, Any],
) -> tuple[dict[str, list[int]], dict[str, list[int]], list[str], list[str], dict[tuple[int, str, int], list[int]]]:
    """
    纯 Python 解析 Unity 6 / IL2CPP v38+ global-metadata.dat 与 arm64-v8a libil2cpp.so：
    通过 .rela.dyn R_AARCH64_RELATIVE 定位全部 Il2CppCodeGenModule.methodPointers，
    并按 methodDef.token (rid = (token & 0x00FFFFFF) - 1) 精确映射每个方法的 ARM64 RVA。
    """
    magic, ver = struct.unpack_from("<II", meta, 0)
    if magic != 0xFAB11BAF or ver < 38:
        raise ValueError(f"不支持的 global-metadata.dat 版本: magic=0x{magic:x} ver={ver}")

    loads = elf_layout["loads"]
    rela_off, rela_sz = elf_layout["rela_off"], elf_layout["rela_sz"]
    rodata_va, rodata_off, rodata_sz = elf_layout["rodata_va"], elf_layout["rodata_off"], elf_layout["rodata_sz"]

    rel_by_off: dict[int, int] = {}
    rel_by_target: dict[int, list[int]] = {}
    for r_offset, r_info, r_addend in struct.iter_unpack("<QQq", so_bytes[rela_off : rela_off + rela_sz]):
        if (r_info & 0xFFFFFFFF) == 1027:  # R_AARCH64_RELATIVE
            rel_by_off[r_offset] = r_addend
            if rodata_va <= r_addend < rodata_va + rodata_sz:
                rel_by_target.setdefault(r_addend, []).append(r_offset)

    str_off, str_sz, _ = struct.unpack_from("<iii", meta, 0x20)
    meth_off, meth_sz, meth_cnt = struct.unpack_from("<iii", meta, 0x44)
    type_off, type_sz, type_cnt = struct.unpack_from("<iii", meta, 0xEC)
    img_off, img_sz, img_cnt = struct.unpack_from("<iii", meta, 0xF8)
    meth_stride = meth_sz // meth_cnt
    type_stride = type_sz // type_cnt
    img_stride = img_sz // img_cnt

    def get_str(idx: int) -> str:
        if idx < 0 or idx >= str_sz:
            return ""
        s = str_off + idx
        e = meta.find(b"\0", s, str_off + str_sz)
        return meta[s:e].decode("utf-8", errors="replace")

    img_to_cgm: dict[str, tuple[int, int]] = {}
    type_to_img: list[str | None] = [None] * type_cnt
    for i in range(img_cnt):
        name_idx, _, type_start, type_count = struct.unpack_from("<iiHH", meta, img_off + i * img_stride)
        img_name = get_str(name_idx)
        for ti in range(type_start, min(type_cnt, type_start + type_count)):
            type_to_img[ti] = img_name
        needle = img_name.encode("utf-8") + b"\0"
        p = so_bytes.find(needle, rodata_off, rodata_off + rodata_sz)
        while p >= 0:
            if p == rodata_off or so_bytes[p - 1] == 0:
                str_va = rodata_va + (p - rodata_off)
                for mod_va in rel_by_target.get(str_va, ()):
                    foff = _elf_va_to_off(loads, mod_va)
                    if foff is None:
                        continue
                    m_cnt = struct.unpack_from("<I", so_bytes, foff + 8)[0]
                    m_ptrs_va = rel_by_off.get(mod_va + 16)
                    if m_ptrs_va is not None and 0 <= m_cnt <= 250000:
                        img_to_cgm[img_name] = (m_cnt, m_ptrs_va)
                        break
                if img_name in img_to_cgm:
                    break
            p = so_bytes.find(needle, p + 1, rodata_off + rodata_sz)

    type_names: list[str] = []
    type_ns: list[str] = []
    type_full_to_idxs: dict[str, list[int]] = {}
    type_short_to_idxs: dict[str, list[int]] = {}
    for ti in range(type_cnt):
        ni, nsi = struct.unpack_from("<ii", meta, type_off + ti * type_stride)
        nm = get_str(ni)
        ns = get_str(nsi)
        type_names.append(nm)
        type_ns.append(ns)
        full = f"{ns}.{nm}" if ns else nm
        type_full_to_idxs.setdefault(full, []).append(ti)
        type_short_to_idxs.setdefault(nm, []).append(ti)

    methods_by_type_key: dict[tuple[int, str, int], list[int]] = {}
    for mi in range(meth_cnt):
        base = meth_off + mi * meth_stride
        name_idx, decl_type = struct.unpack_from("<IH", meta, base)
        token = struct.unpack_from("<I", meta, base + 20)[0]
        param_cnt = struct.unpack_from("<H", meta, base + 30)[0]
        if decl_type >= type_cnt:
            continue
        img_name = type_to_img[decl_type]
        if img_name not in img_to_cgm:
            continue
        cgm_cnt, cgm_ptrs = img_to_cgm[img_name]
        rid = (token & 0x00FFFFFF) - 1
        if 0 <= rid < cgm_cnt:
            rva = rel_by_off.get(cgm_ptrs + rid * 8, 0)
            if rva:
                mname = get_str(name_idx)
                methods_by_type_key.setdefault((decl_type, mname, param_cnt), []).append(rva)

    return type_full_to_idxs, type_short_to_idxs, type_names, type_ns, methods_by_type_key


def _parse_il2cpp_dump_cs_rvas(dump_path: pathlib.Path) -> tuple[dict[str, list[int]], dict[str, list[int]], list[str], list[str], dict[tuple[int, str, int], list[int]]]:
    """兼容显式提供的 il2cpp_dump.cs / dump.cs 文本提取 (type, method, arity) -> RVA。"""
    type_full_to_idxs: dict[str, list[int]] = {}
    type_short_to_idxs: dict[str, list[int]] = {}
    type_names: list[str] = []
    type_ns: list[str] = []
    methods_by_type_key: dict[tuple[int, str, int], list[int]] = {}

    cur_ns = ""
    cur_ti = -1
    pending_rva = 0
    ns_re = re.compile(r"^//\s*Namespace:\s*(.*)$")
    cls_re = re.compile(r"\b(?:class|struct|interface)\s+([A-Za-z0-9_<>`]+)")
    rva_re = re.compile(r"//\s*RVA:\s*0x([0-9A-Fa-f]+)")
    meth_re = re.compile(r"\s([A-Za-z0-9_<>`.]+)\s*\(([^)]*)\)\s*\{")

    for line in dump_path.read_text(encoding="utf-8", errors="ignore").splitlines():
        s = line.strip()
        m_ns = ns_re.match(s)
        if m_ns:
            cur_ns = m_ns.group(1).strip()
            continue
        m_cls = cls_re.search(s)
        if m_cls and not s.startswith("//") and ("{" in s or ":" in s or s.startswith(("public ", "internal ", "private ", "sealed ", "abstract ", "static "))):
            nm = m_cls.group(1).split("`", 1)[0]
            cur_ti = len(type_names)
            type_names.append(nm)
            type_ns.append(cur_ns)
            full = f"{cur_ns}.{nm}" if cur_ns else nm
            type_full_to_idxs.setdefault(full, []).append(cur_ti)
            type_short_to_idxs.setdefault(nm, []).append(cur_ti)
            pending_rva = 0
            continue
        m_rva = rva_re.search(s)
        if m_rva:
            pending_rva = int(m_rva.group(1), 16)
            continue
        if pending_rva and cur_ti >= 0:
            m_m = meth_re.search(s)
            if m_m:
                mn = m_m.group(1).split(".")[-1]
                params_raw = m_m.group(2).strip()
                arity = 0 if not params_raw else len([p for p in params_raw.split(",") if p.strip()])
                methods_by_type_key.setdefault((cur_ti, mn, arity), []).append(pending_rva)
            pending_rva = 0

    return type_full_to_idxs, type_short_to_idxs, type_names, type_ns, methods_by_type_key


def _locate_arm64_il2cpp_sources(android_repo: pathlib.Path) -> tuple[str, bytes | None, bytes | None, pathlib.Path | None]:
    """
    按优先级查找本地真机 arm64-v8a libil2cpp.so 与元数据：
      1) 独立解压的 libil2cpp.so + (il2cpp_dump.cs / dump.cs / global-metadata.dat)；
      2) 本地底包 APK（lite_base.apk / TheBazaar_Slim_ASTC6x6.apk / game_android_TheBazaar.apk）内直读。
    """
    standalone_so = first_existing(
        android_repo / "build" / "il2cpp_arm64" / "libil2cpp.so",
        android_repo / "input" / "arm64-v8a" / "libil2cpp.so",
        android_repo / "lib" / "arm64-v8a" / "libil2cpp.so",
    )
    standalone_dump = first_existing(
        android_repo / "build" / "il2cpp_arm64" / "il2cpp_dump.cs",
        android_repo / "build" / "il2cpp_arm64" / "dump.cs",
        android_repo / "il2cpp_dump.cs",
        android_repo / "dump.cs",
    )
    standalone_meta = first_existing(
        android_repo / "build" / "il2cpp_arm64" / "global-metadata.dat",
        android_repo / "input" / "global-metadata.dat",
    )
    if standalone_so and (standalone_dump or standalone_meta):
        so_bytes = standalone_so.read_bytes()
        meta_bytes = standalone_meta.read_bytes() if standalone_meta else None
        return str(standalone_so), so_bytes, meta_bytes, standalone_dump

    apk_path = first_existing(
        android_repo / "build" / "_slim_base_13659" / "lite_base.apk",
        android_repo / "input" / "TheBazaar_21.0_official.apk",
        android_repo / "build" / "_slim_base" / "lite_base.apk",
        android_repo / "build" / "_slim_base" / "TheBazaar_Slim_ASTC6x6.apk",
        android_repo / "input" / "game_android_TheBazaar.apk",
    )
    if apk_path and apk_path.is_file():
        try:
            with zipfile.ZipFile(apk_path, "r") as zf:
                names = set(zf.namelist())
                so_entry = "lib/arm64-v8a/libil2cpp.so"
                meta_entry = "assets/bin/Data/Managed/Metadata/global-metadata.dat"
                if so_entry in names and meta_entry in names:
                    return f"{apk_path.name}!{so_entry}", zf.read(so_entry), zf.read(meta_entry), None
        except Exception:
            pass

    return "", None, None, None


def run_android_arm64_prologue_gate(
    android_repo: pathlib.Path,
    a_hooks: list[dict[str, Any]],
) -> tuple[list[str], list[str], dict[str, Any]]:
    """
    v17.4 ARM64 真机序言二进制铁闸：
    直读本地 arm64-v8a libil2cpp.so 真实机器码，用与 bazaar_mod_bridge.cpp::ValidateArm64HookPrologue
    1:1 等价的 ARM64 指令解码器逐个扫描安卓端全部注册的 Native Hook RVA，
    发现任意 arm64_prologue_rejected 直接红灯阻断，永绝 x86_64 模拟器全绿但真机 ARM64 静默拒挂事故。
    """
    checks_passed: list[str] = []
    violations: list[str] = []

    source_desc, so_bytes, meta_bytes, dump_path = _locate_arm64_il2cpp_sources(android_repo)
    if not so_bytes:
        return checks_passed, violations, {
            "skipped": True,
            "reason": "未在本机发现 arm64-v8a libil2cpp.so / 安卓底包 APK，跳过二进制序言校验",
            "checkedHooks": 0,
            "rejectedHooks": [],
        }

    elf_layout = _parse_arm64_elf_layout(so_bytes)
    if not elf_layout:
        violations.append(f"[Android ARM64Prologue] 本地 {source_desc} 不是有效的 ELF64 AArch64 二进制")
        return checks_passed, violations, {"skipped": False, "source": source_desc, "checkedHooks": 0, "rejectedHooks": []}

    try:
        if dump_path and dump_path.is_file():
            t_full, t_short, t_names, t_ns, m_index = _parse_il2cpp_dump_cs_rvas(dump_path)
        elif meta_bytes:
            t_full, t_short, t_names, t_ns, m_index = _build_il2cpp_v39_method_rva_index(meta_bytes, so_bytes, elf_layout)
        else:
            return checks_passed, violations, {"skipped": True, "reason": "缺少 global-metadata.dat 或 il2cpp_dump.cs", "checkedHooks": 0, "rejectedHooks": []}
    except Exception as ex:
        violations.append(f"[Android ARM64Prologue] 解析 IL2CPP 元数据/RVA 失败 ({source_desc}): {ex}")
        return checks_passed, violations, {"skipped": False, "source": source_desc, "checkedHooks": 0, "rejectedHooks": []}

    # 补充扫描 native-hook 中的嵌套协程状态机 MoveNext(0) 与回退属性挂点（如 <ShowRecapDeck>d__*.MoveNext）
    extra_hooks: list[dict[str, Any]] = []
    native_dir = android_repo / "native-hook"
    if native_dir.is_dir():
        for hp in sorted(native_dir.glob("*.[ch]pp")):
            txt = hp.read_text(encoding="utf-8", errors="ignore")
            for m_coro in re.finditer(r'std::strstr\s*\(\s*nName\s*,\s*"(<[A-Za-z0-9_]+>d__)"\s*\)', txt):
                prefix = m_coro.group(1)
                ln = txt.count("\n", 0, m_coro.start()) + 1
                matched_nested = [nm for nm in t_short if prefix in nm]
                for nm in matched_nested:
                    extra_hooks.append({
                        "file": hp.name,
                        "line": ln,
                        "typeName": nm,
                        "methodName": "MoveNext",
                        "paramSignatureRaw": "arity=0",
                    })

    all_targets = list(a_hooks) + extra_hooks
    loads = elf_layout["loads"]
    checked = 0
    rejected_rows: list[dict[str, Any]] = []
    seen_rejected: set[tuple[str, int, int]] = set()

    for h in all_targets:
        raw_t = str(h.get("typeName") or "")
        mname = str(h.get("methodName") or "")
        arity_raw = str(h.get("paramSignatureRaw") or "").replace("arity=", "").strip()
        arity = int(arity_raw) if arity_raw.isdigit() else -1
        if not raw_t or not mname or arity < 0:
            continue

        matched_rvas: list[tuple[int, int]] = []
        for cand in raw_t.split("|"):
            cand = cand.strip()
            if not cand:
                continue
            tidxs = t_full.get(cand) or t_short.get(cand.split(".")[-1], [])
            for ti in tidxs:
                for rva in m_index.get((ti, mname, arity), ()):
                    matched_rvas.append((ti, rva))

        if not matched_rvas:
            continue
        checked += 1

        for ti, rva in matched_rvas:
            fqcn = f"{t_ns[ti]}.{t_names[ti]}".strip(".")
            if (rva & 3) != 0:
                key = (h["file"], h["line"], rva)
                if key not in seen_rejected:
                    seen_rejected.add(key)
                    reason = f"未对齐 RVA 0x{rva:x}"
                    rejected_rows.append({"file": h["file"], "line": h["line"], "symbol": f"{fqcn}.{mname}({arity})", "rva": f"0x{rva:x}", "reason": reason})
                    violations.append(
                        f"[Android ARM64Prologue] {h['file']}:{h['line']} `{fqcn}.{mname}({arity})` (rva=0x{rva:x}) arm64_prologue_rejected: {reason}"
                    )
                continue

            foff = _elf_va_to_off(loads, rva)
            if foff is None or foff + 16 > len(so_bytes):
                continue
            insns = struct.unpack_from("<4I", so_bytes, foff)
            ok, reason = validate_arm64_hook_prologue(insns)
            if not ok:
                key = (h["file"], h["line"], rva)
                if key not in seen_rejected:
                    seen_rejected.add(key)
                    rejected_rows.append({
                        "file": h["file"],
                        "line": h["line"],
                        "symbol": f"{fqcn}.{mname}({arity})",
                        "rva": f"0x{rva:x}",
                        "insns": [f"0x{w:08x}" for w in insns],
                        "reason": reason,
                    })
                    violations.append(
                        f"[Android ARM64Prologue] {h['file']}:{h['line']} `{fqcn}.{mname}({arity})` (rva=0x{rva:x}) "
                        f"arm64_prologue_rejected: {reason}（真机 arm64-v8a 必拒挂，x86_64 模拟器无法暴露）"
                    )

    if not violations:
        checks_passed.append(
            f"Android ARM64 真机序言二进制铁闸通过（直读 {source_desc}，全量验真 {checked} 处存活钩子 0 处 arm64_prologue_rejected）"
        )

    return checks_passed, violations, {
        "skipped": False,
        "source": source_desc,
        "checkedHooks": checked,
        "rejectedCount": len(rejected_rows),
        "rejectedHooks": rejected_rows,
    }


PRESET_SCALAR_FIELDS: tuple[tuple[str, str], ...] = (
    ("StartingGold", "startingGold"),
    ("StartingIncome", "startingIncome"),
    ("StartingExperience", "startingExperience"),
    ("StartingPrestige", "startingPrestige"),
    ("StartingHealth", "startingHealth"),
    ("MonsterLootChooseOne", "monsterLootChooseOne"),
    ("MonsterLootBonusChoices", "monsterLootBonusChoices"),
    ("MonsterLootTierBonus", "monsterLootTierBonus"),
    ("ShopHighTierBonusPct", "shopHighTierBonusPct"),
    ("ShopPriceMultiplier", "shopPriceMultiplier"),
    ("EnemyStatMultiplier", "enemyStatMultiplier"),
    ("DisableFatesRevive", "disableFatesRevive"),
)


def _extract_braced_block(text: str, open_brace_pos: int) -> str:
    depth = 0
    in_str: str | None = None
    esc = False
    for idx in range(open_brace_pos, len(text)):
        ch = text[idx]
        if in_str:
            if esc:
                esc = False
            elif ch == "\\":
                esc = True
            elif ch == in_str:
                in_str = None
            continue
        if ch in ('"', "'"):
            in_str = ch
        elif ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return text[open_brace_pos : idx + 1]
    return ""


def _parse_cs_literal(raw: str) -> Any:
    v = raw.strip().rstrip(";").strip()
    if v.lower() == "true":
        return True
    if v.lower() == "false":
        return False
    v_num = v.rstrip("fFdDmM")
    if re.fullmatch(r"-?\d+", v_num):
        return int(v_num)
    return float(v_num)


def _parse_cs_preset_assignments(body: str, base_defaults: dict[str, Any], prefix_re: str = r"(?:rules\.)?") -> dict[str, Any]:
    out = dict(base_defaults)
    mults: dict[str, float] = {}
    for cs_prop, _ in PRESET_SCALAR_FIELDS:
        m = re.search(rf"\b{prefix_re}{cs_prop}\s*=\s*([^;]+);", body)
        if m:
            out[cs_prop] = _parse_cs_literal(m.group(1))
    for m_mul in re.finditer(rf'\b{prefix_re}EncounterCategoryMultipliers\[\s*"([^"]+)"\s*\]\s*=\s*([^;]+);', body):
        mults[m_mul.group(1)] = float(_parse_cs_literal(m_mul.group(2)))
    out["EncounterCategoryMultipliers"] = mults
    return out


def _strip_cs_line_comments(path: pathlib.Path) -> str:
    txt = path.read_text(encoding="utf-8-sig", errors="ignore")
    txt = re.sub(r"/\*.*?\*/", "", txt, flags=re.S)
    return "\n".join(line.split("//", 1)[0] for line in txt.splitlines())


def _load_ssot_presets_from_custom_rule_models(repo_root: pathlib.Path) -> dict[str, dict[str, Any]]:
    path = repo_root / "src" / "BazaarCore" / "Models" / "CustomRuleModels.cs"
    src = _strip_cs_line_comments(path)

    # 1. 从 CustomRunRuleSet 类属性默认值提取 PureOfficial 基线
    cls_m = re.search(r"public\s+sealed\s+class\s+CustomRunRuleSet\b", src)
    if not cls_m:
        raise ValueError("CustomRuleModels.cs 中未找到 CustomRunRuleSet")
    cls_brace = src.find("{", cls_m.end())
    cls_body = _extract_braced_block(src, cls_brace)
    pure_defaults: dict[str, Any] = {}
    for cs_prop, _ in PRESET_SCALAR_FIELDS:
        pm = re.search(rf"public\s+(?:int|double|bool)\s+{cs_prop}\s*\{{\s*get;\s*set;\s*\}}\s*=\s*([^;]+);", cls_body)
        if not pm:
            raise ValueError(f"CustomRunRuleSet 缺少属性默认值: {cs_prop}")
        pure_defaults[cs_prop] = _parse_cs_literal(pm.group(1))
    pure_defaults["EncounterCategoryMultipliers"] = {}

    # 2. 从 PresetCatalog.Create(...) 的 switch (preset) 提取 EnhancedFun / ExtremeRoguelike
    create_m = re.search(r"public\s+static\s+CustomRunRuleSet\s+Create\s*\(", src)
    if not create_m:
        raise ValueError("CustomRuleModels.cs 中未找到 PresetCatalog.Create")
    create_body = _extract_braced_block(src, src.find("{", create_m.end()))

    presets: dict[str, dict[str, Any]] = {"PureOfficial": pure_defaults}
    for pname in ("EnhancedFun", "ExtremeRoguelike"):
        cm = re.search(rf"case\s+EGameModePreset\.{pname}\s*:(.*?)break;", create_body, re.S)
        if not cm:
            raise ValueError(f"PresetCatalog.Create 缺少 case EGameModePreset.{pname}")
        presets[pname] = _parse_cs_preset_assignments(cm.group(1), pure_defaults, prefix_re=r"rules\.")
    return presets


def _load_pc_presets_from_launcher(launcher_dir: pathlib.Path) -> dict[str, dict[str, Any]]:
    path = launcher_dir / "CustomGameplayUI.Models.cs"
    src = _strip_cs_line_comments(path)
    fn_m = re.search(r"void\s+ApplyNumericPresetValuesOnly\s*\(", src)
    if not fn_m:
        raise ValueError("CustomGameplayUI.Models.cs 缺少 ApplyNumericPresetValuesOnly")
    fn_body = _extract_braced_block(src, src.find("{", fn_m.end()))

    # 切分 EnhancedFun / ExtremeRoguelike / PureOfficial（尾部默认分支）
    ef_m = re.search(r'if\s*\([^\n]*"EnhancedFun"[^\n]*\)\s*\{', fn_body)
    er_m = re.search(r'if\s*\([^\n]*"ExtremeRoguelike"[^\n]*\)\s*\{', fn_body)
    if not ef_m or not er_m:
        raise ValueError("ApplyNumericPresetValuesOnly 缺少 EnhancedFun 或 ExtremeRoguelike 分支")
    ef_block = _extract_braced_block(fn_body, ef_m.end() - 1)
    er_block = _extract_braced_block(fn_body, er_m.end() - 1)
    po_tail = fn_body[er_m.end() - 1 + len(er_block) :]

    base_empty: dict[str, Any] = {}
    return {
        "PureOfficial": _parse_cs_preset_assignments(po_tail, base_empty, prefix_re=""),
        "EnhancedFun": _parse_cs_preset_assignments(ef_block, base_empty, prefix_re=""),
        "ExtremeRoguelike": _parse_cs_preset_assignments(er_block, base_empty, prefix_re=""),
    }


def _js_object_literal_to_dict(js_obj: str) -> dict[str, Any]:
    # 剥离 // 与 /* */ 注释，补齐未加引号的对象键并移除尾随逗号后交给 json.loads
    cleaned = re.sub(r"/\*.*?\*/", "", js_obj, flags=re.S)
    cleaned = re.sub(r"(?m)//.*$", "", cleaned)
    cleaned = cleaned.replace("'", '"')
    cleaned = re.sub(r'([{,\s])([A-Za-z_][A-Za-z0-9_]*)\s*:', r'\1"\2":', cleaned)
    cleaned = re.sub(r",\s*([}\]])", r"\1", cleaned)
    return json.loads(cleaned)


def _compare_preset_values(
    source_label: str,
    truth_presets: dict[str, dict[str, Any]],
    candidate_presets: dict[str, dict[str, Any]],
    *,
    camel_keys: bool,
) -> list[str]:
    errs: list[str] = []
    for pname in ("PureOfficial", "EnhancedFun", "ExtremeRoguelike"):
        truth = truth_presets[pname]
        cand = candidate_presets.get(pname)
        if not isinstance(cand, dict):
            errs.append(f"[SSOT PresetDrift] {source_label} 缺失预设 `{pname}`")
            continue
        for cs_prop, js_prop in PRESET_SCALAR_FIELDS:
            key = js_prop if camel_keys else cs_prop
            t_val = truth[cs_prop]
            if key not in cand:
                errs.append(f"[SSOT PresetDrift] {source_label} `{pname}` 缺失字段 `{key}`（真源={t_val}）")
                continue
            c_val = cand[key]
            if isinstance(t_val, bool):
                if not isinstance(c_val, bool) or c_val != t_val:
                    errs.append(f"[SSOT PresetDrift] {source_label} `{pname}.{key}`={c_val!r} != 真源 {t_val!r}")
            else:
                try:
                    if abs(float(c_val) - float(t_val)) > 1e-6:
                        errs.append(f"[SSOT PresetDrift] {source_label} `{pname}.{key}`={c_val} != 真源 {t_val}")
                except Exception:
                    errs.append(f"[SSOT PresetDrift] {source_label} `{pname}.{key}`={c_val!r} 类型不匹配真源 {t_val!r}")

        m_key = "encounterCategoryMultipliers" if camel_keys else "EncounterCategoryMultipliers"
        t_mults = truth.get("EncounterCategoryMultipliers") or {}
        c_mults = cand.get(m_key)
        if c_mults is None:
            c_mults = {} if not t_mults else None
        if not isinstance(c_mults, dict):
            errs.append(f"[SSOT PresetDrift] {source_label} `{pname}` 缺失 `{m_key}`（真源含 {len(t_mults)} 项遭遇倍率）")
            continue
        all_mk = sorted(set(t_mults.keys()) | set(c_mults.keys()))
        for mk in all_mk:
            tv = t_mults.get(mk)
            cv = c_mults.get(mk)
            if tv is None:
                errs.append(f"[SSOT PresetDrift] {source_label} `{pname}.{m_key}.{mk}`={cv} 在真源中不存在")
            elif cv is None:
                errs.append(f"[SSOT PresetDrift] {source_label} `{pname}.{m_key}.{mk}` 缺失（真源={tv}）")
            elif abs(float(cv) - float(tv)) > 1e-6:
                errs.append(f"[SSOT PresetDrift] {source_label} `{pname}.{m_key}.{mk}`={cv} != 真源 {tv}")
    return errs


def run_cross_end_preset_ssot_gate(
    repo_root: pathlib.Path,
    launcher_dir: pathlib.Path,
    android_repo: pathlib.Path,
) -> tuple[list[str], list[str], dict[str, Any]]:
    """
    v17.4 跨端档位预设真源零漂移硬门禁：
    以 CustomRuleModels.cs (PresetCatalog.Create) 为唯一真源，逐字段比对：
      1) PC 客户端 CustomGameplayUI.Models.cs::ApplyNumericPresetValuesOnly；
      2) 安卓控制台 E:\\thebazaar-android\\assets\\bazaar_console.html::PRESET_NUMERIC_VALUES + defaultRules 消费检查。
    """
    checks_passed: list[str] = []
    violations: list[str] = []
    summary: dict[str, Any] = {"pcChecked": False, "androidChecked": False, "driftCount": 0}

    try:
        truth = _load_ssot_presets_from_custom_rule_models(repo_root)
    except Exception as ex:
        violations.append(f"[SSOT PresetDrift] 读取主真源 CustomRuleModels.cs 失败: {ex}")
        summary["driftCount"] = len(violations)
        return checks_passed, violations, summary

    # 1. PC 客户端预设真源比对
    try:
        pc_presets = _load_pc_presets_from_launcher(launcher_dir)
        summary["pcChecked"] = True
        violations.extend(_compare_preset_values("PC CustomGameplayUI.Models.cs", truth, pc_presets, camel_keys=False))
    except Exception as ex:
        violations.append(f"[SSOT PresetDrift] 解析 PC CustomGameplayUI.Models.cs 失败: {ex}")

    # 2. Android 控制台预设真源比对（同盘存在兄弟仓时强校验）
    console_html = android_repo / "assets" / "bazaar_console.html"
    if console_html.is_file():
        try:
            html_txt = console_html.read_text(encoding="utf-8", errors="ignore")
            m_obj = re.search(r"\bPRESET_NUMERIC_VALUES\s*=\s*\{", html_txt)
            if not m_obj:
                violations.append("[SSOT PresetDrift] Android bazaar_console.html 缺少 PRESET_NUMERIC_VALUES 兜底表")
            else:
                obj_lit = _extract_braced_block(html_txt, m_obj.end() - 1)
                an_presets = _js_object_literal_to_dict(obj_lit)
                summary["androidChecked"] = True
                violations.extend(_compare_preset_values("Android bazaar_console.html", truth, an_presets, camel_keys=True))
            if "defaultRules" not in html_txt:
                violations.append(
                    "[SSOT PresetDrift] Android bazaar_console.html 未消费服务端 /custom-rules/catalog 下发的 presets[*].defaultRules"
                )
        except Exception as ex:
            violations.append(f"[SSOT PresetDrift] 解析 Android bazaar_console.html 失败: {ex}")

    summary["driftCount"] = len(violations)
    if not violations:
        scope = "PC + Android" if summary["androidChecked"] else "PC"
        checks_passed.append(
            f"跨端档位预设真源零漂移门禁通过（{scope} 3 套预设 × 12 项基础数值 + 全量遭遇倍率 ≡ CustomRuleModels.cs 100% 一致）"
        )
    return checks_passed, violations, summary


def run_layer3_hook_parity_gate(
    repo_root: pathlib.Path,
    launcher_dir: pathlib.Path,
    android_scan: dict[str, Any],
) -> tuple[list[str], list[str], dict[str, Any]]:
    """
    v17.1 核心稳定域 PC<->Android Hook 差异矩阵硬门禁：
      - 锁定 12 个高危稳定性原版类（LAYER3_CORE_STABILITY_CLASSES）；
      - 比对 PC Harmony 钩子 Class.Method vs Android SafeInstallHook Class.Method；
      - 凡仅 PC 挂载而 Android 未挂载的稳定域钩子，必须在 tools/layer3_parity_manifest.json 的
        pc_only_allowlist 中显式登记并写明非空 android_na_reason，否则直接阻断 --strict！
    """
    checks_passed: list[str] = []
    violations: list[str] = []
    manifest_path = repo_root / "tools" / "layer3_parity_manifest.json"
    summary: dict[str, Any] = {
        "manifestPath": str(manifest_path),
        "lockedClassCount": len(LAYER3_CORE_STABILITY_CLASSES),
        "pcCoreHooks": 0,
        "parityOkCount": 0,
        "allowlistedPcOnlyCount": 0,
        "unregisteredPcOnly": [],
        "promotedToParity": [],
    }

    if not manifest_path.is_file():
        violations.append(
            "[Layer3 HookParity] 缺少核心稳定域双端 Hook 差异矩阵清单 tools/layer3_parity_manifest.json"
        )
        return checks_passed, violations, summary

    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    except Exception as ex:
        violations.append(
            f"[Layer3 HookParity] tools/layer3_parity_manifest.json 解析失败: {ex}"
        )
        return checks_passed, violations, summary

    if not isinstance(manifest, dict):
        violations.append("[Layer3 HookParity] tools/layer3_parity_manifest.json 根节点必须为 JSON 对象")
        return checks_passed, violations, summary

    raw_locked = manifest.get("locked_classes")
    if not isinstance(raw_locked, list):
        violations.append("[Layer3 HookParity] layer3_parity_manifest.json 缺少 locked_classes 数组")
        return checks_passed, violations, summary
    locked_set = {str(x).strip() for x in raw_locked if isinstance(x, str) and x.strip()}
    missing_locked = [c for c in LAYER3_CORE_STABILITY_CLASSES if c not in locked_set]
    if missing_locked:
        violations.append(
            "[Layer3 HookParity] layer3_parity_manifest.json 的 locked_classes 缺失必需高危稳定类: "
            + ", ".join(missing_locked)
        )
    effective_locked = set(LAYER3_CORE_STABILITY_CLASSES) | locked_set

    allowlist = manifest.get("pc_only_allowlist")
    if not isinstance(allowlist, dict):
        violations.append("[Layer3 HookParity] layer3_parity_manifest.json 缺少 pc_only_allowlist 对象")
        return checks_passed, violations, summary

    # 校验白名单每条记录都具备非空且有实质内容的 android_na_reason
    valid_allowlist: dict[str, str] = {}
    for entry_key, entry_val in sorted(allowlist.items()):
        reason = ""
        if isinstance(entry_val, dict):
            reason = str(entry_val.get("android_na_reason") or "").strip()
        elif isinstance(entry_val, str):
            reason = entry_val.strip()
        if len(reason) < 8:
            violations.append(
                f"[Layer3 HookParity] layer3_parity_manifest.json 条目 `{entry_key}` 缺少有效 android_na_reason（不得为空或占位符）"
            )
        else:
            valid_allowlist[str(entry_key).strip()] = reason

    if android_scan.get("skipped"):
        if not violations:
            checks_passed.append(
                f"Layer3 核心稳定域差异矩阵清单格式校验通过（12 个高危类，{len(valid_allowlist)} 条 PC-only 豁免均含有效原因；未检出相邻安卓仓跳过实扫对比）"
            )
        return checks_passed, violations, summary

    def _collect_core_hooks(hook_rows: list[dict[str, Any]]) -> dict[str, list[str]]:
        out: dict[str, list[str]] = defaultdict(list)
        for h in hook_rows:
            mname = str(h.get("methodName") or "").strip()
            if not mname or mname == "?":
                continue
            loc = f"{h.get('file', '?')}:{h.get('line', 0)}"
            for cand in str(h.get("typeName") or "").split("|"):
                cand = cand.strip()
                if not cand:
                    continue
                short_cls = cand.split(".")[-1]
                base_cls = short_cls.split("+")[0]
                if base_cls in effective_locked:
                    k = f"{short_cls}.{mname}"
                    if loc not in out[k]:
                        out[k].append(loc)
        return out

    pc_hooks_all, _ = scan_launcher_hooks_and_fields(launcher_dir)
    pc_core = _collect_core_hooks(pc_hooks_all)
    an_core = _collect_core_hooks(android_scan.get("hooks") or [])

    parity_ok: list[str] = []
    allowlisted_pc_only: list[str] = []
    unregistered_pc_only: list[dict[str, Any]] = []
    promoted_to_parity: list[str] = []

    for key in sorted(pc_core):
        if key in an_core:
            parity_ok.append(key)
            if key in valid_allowlist:
                promoted_to_parity.append(key)
        elif key in valid_allowlist:
            allowlisted_pc_only.append(key)
        else:
            unregistered_pc_only.append({"hook": key, "pcLocations": pc_core[key]})
            violations.append(
                f"[Layer3 HookParity] 高危稳定域 PC 单边 Hook `{key}`（{', '.join(pc_core[key])}）在 Android 未对称挂载，"
                f"且未在 tools/layer3_parity_manifest.json 的 pc_only_allowlist 登记非空 android_na_reason！"
            )

    summary["pcCoreHooks"] = len(pc_core)
    summary["parityOkCount"] = len(parity_ok)
    summary["allowlistedPcOnlyCount"] = len(allowlisted_pc_only)
    summary["unregisteredPcOnly"] = unregistered_pc_only
    summary["promotedToParity"] = promoted_to_parity

    if not violations:
        checks_passed.append(
            f"Layer3 核心稳定域双端 Hook 差异矩阵通过（{len(effective_locked)} 类共 {len(pc_core)} 项 PC 钩子：PARITY_OK {len(parity_ok)} 项 + 显式登记 PC-only {len(allowlisted_pc_only)} 项，0 项漏登记）"
        )

    return checks_passed, violations, summary


def _sha256_file_hex(path: pathlib.Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def _sha256_zip_member_hex(zip_path: pathlib.Path, member_name: str = "GameData.db") -> tuple[str | None, int, str | None]:
    if not zip_path.is_file():
        return None, 0, "file_missing"
    try:
        with zipfile.ZipFile(zip_path, "r") as zf:
            info = zf.getinfo(member_name)
            h = hashlib.sha256()
            with zf.open(info, "r") as mf:
                for chunk in iter(lambda: mf.read(1024 * 1024), b""):
                    h.update(chunk)
            return h.hexdigest(), info.file_size, None
    except KeyError:
        return None, 0, f"missing_member:{member_name}"
    except Exception as ex:
        return None, 0, f"zip_error:{ex}"


def verify_gamedata_zip_consistency(
    db_path: pathlib.Path,
    repo_root: pathlib.Path,
) -> tuple[list[str], list[str], dict[str, Any]]:
    """
    强制核验权威 GameData.db <-> dist/data/GameData.db.zip <-> dist/dataset-worker-win-x64/data/GameData.db.zip
    三端字节级 SHA-256 一致性（缺失、损坏或内层 GameData.db 哈希不一致直接判 FAIL）。
    """
    passed: list[str] = []
    violations: list[str] = []

    if not db_path.is_file() or db_path.stat().st_size == 0:
        violations.append(f"[GameDataZipSync] 缺少权威数据库文件: {db_path}")
        return passed, violations, {"ok": False, "dbPath": str(db_path), "archives": []}

    db_sha = _sha256_file_hex(db_path)
    db_size = db_path.stat().st_size

    archive_targets: list[tuple[str, pathlib.Path]] = [
        ("dist/data/GameData.db.zip", repo_root / "dist" / "data" / "GameData.db.zip"),
        ("dist/dataset-worker-win-x64/data/GameData.db.zip", repo_root / "dist" / "dataset-worker-win-x64" / "data" / "GameData.db.zip"),
    ]
    # 若显式通过 --db 指定了仓库外的数据库路径，额外核对同目录伴生 GameData.db.zip
    if db_path.parent.resolve() != (repo_root / "dist" / "data").resolve():
        sibling_zip = db_path.parent / "GameData.db.zip"
        if sibling_zip.is_file():
            archive_targets.insert(0, (str(sibling_zip), sibling_zip))

    archive_rows: list[dict[str, Any]] = []
    for label, zpath in archive_targets:
        inner_sha, inner_size, err = _sha256_zip_member_hex(zpath, "GameData.db")
        matched = (err is None) and (inner_sha == db_sha)
        archive_rows.append({
            "label": label,
            "path": str(zpath),
            "exists": zpath.is_file(),
            "innerSha256": inner_sha,
            "innerSizeBytes": inner_size,
            "matched": matched,
            "error": err,
        })
        if not matched:
            if err == "file_missing":
                violations.append(
                    f"[GameDataZipSync] 缺失 {label}（权威 DB sha={db_sha[:16]}），"
                    f"请运行: python tools/sync_gamedata_exports.py --sync-zip --check"
                )
            elif err:
                violations.append(
                    f"[GameDataZipSync] {label} 读取失败 ({err})，"
                    f"请运行: python tools/sync_gamedata_exports.py --sync-zip --check"
                )
            else:
                violations.append(
                    f"[GameDataZipSync] {label} 内层 GameData.db (sha={str(inner_sha)[:16]}, {inner_size:,} B) "
                    f"与权威 {db_path.name} (sha={db_sha[:16]}, {db_size:,} B) 不一致！"
                    f"请运行: python tools/sync_gamedata_exports.py --sync-zip --check"
                )

    if not violations:
        passed.append(
            f"GameData.db <-> dist/data/GameData.db.zip <-> dist/dataset-worker-win-x64/data/GameData.db.zip "
            f"三端 SHA-256 强制一致 (sha={db_sha[:16]}, {db_size:,} B)"
        )

    summary = {
        "ok": len(violations) == 0,
        "dbPath": str(db_path),
        "dbSha256": db_sha,
        "dbSizeBytes": db_size,
        "archives": archive_rows,
    }
    return passed, violations, summary


def run_stage5_architecture_audit(
    repo_root: pathlib.Path,
    launcher_dir: pathlib.Path,
    android_repo: pathlib.Path,
    managed_dir: pathlib.Path | None,
    cecil_dll: pathlib.Path | None,
    db_path: pathlib.Path | None = None,
) -> dict[str, Any]:
    violations: list[str] = []
    checks_passed: list[str] = []

    # 1. Layer 1 Core Tag Firewall + 货架未拥有卡自身光环（B030）检查
    p_tag_contract = repo_root / "src" / "BazaarCore" / "Models" / "CardTagContract.cs"
    p_card_inst = repo_root / "src" / "BazaarCore" / "Runtime" / "CardInstance.cs"
    p_aura_engine = repo_root / "src" / "BazaarCore" / "Engine" / "AuraEngine.cs"
    if not p_tag_contract.is_file():
        violations.append("[Layer1 Core] 缺少统一标签契约中枢 CardTagContract.cs")
    elif p_card_inst.is_file():
        ci_code = "\n".join(ln.split("//", 1)[0] for ln in p_card_inst.read_text(encoding="utf-8", errors="ignore").splitlines())
        if re.search(r'\b(?:ExtraTags|DayTags|HourTags|CombatTags|AuraTags|posSet)\.Add\(\s*"Tiny"\s*\)', ci_code):
            violations.append('[Layer1 Core] CardInstance.cs 存在向 *Tags 容器写入 "Tiny" 的污染调用')
        elif not p_aura_engine.is_file() or "ListHasActiveSelfOutOfCombatAura" not in p_aura_engine.read_text(encoding="utf-8", errors="ignore"):
            violations.append("[Layer1 Core] AuraEngine.cs 缺少货架未拥有卡 WritesSelfCardOnly 局外自身光环求值契约（B030）")
        else:
            checks_passed.append("Layer1 CardTagContract 标签防火墙 + AuraEngine 货架自身光环契约完好")

    # 2. Layer 2 Server WireProtocolReconciler（W1~W7）+ 战前对手快照光环求值检查
    p_reconciler = repo_root / "src" / "BazaarServer" / "Game" / "WireProtocolReconciler.cs"
    p_run_engine = repo_root / "src" / "BazaarServer" / "Game" / "RunEngine.cs"
    if not p_reconciler.is_file():
        violations.append("[Layer2 Server] 缺少协议出口对账中枢 WireProtocolReconciler.cs")
    elif p_run_engine.is_file():
        re_code = "\n".join(ln.split("//", 1)[0] for ln in p_run_engine.read_text(encoding="utf-8", errors="ignore").splitlines())
        rec_code = "\n".join(ln.split("//", 1)[0] for ln in p_reconciler.read_text(encoding="utf-8", errors="ignore").splitlines())
        if "WireProtocolReconciler.ReconcileStartRunExit(" not in re_code or "WireProtocolReconciler.ReconcileCommandExit(" not in re_code:
            violations.append("[Layer2 Server] RunEngine.StartRun 或 RunEngine.Handle 未接入 WireProtocolReconciler 出口屏障")
        elif "reconcileShelfAuras" not in rec_code:
            violations.append("[Layer2 Server] WireProtocolReconciler 缺少 W7 货架光环出口同步屏障")
        elif "AuraEngine.RecalculateAuras(p1Core, p2Core, RuleScope.OutOfCombat" not in re_code:
            violations.append("[Layer2 Server] RunEngine 缺少战前 oppEntries 快照前 OutOfCombat 光环预求值契约（#865-#872）")
        else:
            checks_passed.append("Layer2 WireProtocolReconciler (W1~W7) + 战前对手快照光环预求值契约完好")

    # 3. Layer 3 PC Client 统一生命周期/视听清理/二段触控预览真值与重复 Hook 治理检查
    p_lt = launcher_dir / "Core" / "ClientLifecycleTruth.cs"
    p_hy = launcher_dir / "Core" / "ClientVfxAudioHygiene.cs"
    if not p_lt.is_file() or not p_hy.is_file():
        violations.append("[Layer3 PC] 缺少 ClientLifecycleTruth.cs 或 ClientVfxAudioHygiene.cs")
    else:
        lt_txt = p_lt.read_text(encoding="utf-8", errors="ignore")
        hy_txt = p_hy.read_text(encoding="utf-8", errors="ignore")
        if (
            "ps.Length == 2" not in hy_txt
            or "Hygiene.B040.ItemVFXController.OnDestroy" not in hy_txt
            or "Hygiene.B039.SoundMenuHandler.OnSceneChanged" not in hy_txt
            or "Hygiene.B032.CardController.MainPointerUp" not in hy_txt
            or "ReconcileCardPreviewStateBeforeTwoStepTap" not in lt_txt
        ):
            violations.append("[Layer3 PC] ClientLifecycleTruth / ClientVfxAudioHygiene 缺少 2 参 StopSfx、B032 预览真值或根生命周期钩子")
        else:
            checks_passed.append("Layer3 PC ClientLifecycleTruth + ClientVfxAudioHygiene 根生命周期与 B032 预览真值钩子完好")

    # 检查 CompatAuditPatch 是否重新分裂出多个 BoardManager.OnStateChanged Postfix
    cap_onstate_hits = 0
    for f in sorted(launcher_dir.glob("CompatAuditPatch*.cs")):
        code = "\n".join(ln.split("//", 1)[0] for ln in f.read_text(encoding="utf-8", errors="ignore").splitlines())
        cap_onstate_hits += len(re.findall(r'label\s*:\s*"[^"]*BoardManager\.OnStateChanged[^"]*"', code))
    if cap_onstate_hits != 1:
        violations.append(f"[Layer3 PC] CompatAuditPatch 中 BoardManager.OnStateChanged 注册点数量为 {cap_onstate_hits}（必须保持唯一合并入口 = 1）")
    else:
        checks_passed.append("Layer3 PC BoardManager.OnStateChanged 保持单一有序合并入口")

    # 3b. 双端活体场景控制器禁盲清 + 三层兜底发现 + 安卓诊断可观测性契约（BUG-Q54P 防回归）
    def _strip_line_comments(path: pathlib.Path) -> str:
        if not path.is_file():
            return ""
        return "\n".join(ln.split("//", 1)[0] for ln in path.read_text(encoding="utf-8", errors="ignore").splitlines())

    pc_ped = _strip_line_comments(launcher_dir / "CompatAuditPatch.PedestalAndHints.cs")
    pc_uaf = _strip_line_comments(launcher_dir / "CompatAuditPatch.UpperAreaRootFix.cs")
    pc_qol = _strip_line_comments(launcher_dir / "Modules" / "QoLConvenienceModule.cs")
    picker_contract_errs: list[str] = []
    if "_livePickerControllers.Clear()" in pc_ped:
        picker_contract_errs.append("[Layer3 PC] CompatAuditPatch.PedestalAndHints 禁止在切局重置时盲清 _livePickerControllers.Clear()（仅允许修剪已销毁引用）")
    if "CollectLiveEncounterPickers(" not in pc_uaf:
        picker_contract_errs.append("[Layer3 PC] CompatAuditPatch.UpperAreaRootFix 缺少 CollectLiveEncounterPickers 兜底场景反查")
    if "HasAnyTrackedActivePickerVfx(" not in pc_qol:
        picker_contract_errs.append("[Layer3 PC] QoLConvenienceModule.TickEncounterPickerSelfHeal 未联动 HasAnyTrackedActivePickerVfx 非 Choice 残留检测")
    if android_repo.is_dir():
        nh = android_repo / "native-hook"
        an_compat = _strip_line_comments(nh / "bazaar_compat_patches.hpp")
        an_qol = _strip_line_comments(nh / "bazaar_qol_fusion.hpp")
        an_bridge = _strip_line_comments(nh / "bazaar_mod_bridge.cpp")
        an_perf = _strip_line_comments(nh / "bazaar_mobile_perf.hpp")
        m_reset = re.search(r"void\s+ResetPedestalAndUpperAreaRunCaches\s*\([^)]*\)\s*\{(.*?)\n\}", an_compat, re.S)
        if m_reset and "g_liveEncounterPickerRefs.clear()" in m_reset.group(1):
            picker_contract_errs.append("[Layer3 Android] ResetPedestalAndUpperAreaRunCaches 禁止盲清 g_liveEncounterPickerRefs.clear()（仅允许修剪已销毁引用）")
        if "CollectLiveEncounterPickersAndroid(" not in an_compat:
            picker_contract_errs.append("[Layer3 Android] bazaar_compat_patches.hpp 缺少 CollectLiveEncounterPickersAndroid 兜底场景反查")
        if "AnyTrackedPickerVfxActiveAndroid(" not in an_qol:
            picker_contract_errs.append("[Layer3 Android] bazaar_qol_fusion.hpp TickEncounterPickerSelfHeal 未联动 AnyTrackedPickerVfxActiveAndroid")
        if "RecordFlightLogf(" not in an_bridge or "_stackTraceString" not in an_perf or "SetUpperAreaDiagSnapshot(" not in an_compat:
            picker_contract_errs.append("[Layer3 Android] 诊断可观测性契约缺失（需保持 LOGW/LOGE->RecordFlightLogf、_stackTraceString 与 SetUpperAreaDiagSnapshot）")
    if picker_contract_errs:
        violations.extend(picker_contract_errs)
    else:
        checks_passed.append("Layer3 双端活体 Picker 禁盲清/三层兜底发现 + 安卓诊断可观测性契约完好")

    # 3c. 跨端契约对账（系统海克斯常量 / 三层模式目录与安卓控制台 / 内置样例 Mod 白名单与覆盖印记）
    cross_boundary_errs: list[str] = []

    # (1) 系统内置海克斯常量三端一致 + 零借壳动态 GameData 热刷新双端锚点
    pc_mod_sync = _strip_line_comments(launcher_dir / "Core" / "ModContentSyncClient.cs")
    pc_data_l10n = _strip_line_comments(launcher_dir / "Modules" / "VanillaRuntimeHotpathPatches.DataAndL10n.cs")
    if '"sys_hextech"' not in pc_mod_sync or "IsSystemBuiltinModId(" not in pc_mod_sync:
        cross_boundary_errs.append("[CrossBoundary] PC ModContentSyncClient.cs 缺少权威 sys_hextech 系统内置判断（IsSystemBuiltinModId）")
    if "TryTriggerStaticDataRefreshAsync(" not in pc_data_l10n or ".gamedata_extracted.meta" not in pc_data_l10n:
        cross_boundary_errs.append("[CrossBoundary] PC Modules/VanillaRuntimeHotpathPatches.DataAndL10n.cs 缺少零借壳热刷新（TryTriggerStaticDataRefreshAsync / .gamedata_extracted.meta）契约")

    # (2) 模式目录真源与双端 UI 三层结构对齐（防止安卓控制台停留在老 "7 大玩法模式" 或漏掉四大新模式）
    mode_catalog_path = repo_root / "src" / "BazaarCore" / "Models" / "GameModeCatalog.cs"
    mode_catalog_src = _strip_line_comments(mode_catalog_path)
    for required_mode in ("ESpecialModeId.RandomTags", "ESpecialModeId.RandomSize", "ESpecialModeId.AllMini", "ESpecialModeId.MultiEnchant"):
        if required_mode not in mode_catalog_src:
            cross_boundary_errs.append(f"[CrossBoundary] GameModeCatalog.cs 缺失必需模式枚举 {required_mode}")
    if android_repo.is_dir():
        an_console = android_repo / "assets" / "bazaar_console.html"
        if an_console.is_file():
            console_src = an_console.read_text(encoding="utf-8", errors="ignore")
            for mode_marker in ("RandomTags", "RandomSize", "AllMini", "MultiEnchant"):
                if mode_marker not in console_src:
                    cross_boundary_errs.append(f"[CrossBoundary Android] assets/bazaar_console.html 缺失新模式支持: {mode_marker}")
            if "7大玩法模式" in console_src or "7 大玩法模式" in console_src:
                cross_boundary_errs.append("[CrossBoundary Android] assets/bazaar_console.html 仍残留过期文案「7大玩法模式」")
        an_bridge_path = android_repo / "native-hook" / "bazaar_mod_bridge.cpp"
        an_sync_java = android_repo / "launcher-java" / "com" / "bazaar" / "selfhosted" / "BazaarModSyncBridge.java"
        if an_bridge_path.is_file() and "TriggerStaticDataRefreshIfNeeded" not in _strip_line_comments(an_bridge_path):
            cross_boundary_errs.append("[CrossBoundary Android] bazaar_mod_bridge.cpp 缺少零借壳动态 GameData 热刷新锚点（TriggerStaticDataRefreshIfNeeded）")
        if an_sync_java.is_file() and "observeGameDataEtag" not in an_sync_java.read_text(encoding="utf-8", errors="ignore"):
            cross_boundary_errs.append("[CrossBoundary Android] BazaarModSyncBridge.java 缺少 X-GameData-ETag 热刷新观测入口（observeGameDataEtag）")

        # (3) 已入库官方内置 Mod vs 安卓打包白名单 sample_names & 覆盖释放印记核对
        an_build_py = android_repo / "scripts" / "build_companion_runtime.py"
        an_extractor = android_repo / "launcher-java" / "com" / "bazaar" / "selfhosted" / "BazaarEmbeddedExtractor.java"
        if an_build_py.is_file():
            build_py_src = an_build_py.read_text(encoding="utf-8", errors="ignore")
            m_samples = re.search(r"sample_names\s*=\s*\[(.*?)\]", build_py_src, re.S)
            listed_samples = set(re.findall(r'["\']([^"\']+)["\']', m_samples.group(1))) if m_samples else set()
            # 只核对已被 git 追踪且仍在磁盘存在的正式内置 Mod（忽略未入库实验目录如 mods/ai-chan-war，并兼容本轮尚未 git rm 的合法删除）
            try:
                tr_proc = subprocess.run(
                    ["git", "-C", str(repo_root), "ls-files", "mods/"],
                    capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=10,
                )
                tracked_mods = {
                    parts[1]
                    for ln in tr_proc.stdout.splitlines()
                    for rel_ln in [ln.strip()]
                    for parts in [rel_ln.split("/")]
                    if len(parts) >= 3 and parts[0] == "mods" and parts[2] == "mod.json" and (repo_root / rel_ln).is_file()
                }
            except Exception:
                tracked_mods = set()
            missing_in_android = sorted(tracked_mods - listed_samples)
            if missing_in_android:
                cross_boundary_errs.append(
                    f"[CrossBoundary Android] 以下已入库内置 Mod 未加入 build_companion_runtime.py 的 sample_names: {', '.join(missing_in_android)}"
                )
            stale_in_android = sorted(
                m for m in listed_samples
                if not (repo_root / "mods" / m / "mod.json").is_file()
            )
            if stale_in_android:
                cross_boundary_errs.append(
                    f"[CrossBoundary Android] build_companion_runtime.py 的 sample_names 残留主仓已删除的 Mod: {', '.join(stale_in_android)}"
                )
        if an_extractor.is_file():
            ext_src = an_extractor.read_text(encoding="utf-8", errors="ignore")
            if ".sample_mods_stamp" not in ext_src or not re.search(r'"v\d+:"\s*\+\s*buildId', ext_src):
                cross_boundary_errs.append("[CrossBoundary Android] BazaarEmbeddedExtractor.java 缺少带版本号前缀的 .sample_mods_stamp 覆盖释放守卫")

    if cross_boundary_errs:
        violations.extend(cross_boundary_errs)
    else:
        checks_passed.append("CrossBoundary 跨端契约对账完好（sys_hextech / 零借壳热刷新 / 三层模式目录 / 安卓内置 Mod 白名单与覆盖印记）")

    # 3d. ZeroShellArchitectureGate：底层「永不借壳（Zero-Shell）」永久机械化硬门禁
    zs_passed, zs_violations = run_zero_shell_architecture_gate(repo_root, android_repo)
    checks_passed.extend(zs_passed)
    violations.extend(zs_violations)

    # 3e. v17.1 五层统一收敛体系防反噬静态硬门禁（Rule A–E/H/I，与 arch_precommit_guard.py 100% 同源共用）
    v17_errs: list[str] = []
    v17_scanned = 0
    v17_targets: list[tuple[pathlib.Path, pathlib.Path, tuple[str, ...]]] = [
        (repo_root / "src" / "BazaarCore", repo_root, (".cs",)),
        (repo_root / "src" / "BazaarServer", repo_root, (".cs",)),
        (repo_root / "src" / "BazaarDatasetGen", repo_root, (".cs",)),
        (launcher_dir, repo_root, (".cs",)),
    ]
    if android_repo.is_dir() and (android_repo / "native-hook").is_dir():
        v17_targets.append((android_repo / "native-hook", android_repo, (".cpp", ".hpp", ".h", ".cc")))

    for scan_dir, base_root, exts in v17_targets:
        if not scan_dir.is_dir():
            continue
        for fp in sorted(scan_dir.rglob("*")):
            if not fp.is_file() or fp.suffix.lower() not in exts:
                continue
            if any(part in ("bin", "obj", "BazaarCore.Tests", "TestFixtures") for part in fp.parts):
                continue
            v17_scanned += 1
            rel = fp.relative_to(base_root).as_posix()
            clean = _strip_c_style_comments(fp.read_text(encoding="utf-8", errors="ignore"))
            for err in scan_v17_antiregression_rules(rel, clean):
                prefix = "[v17 Rule Android] " if base_root == android_repo else "[v17 Rule] "
                v17_errs.append(prefix + err)

    # 额外确认关键载体文件本身未被删除（Rule D / Rule E / Rule I 文件存在性兜底）
    p_native_opt = launcher_dir / "Modules" / "NativeOptionsDadaozhaSection.cs"
    if not p_native_opt.is_file():
        v17_errs.append("[v17 Rule D] 缺少原生设置页模块 src/BazaarLauncher/Modules/NativeOptionsDadaozhaSection.cs")
    if android_repo.is_dir():
        p_an_perf = android_repo / "native-hook" / "bazaar_mobile_perf.hpp"
        if not p_an_perf.is_file():
            v17_errs.append("[v17 Rule E] 缺少 Android 性能/异常堆栈模块 native-hook/bazaar_mobile_perf.hpp")
    p_ench_hub = repo_root / "src" / "BazaarServer" / "Game" / "EnchantmentConvergenceHub.cs"
    if not p_ench_hub.is_file():
        v17_errs.append("[v17 Rule I] 缺少附魔唯一收口中枢 src/BazaarServer/Game/EnchantmentConvergenceHub.cs")

    if v17_errs:
        violations.extend(v17_errs)
    else:
        checks_passed.append(
            f"v17.2 防反噬硬门禁（Rule A–E/H/I/J/M）通过：已扫双仓 {v17_scanned} 份核心源码，0 处裸 new PlayerState / 裸弹体 StopAllCoroutines / 未守卫 FaceUp / 丑 UI 回流 / 丢异常堆栈 / 影子真值副本 / 散装附魔裸写 / 卡牌粒子误关活 / 活体容器盲清"
        )

    # 4. Android 原生 Hook 契约 + v17.2 全量 IL2CPP 反射查找体检引擎（单次 Mono.Cecil + APK global-metadata.dat 双源交叉）
    android_scan = scan_android_hooks_and_contracts(android_repo)
    android_dead: list[dict[str, Any]] = []
    android_alive_cnt = 0
    android_game_cnt = 0
    il2cpp_reflection_summary: dict[str, Any] = {}
    if not android_scan.get("skipped"):
        violations.extend(android_scan["violations"])
        a_hooks = android_scan["hooks"]
        native_dir = android_repo / "native-hook"
        source_map = {
            p.name: p.read_text(encoding="utf-8", errors="replace")
            for p in sorted(native_dir.glob("*.[ch]pp"))
        }
        _, apk_meta_strings = load_android_apk_metadata_strings(android_repo)
        refl_passed, refl_violations, il2cpp_reflection_summary, hrows = run_android_il2cpp_reflection_gate(
            source_map, a_hooks, managed_dir, cecil_dll, apk_meta_strings
        )
        checks_passed.extend(refl_passed)
        violations.extend(refl_violations)

        if hrows:
            g_rows = [
                h for h in hrows
                if h["status"] != "OPTIONAL_OR_BCL"
                and not str(h["typeName"]).split("|")[0].startswith(("UnityEngine.", "System."))
            ]
            pc_ahead_apk = bool(il2cpp_reflection_summary.get("pcAheadOfAndroidApk"))
            apk_verified_hooks = 0
            android_dead = []
            for h in g_rows:
                if h["status"] in ("DEAD_PATCH", "MISSING_TYPE"):
                    if pc_ahead_apk and apk_meta_strings:
                        t_cands = [c.strip() for c in str(h["typeName"]).split("|") if c.strip()]
                        t_shorts = [c.split(".")[-1].split("+")[-1] for c in t_cands]
                        m_name = str(h["methodName"])
                        if (any(ts in apk_meta_strings for ts in t_shorts) and (m_name in apk_meta_strings)) or _is_optional_apk_member(t_cands, m_name):
                            h["status"] = "ALIVE_APK_BASELINE"
                            apk_verified_hooks += 1
                            continue
                    android_dead.append(h)
            android_game_cnt = len(g_rows)
            android_alive_cnt = sum(1 for h in g_rows if h["status"] in ("ALIVE", "AMBIGUOUS_OVERLOAD", "ALIVE_APK_BASELINE"))
            for dp in android_dead:
                violations.append(f"[Android DeadHook] {dp['file']}:{dp['line']} {dp['typeName']}.{dp['methodName']} ({dp['status']})")
            if not android_dead:
                extra_note = (
                    f"（含 {apk_verified_hooks} 处 S20 底包专属符号经真实 APK global-metadata.dat 交叉验真）"
                    if apk_verified_hooks > 0 else ""
                )
                checks_passed.append(f"Layer3 Android 全部 {android_alive_cnt}/{android_game_cnt} 个游戏 IL2CPP Hook 实机符号 100% 存活且 0 重复碰撞{extra_note}")

    # 5. v17.2 核心稳定域 PC<->Android Hook 差异矩阵硬门禁（18 个高危稳定性原版类）
    parity_passed, parity_violations, parity_summary = run_layer3_hook_parity_gate(
        repo_root, launcher_dir, android_scan
    )
    checks_passed.extend(parity_passed)
    violations.extend(parity_violations)

    # 6. v17.3 双端单一真源校验（log_red_flags.json 0 自愈真源 + shared_lifecycle_truth_cases.json 双端共享真值矩阵）
    ssot_errs: list[str] = []
    red_flags_path = repo_root / "tools" / "log_red_flags.json"
    if not red_flags_path.is_file():
        ssot_errs.append("[SSOT LogRedFlags] 缺少日志红牌单一真源 tools/log_red_flags.json")
    else:
        try:
            rf_cfg = json.loads(red_flags_path.read_text(encoding="utf-8-sig"))
            sh_rules = rf_cfg.get("self_heal_zero_tolerance") or []
            if not sh_rules:
                ssot_errs.append("[SSOT LogRedFlags] tools/log_red_flags.json 缺少 self_heal_zero_tolerance 规则")
            for r in sh_rules:
                if int(r.get("threshold") or 0) != 1:
                    ssot_errs.append(
                        f"[SSOT LogRedFlags] 自愈规则 `{r.get('id')}` threshold={r.get('threshold')}（v17.3 必须为 1 即 0 自愈容忍）"
                    )
            for consumer_rel in ("tools/runtime_smoke_gate.py", "tools/diag_ai.py"):
                c_path = repo_root / consumer_rel
                if c_path.is_file() and "log_red_flags.json" not in c_path.read_text(encoding="utf-8", errors="ignore"):
                    ssot_errs.append(f"[SSOT LogRedFlags] {consumer_rel} 未读取 tools/log_red_flags.json 单一真源")
        except Exception as ex:
            ssot_errs.append(f"[SSOT LogRedFlags] tools/log_red_flags.json 解析失败: {ex}")

    truth_cases_path = repo_root / "tools" / "shared_lifecycle_truth_cases.json"
    if not truth_cases_path.is_file():
        ssot_errs.append("[SSOT SharedTruth] 缺少双端共享生命周期真值用例矩阵 tools/shared_lifecycle_truth_cases.json")
    else:
        try:
            tc_cfg = json.loads(truth_cases_path.read_text(encoding="utf-8-sig"))
            suites = tc_cfg.get("suites") or {}
            anchors = tc_cfg.get("android_parity_anchors") or {}
            total_cases = sum(len(v) for v in suites.values() if isinstance(v, list))
            if len(suites) < 15 or total_cases < 70:
                ssot_errs.append(
                    f"[SSOT SharedTruth] shared_lifecycle_truth_cases.json 覆盖不足 (suites={len(suites)}, cases={total_cases})"
                )
            pc_math_path = launcher_dir / "Core" / "ClientLifecycleDecisionMath.cs"
            pc_math_src = _strip_line_comments(pc_math_path)
            an_corpus = ""
            if android_repo.is_dir() and (android_repo / "native-hook").is_dir():
                an_corpus = "\n".join(
                    _strip_line_comments(p)
                    for p in sorted((android_repo / "native-hook").glob("*.[ch]pp"))
                )
            for suite_key, meta in sorted(anchors.items()):
                if not isinstance(meta, dict):
                    continue
                pc_m = str(meta.get("pc_method") or "").strip()
                an_s = str(meta.get("android_symbol") or "").strip()
                if pc_m and pc_m not in pc_math_src:
                    ssot_errs.append(f"[SSOT SharedTruth] PC ClientLifecycleDecisionMath.cs 缺失真值函数 `{pc_m}` (suite={suite_key})")
                if an_corpus and an_s and an_s not in an_corpus:
                    ssot_errs.append(f"[SSOT SharedTruth] Android native-hook 缺失共享真值对齐锚点 `{an_s}` (suite={suite_key})")
        except Exception as ex:
            ssot_errs.append(f"[SSOT SharedTruth] tools/shared_lifecycle_truth_cases.json 解析失败: {ex}")

    if ssot_errs:
        violations.extend(ssot_errs)
    else:
        checks_passed.append(
            "v17.3 双端单一真源校验通过（tools/log_red_flags.json 0 自愈红牌 + tools/shared_lifecycle_truth_cases.json 双端真值锚点完好）"
        )

    # 7. v17.4 ARM64 真机二进制序言铁闸（本地存在 arm64-v8a libil2cpp.so / 底包 APK 时强制逐钩子解码校验）
    arm64_prologue_summary: dict[str, Any] = {}
    if not android_scan.get("skipped"):
        arm64_passed, arm64_vios, arm64_prologue_summary = run_android_arm64_prologue_gate(android_repo, a_hooks)
        checks_passed.extend(arm64_passed)
        violations.extend(arm64_vios)

    # 8. v17.4 跨端档位预设真源零漂移铁闸（CustomRuleModels.cs ≡ PC CustomGameplayUI.Models.cs ≡ Android bazaar_console.html）
    preset_passed, preset_vios, preset_ssot_summary = run_cross_end_preset_ssot_gate(repo_root, launcher_dir, android_repo)
    checks_passed.extend(preset_passed)
    violations.extend(preset_vios)

    # 9. v18.2 权威 GameData.db <-> dist/data/GameData.db.zip <-> dataset-worker/GameData.db.zip 强制 SHA-256 一致性硬门禁
    effective_db = db_path if db_path is not None else (repo_root / "dist" / "data" / "GameData.db")
    zip_passed, zip_vios, zip_sync_summary = verify_gamedata_zip_consistency(effective_db, repo_root)
    checks_passed.extend(zip_passed)
    violations.extend(zip_vios)

    status = "RED" if violations else "GREEN"
    return {
        "status": status,
        "androidSkipped": bool(android_scan.get("skipped")),
        "androidGameHooks": android_game_cnt,
        "androidAliveHooks": android_alive_cnt,
        "androidDeadHooks": android_dead,
        "androidIl2CppReflection": il2cpp_reflection_summary,
        "androidArm64Prologue": arm64_prologue_summary,
        "crossEndPresetSsot": preset_ssot_summary,
        "gamedataZipSync": zip_sync_summary,
        "layer3HookParity": parity_summary,
        "checksPassed": checks_passed,
        "violations": violations,
    }


def compute_health_score(s1: dict[str, Any], s2: dict[str, Any], s3: dict[str, Any], s4: dict[str, Any], s5: dict[str, Any] | None = None) -> dict[str, Any]:
    score = 100
    deductions: list[str] = []

    # Stage 1 扣分
    if s1.get("schemaDrift"):
        score -= 25
        deductions.append(f"Stage 1: 检测到 {len(s1['schemaDrift'])} 处 GameData.db 表结构漂移 (-25)")
    unimpl_types = s1.get("unimplementedNewDollarTypes") or []
    if unimpl_types:
        score -= 15
        deductions.append(f"Stage 1: 检测到 {len(unimpl_types)} 种 BazaarCore 尚未实现的未知规则 $type (-15)")
    if not s1.get("levelUpLv11To30Uniform800", True):
        score -= 5
        deductions.append("Stage 1: level_ups Lv11-30 HP 非恒定 800 (-5)")

    # Stage 2 扣分
    if s2.get("skipped"):
        score -= 5
        deductions.append("Stage 2: 未找到 catalog.bin，跳过资产核验 (-5)")
    else:
        ck = s2.get("criticalKeys") or {}
        if not all(ck.values()):
            score -= 20
            deductions.append("Stage 2: 关键硬编码 Addressables Key 失效 (-20)")
        broken_wl = (s2.get("cards") or {}).get("whitelistBrokenInCatalogCount", 0)
        if broken_wl > 0:
            pen = min(20, broken_wl * 2)
            score -= pen
            deductions.append(f"Stage 2: 白名单中有 {broken_wl} 张卡在 catalog.bin 失效 (-{pen})")
        broken_coll = (s2.get("collectibles") or {}).get("whitelistBrokenInCatalogCount", 0)
        if broken_coll > 0:
            pen = min(20, broken_coll * 5)
            score -= pen
            deductions.append(f"Stage 2: 藏品白名单中有 {broken_coll} 项缺失 32 位 GUID Location 资产 (-{pen})")
        stale_wl = (s2.get("cards") or {}).get("staleWhitelistNotInDbCount", 0)
        if stale_wl > 0:
            score -= 3
            deductions.append(f"Stage 2: valid_card_ids.json 含 {stale_wl} 条 DB 已移除旧卡 (-3)")
        new_valid = (s2.get("cards") or {}).get("newValidNotInWhitelistCount", 0)
        if new_valid > 0:
            score -= 3
            deductions.append(f"Stage 2: 有 {new_valid} 张新有效资产卡尚未合入白名单 (-3)")

    # Stage 3 扣分
    after = s3.get("afterOverlay") or {}
    if after.get("remainingP0Active", 0) > 0:
        pen = min(20, after["remainingP0Active"] * 2)
        score -= pen
        deductions.append(f"Stage 3: 仍有 {after['remainingP0Active']} 条 P0 活跃可见文本未汉化 (-{pen})")
    if after.get("remainingP1Whitelist", 0) > 0:
        pen = min(10, max(2, after["remainingP1Whitelist"] // 10))
        score -= pen
        deductions.append(f"Stage 3: 仍有 {after['remainingP1Whitelist']} 条白名单/挑战文本未汉化 (-{pen})")

    # Stage 4 扣分
    if s4.get("skipped"):
        score -= 10
        deductions.append("Stage 4: 未执行 live Steam Managed DLL 钩子核验 (-10)")
    elif s4.get("error"):
        score -= 30
        deductions.append("Stage 4: Mono.Cecil 核验运行异常 (-30)")
    else:
        sm = s4.get("summary") or {}
        if sm.get("messagePackDriftCount", 0) > 0:
            score -= 35
            deductions.append(f"Stage 4: MessagePack DTO 发生 {sm['messagePackDriftCount']} 处契约漂移（高危阻断）(-35)")
        if sm.get("deadPatchCount", 0) > 0:
            pen = min(25, sm["deadPatchCount"] * 3)
            score -= pen
            deductions.append(f"Stage 4: 存在 {sm['deadPatchCount']} 个失效死补丁 (-{pen})")
        if sm.get("ambiguousOverloadCount", 0) > 0:
            pen = min(10, sm["ambiguousOverloadCount"] * 2)
            score -= pen
            deductions.append(f"Stage 4: 存在 {sm['ambiguousOverloadCount']} 处多重载未锁签名钩子 (-{pen})")
        if sm.get("missingFields", 0) > 0:
            pen = min(20, sm["missingFields"] * 5)
            score -= pen
            deductions.append(f"Stage 4: 存在 {sm['missingFields']} 个缺失反射字段 (-{pen})")

    if s5 and s5.get("violations"):
        pen = min(35, len(s5["violations"]) * 15)
        score -= pen
        deductions.append(f"Stage 5: 存在 {len(s5['violations'])} 项统一架构/Android 契约违规 (-{pen})")

    has_broken_coll = ((s2.get("collectibles") or {}).get("whitelistBrokenInCatalogCount", 0) > 0)
    has_zip_sync_err = bool(s5 and s5.get("gamedataZipSync") and not s5["gamedataZipSync"].get("ok", True))

    score = max(0, min(100, score))
    if score >= 90 and not has_broken_coll and not has_zip_sync_err and not (s4.get("summary") or {}).get("messagePackDriftCount") and not (s5 or {}).get("violations"):
        grade, badge = "GREEN", "🟢 绿灯（健康可发包）"
    elif score >= 70 and not has_broken_coll and not has_zip_sync_err and not (s4.get("summary") or {}).get("messagePackDriftCount"):
        grade, badge = "YELLOW", "🟡 黄灯（可用，建议处理告警项）"
    else:
        grade, badge = "RED", "🔴 红灯（存在阻断级兼容风险）"

    return {
        "score": score,
        "grade": grade,
        "badge": badge,
        "deductions": deductions,
    }


def render_markdown_report(report: dict[str, Any]) -> str:
    h = report["health"]
    s1 = report["stages"]["stage1_db_diff"]
    s2 = report["stages"]["stage2_asset_audit"]
    s3 = report["stages"]["stage3_l10n_diff"]
    s4 = report["stages"]["stage4_harmony_check"]
    s5 = report["stages"].get("stage5_architecture_audit") or {"status": "GREEN", "checksPassed": [], "violations": [], "androidAliveHooks": 0, "androidGameHooks": 0}

    lines: list[str] = [
        "# 大巴扎官方 Steam 更新兼容体检报告（compat_doctor）",
        "",
        f"> **体检时间（UTC）**：`{report['generatedAt']}`  ",
        f"> **健康总分**：**{h['score']} / 100** —— {h['badge']}  ",
        f"> **检查对象**：DB `{s1['dbPath']}` | Steam `{s4.get('managedDir', 'N/A')}`",
        "",
        "---",
        "",
        "## 0. 综合健康总览与扣分明细",
        "",
        "| 体检阶段 | 模块名称 | 状态 | 核心结论摘要 |",
        "| :--- | :--- | :---: | :--- |",
        f"| **Stage 1** | `GameData.db` 差异审计 | `{s1['status']}` | 表结构漂移 {len(s1['schemaDrift'])} 处，基线新增 `$type` {len(s1['newDollarTypes'])} 种（未实现 {len(s1.get('unimplementedNewDollarTypes', []))} 种），共 {s1['tableCounts'].get('cards', 0)} 卡 / {s1['tableCounts'].get('monsters', 0)} 怪 |",
        f"| **Stage 2** | Addressables 资产白名单审计 | `{s2['status']}` | "
        + (
            "已跳过（未定位 catalog.bin）"
            if s2.get("skipped")
            else f"有效卡 {s2['cards']['liveValid']}，卡白名单失效 {s2['cards']['whitelistBrokenInCatalogCount']}，藏品 GUID32 失效 {s2['collectibles'].get('whitelistBrokenInCatalogCount', 0)}，旧卡残留 {s2['cards']['staleWhitelistNotInDbCount']}，新增可用未入库 {s2['cards']['newValidNotInWhitelistCount']}"
        )
        + " |",
        f"| **Stage 3** | 全链路汉化缺口扫描 | `{s3['status']}` | 叠加外挂词典后：P0 活跃可见剩余 **{s3['afterOverlay']['remainingP0Active']}**（覆盖率 {s3['afterOverlay']['activeCoveragePct']}%），白名单剩余 **{s3['afterOverlay']['remainingP1Whitelist']}**，全库总覆盖率 **{s3['afterOverlay']['totalCoveragePct']}%** |",
        f"| **Stage 4** | Harmony 钩子与 DTO 契约核验 | `{s4['status']}` | "
        + (
            f"异常/跳过：{s4.get('reason') or s4.get('error')}"
            if s4.get("skipped") or s4.get("error")
            else f"游戏 DLL 钩子存活 **{s4['summary']['aliveHooks']}/{s4['summary']['gameDllHooks']}（{s4['summary']['hookSurvivalPct']}%）**，死补丁 {s4['summary']['deadPatchCount']}，多重载告警 {s4['summary']['ambiguousOverloadCount']}，MessagePack DTO 漂移 {s4['summary']['messagePackDriftCount']}"
        )
        + " |",
        f"| **Stage 5** | 双端统一架构与 Android Hook 门禁 | `{s5['status']}` | Android 钩子存活 **{s5.get('androidAliveHooks', 0)}/{s5.get('androidGameHooks', 0)}**，架构契约通过 **{len(s5.get('checksPassed', []))}** 项，违规 **{len(s5.get('violations', []))}** 项 |",
        "",
    ]

    if h["deductions"]:
        lines.append("### 扣分与整改提示")
        for d in h["deductions"]:
            lines.append(f"- {d}")
        lines.append("")
    else:
        lines.append("> 所有五阶段检查项全部满分通过，无扣分项。\n")

    # Stage 1 详情
    lines.extend([
        "---",
        "",
        "## 1. Stage 1：`GameData.db` 表结构与行级增量审计",
        "",
        f"- **当前数据库**：`{s1['dbPath']}`（{s1['dbSizeBytes']:,} B）",
        f"- **基线数据库**：`{s1['baselineDbPath'] or '未指定'}`",
        f"- **规则 `$type` 种类**：{s1['dollarTypeCount']} 种（新增：{len(s1['newDollarTypes'])}，移除：{len(s1['removedDollarTypes'])}）",
        f"- **英雄枚举**：`{', '.join(s1['heroes'])}`（新增：{s1['newHeroes'] or '无'}）",
        f"- **权威常数校验**：Legendary 买价 Small/Medium/Large = `{s1['standardPricesLegendary']['SmallBuy']}/{s1['standardPricesLegendary']['MediumBuy']}/{s1['standardPricesLegendary']['LargeBuy']}`；Lv11–30 HP 恒定 800 = `{s1['levelUpLv11To30Uniform800']}`",
        "",
    ])
    if s1["tableDiffs"]:
        lines.extend([
            "| 数据表 | 基线行数 | 当前行数 | 新增 | 移除 | 内容变更 |",
            "| :--- | ---: | ---: | ---: | ---: | ---: |",
        ])
        for tbl, d in s1["tableDiffs"].items():
            lines.append(f"| `{tbl}` | {d['baseline']} | {d['current']} | +{d['added']} | -{d['removed']} | ~{d['changed']} |")
        lines.append("")

    if s1["cardDiffsByType"]:
        lines.extend([
            "### 卡牌（`cards`）按类型增删改统计",
            "",
            "| 卡牌类型 | 新增 | 移除 | 内容变更 |",
            "| :--- | ---: | ---: | ---: |",
        ])
        for ct, d in s1["cardDiffsByType"].items():
            lines.append(f"| `{ct}` | +{d['added']} | -{d['removed']} | ~{d['changed']} |")
        lines.append("")

    # Stage 2 详情
    lines.extend([
        "---",
        "",
        "## 2. Stage 2：Steam Addressables `catalog.bin` 与资产白名单审计",
        "",
    ])
    if s2.get("skipped"):
        lines.append(f"- 跳过原因：{s2['reason']}\n")
    else:
        c2 = s2["cards"]
        col2 = s2["collectibles"]
        lines.extend([
            f"- **catalog.bin**：`{s2['catalogPath']}`（{s2['catalogSizeBytes']:,} B，提取显式键 {s2['catalogExtractedKeys']:,} 条）",
            f"- **关键硬编码资产键存活**：`{json.dumps(s2['criticalKeys'], ensure_ascii=False)}`",
            f"- **卡牌白名单核验**：DB 核查 {c2['dbChecked']} 张 → 实测可用 **{c2['liveValid']}** 张 / 缺资产 {c2['liveMissingAssets']} 张；现有 `valid_card_ids.json` 共 {c2['whitelistTotal']} 张",
            f"  - 白名单内资产在 catalog.bin 失效：**{c2['whitelistBrokenInCatalogCount']}** 张",
            f"  - 白名单内含 DB 已移除旧卡：**{c2['staleWhitelistNotInDbCount']}** 张",
            f"  - DB 新增有效卡尚未入白名单：**{c2['newValidNotInWhitelistCount']}** 张",
            f"- **藏品白名单核验（GUID32 强门禁）**：DB 共 {col2['dbTotal']} 项（catalog 有效 {col2.get('liveValid', col2['dbTotal'])} 项）vs `valid_collectible_ids.json` 共 {col2['whitelistTotal']} 项（**白名单 GUID32 失效 {col2.get('whitelistBrokenInCatalogCount', 0)}**，有效未入白名单 {col2['dbNotInWhitelistCount']}，白名单陈旧 {col2['staleWhitelistNotInDbCount']}）",
            "",
        ])

    # Stage 3 详情
    b3 = s3["beforeOverlay"]
    a3 = s3["afterOverlay"]
    lines.extend([
        "---",
        "",
        "## 3. Stage 3：全链路汉化覆盖率与增量待翻导出",
        "",
        f"- **官方 `zh-CN.bytes`**：{s3['zhBytesEntries']:,} 条（其中检出官服留存未译英文 {s3.get('officialUntranslatedDetected', 0):,} 条，叠加外挂后剩余未覆盖 **{s3.get('officialUntranslatedRemaining', 0)}** 条）",
        f"- **外挂词典 `custom_zh_overlay.json`**：版本 `{s3['overlay'].get('revision', '未加载')}`，`sha256={str(s3['overlay'].get('sha256', ''))[:16]}...`",
        f"- **待翻模板已导出至**：`{s3['todoTemplatePath']}`",
        "",
        "| 统计维度 | 仅官方 `zh-CN.bytes` 缺失 | 叠加 `custom_zh_overlay.json` 剩余 | 补齐覆盖率 |",
        "| :--- | ---: | ---: | ---: |",
        f"| **P0 活跃可见缺口** | {b3['activeVisibleMissing']} | **{a3['remainingP0Active']}** | **{a3['activeCoveragePct']}%** |",
        f"| **P1 白名单与挑战缺口** | {b3['whitelistAndChallengesMissing']} | **{a3['remainingP0Active'] + a3['remainingP1Whitelist']}** | **{a3['whitelistCoveragePct']}%** |",
        f"| **全库去重 MD5 总缺口** | {b3['totalMissingMd5']} | **{a3['remainingTotal']}** | **{a3['totalCoveragePct']}%** |",
        "",
    ])

    # Stage 4 详情
    lines.extend([
        "---",
        "",
        "## 4. Stage 4：`BazaarLauncher` Harmony 钩子与 MessagePack DTO 契约实机核验",
        "",
    ])
    if s4.get("skipped") or s4.get("error"):
        lines.append(f"- 未完成核验：{s4.get('reason') or s4.get('error')}\n")
    else:
        sm = s4["summary"]
        lines.extend([
            f"- **已扫描核心程序集**：{len(s4['loadedAssemblies'])} 个（索引类型总数 {s4['indexedTypeCount']:,}）",
            f"- **Harmony 钩子存活率**：**{sm['aliveHooks']} / {sm['gameDllHooks']}（{sm['hookSurvivalPct']}%）**（另含 {sm['totalScannedHooks'] - sm['gameDllHooks']} 个 BCL/可选钩子；NonPublic 侵入钩子 {sm['nonPublicHookCount']} 个）",
            f"- **关键反射字段存活率**：**{sm['aliveFields']} / {sm['totalScannedFields']}**（含自动属性背字段 `<Prop>k__BackingField` {sm['backingFieldsCount']} 处）",
            f"- **MessagePack DTO 契约核验**：共比对 `ext/BazaarGameShared.dll` vs live Steam DLL **{sm['messagePackCheckedTypes']}** 个 `[MessagePackObject]` 类型，漂移数 = **{sm['messagePackDriftCount']}**",
            "",
        ])
        if s4["deadPatches"]:
            lines.extend([
                "### 检出的失效死补丁（Dead Patches）",
                "",
                "| 来源文件:行号 | 目标类型 | 目标方法 | 风险级 | 状态 |",
                "| :--- | :--- | :--- | :---: | :---: |",
            ])
            for dp in s4["deadPatches"]:
                lines.append(f"| `{dp['file']}:{dp['line']}` | `{dp['typeName']}` | `{dp['methodName']}` | `{dp['risk']}` | `{dp['status']}` |")
            lines.append("")

        if s4["ambiguousOverloads"]:
            lines.extend([
                "### 检出的多重载未锁签名钩子（签名漂移风险）",
                "",
                "| 来源文件:行号 | 目标类型 | 目标方法 | 重载数 | 现有重载签名 |",
                "| :--- | :--- | :--- | ---: | :--- |",
            ])
            for ao in s4["ambiguousOverloads"]:
                sigs = " ; ".join(ao.get("signatures") or [])
                lines.append(f"| `{ao['file']}:{ao['line']}` | `{ao['typeName']}` | `{ao['methodName']}` | {ao['overloadCount']} | `{sigs}` |")
            lines.append("")

        if s4["messagePackDrifts"]:
            lines.append("### MessagePack DTO 契约漂移（阻断级告警）\n")
            for dr in s4["messagePackDrifts"][:30]:
                lines.append(f"- `{dr['type']}`：{dr['detail']}")
            lines.append("")

    lines.extend([
        "---",
        "",
        "## 5. Stage 5：双端统一收敛架构与 Android IL2CPP 契约核验",
        "",
        f"- **Android 游戏 IL2CPP Hook 存活率**：**{s5.get('androidAliveHooks', 0)} / {s5.get('androidGameHooks', 0)}**",
    ])
    hp = s5.get("layer3HookParity") or {}
    if hp:
        lines.append(
            f"- **核心稳定域 {hp.get('lockedClassCount', len(LAYER3_CORE_STABILITY_CLASSES))} 类双端 Hook 差异矩阵**：PC 共 **{hp.get('pcCoreHooks', 0)}** 项"
            f"（`PARITY_OK` **{hp.get('parityOkCount', 0)}** + 显式登记 PC-only **{hp.get('allowlistedPcOnlyCount', 0)}**，"
            f"漏登记 **{len(hp.get('unregisteredPcOnly') or [])}**）"
        )
    ir = s5.get("androidIl2CppReflection") or {}
    if ir:
        lines.append(
            f"- **Android IL2CPP 反射查找全量静态体检**：扫描 **{ir.get('scannedClassGroups', 0)}** 组 `FindClass` + **{ir.get('scannedMemberLookups', 0)}** 处成员反射"
            f"（显式接口名坑 **{ir.get('explicitInterfaceBugs', 0)}**，错命名空间 **{ir.get('wrongNamespaceBugs', 0)}**，未声明死反射 **{ir.get('zeroHitDeadLookups', 0)}**）"
        )
    a64 = s5.get("androidArm64Prologue") or {}
    if a64:
        if a64.get("skipped"):
            lines.append(f"- **Android ARM64 真机序言二进制铁闸**：跳过（{a64.get('reason', '')}）")
        else:
            lines.append(
                f"- **Android ARM64 真机序言二进制铁闸**：源 `{a64.get('source', '')}`，验真 **{a64.get('checkedHooks', 0)}** 处存活钩子，"
                f"ARM64 拒挂 **{a64.get('rejectedCount', 0)}** 处"
            )
    ps = s5.get("crossEndPresetSsot") or {}
    if ps:
        lines.append(
            f"- **跨端档位预设真源零漂移铁闸**：PC 核验=`{ps.get('pcChecked', False)}`，Android 核验=`{ps.get('androidChecked', False)}`，"
            f"漂移项 **{ps.get('driftCount', 0)}**"
        )
    zs = s5.get("gamedataZipSync") or {}
    if zs:
        lines.append(
            f"- **GameData.db ↔ GameData.db.zip 三端 SHA-256 铁闸**：状态=`{'PASS' if zs.get('ok') else 'FAIL'}`，"
            f"权威库 `sha={str(zs.get('dbSha256') or '')[:16]}`（已检 {len(zs.get('archives') or [])} 份压缩包）"
        )
    for cp in s5.get("checksPassed", []):
        lines.append(f"- ✅ {cp}")
    for vio in s5.get("violations", []):
        lines.append(f"- ❌ {vio}")
    lines.append("")

    return "\n".join(lines).rstrip() + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(description="大巴扎官方 Steam 更新五阶段离线兼容体检 CLI。")
    parser.add_argument("--db", type=pathlib.Path, default=None, help="目标权威 GameData.db 路径")
    parser.add_argument("--baseline-db", type=pathlib.Path, default=None, help="对比基线 GameData.db 路径")
    parser.add_argument("--game-dir", type=pathlib.Path, default=DEFAULT_STEAM_DIR, help="Steam 游戏根目录")
    parser.add_argument("--zh-bytes", type=pathlib.Path, default=None, help="官方 zh-CN.bytes 路径")
    parser.add_argument("--overlay", type=pathlib.Path, default=None, help="外挂 custom_zh_overlay.json 路径")
    parser.add_argument("--valid-cards", type=pathlib.Path, default=None, help="valid_card_ids.json 路径")
    parser.add_argument("--valid-collectibles", type=pathlib.Path, default=None, help="valid_collectible_ids.json 路径")
    parser.add_argument("--launcher-dir", type=pathlib.Path, default=REPO_ROOT / "src" / "BazaarLauncher", help="BazaarLauncher 源码目录")
    parser.add_argument("--android-repo", type=pathlib.Path, default=ANDROID_REPO_DEFAULT, help="安卓端仓库根目录")
    parser.add_argument("--out-md", type=pathlib.Path, default=REPO_ROOT / "logs" / "compat_doctor_report.md", help="Markdown 报告输出路径")
    parser.add_argument("--out-json", type=pathlib.Path, default=REPO_ROOT / "logs" / "compat_doctor_report.json", help="JSON 报告输出路径")
    parser.add_argument("--l10n-todo", type=pathlib.Path, default=REPO_ROOT / "logs" / "l10n_todo.json", help="增量待翻模板输出路径")
    parser.add_argument("--strict", action="store_true", help="开启 CI 严格退出码（GREEN=0, YELLOW=1, RED=2）；默认报告生成成功即返回 0")
    parser.add_argument("--self-test-il2cpp-reflection", action="store_true", help="运行 Android IL2CPP 全量反射体检引擎正反例隔离自测（零修改真实源码）")
    args = parser.parse_args()

    if args.self_test_il2cpp_reflection:
        managed_dir_st = args.game_dir / "TheBazaar_Data" / "Managed"
        cecil_dll_st = first_existing(
            args.game_dir / "BepInEx" / "core" / "Mono.Cecil.dll",
            REPO_ROOT / "ext" / "bepinex" / "core" / "Mono.Cecil.dll",
            REPO_ROOT / "ext" / "Mono.Cecil.dll",
            *list((REPO_ROOT / "ext").rglob("Mono.Cecil.dll")) if (REPO_ROOT / "ext").is_dir() else [],
        )
        return run_self_test_il2cpp_reflection(args.android_repo, managed_dir_st, cecil_dll_st)

    db_path = first_existing(
        args.db,
        REPO_ROOT / "dist" / "data" / "GameData.db",
        MAIN_REPO_FALLBACK / "dist" / "data" / "GameData.db",
    )
    if not db_path:
        print("[compat_doctor] 错误：未找到权威 GameData.db", file=sys.stderr)
        return 2

    baseline_db_path = first_existing(
        args.baseline_db,
        REPO_ROOT / "docs" / "recon" / "gamedata" / "GameData.db",
        MAIN_REPO_FALLBACK / "docs" / "recon" / "gamedata" / "GameData.db",
    )
    if baseline_db_path and baseline_db_path.resolve() == db_path.resolve():
        baseline_db_path = None

    catalog_path = args.game_dir / "TheBazaar_Data" / "StreamingAssets" / "aa" / "catalog.bin"
    managed_dir = args.game_dir / "TheBazaar_Data" / "Managed"
    cecil_dll = first_existing(
        args.game_dir / "BepInEx" / "core" / "Mono.Cecil.dll",
        REPO_ROOT / "ext" / "bepinex" / "core" / "Mono.Cecil.dll",
        REPO_ROOT / "ext" / "Mono.Cecil.dll",
        *list((REPO_ROOT / "ext").rglob("Mono.Cecil.dll")) if (REPO_ROOT / "ext").is_dir() else [],
    )
    ext_shared_dll = first_existing(
        REPO_ROOT / "ext" / "BazaarGameShared.dll",
        *list((REPO_ROOT / "ext").rglob("BazaarGameShared.dll")) if (REPO_ROOT / "ext").is_dir() else [],
    )

    zh_bytes = first_existing(
        args.zh_bytes,
        REPO_ROOT / "dist" / "data" / "translations" / "zh-CN.bytes",
        MAIN_REPO_FALLBACK / "dist" / "data" / "translations" / "zh-CN.bytes",
    )
    overlay_path = first_existing(
        args.overlay,
        REPO_ROOT / "dist" / "data" / "translations" / "custom_zh_overlay.json",
        REPO_ROOT / "tools" / "data" / "custom_zh_overlay.json",
    )
    valid_cards = first_existing(
        args.valid_cards,
        REPO_ROOT / "dist" / "data" / "valid_card_ids.json",
        MAIN_REPO_FALLBACK / "dist" / "data" / "valid_card_ids.json",
    )
    valid_collectibles = first_existing(
        args.valid_collectibles,
        REPO_ROOT / "dist" / "data" / "valid_collectible_ids.json",
        MAIN_REPO_FALLBACK / "dist" / "data" / "valid_collectible_ids.json",
    )

    # 0. 自动单源同步技能镜像（SSOT: .agents/skills/bazaar-mod-creator -> docs/skills & 全局 ~/.gemini）
    try:
        import sync_skill_mirrors as _ssm
        _ssm.sync_all(check_only=False, quiet=False)
    except Exception as _ssm_ex:
        print(f"[compat_doctor] 警告：自动同步技能镜像失败（{_ssm_ex}）")

    print("[compat_doctor] 开始执行官方 Steam 更新五阶段兼容体检...")
    s1 = run_stage1_db_diff(db_path, baseline_db_path)
    print(f"  [Stage 1] DB 差异审计完成: status={s1['status']}, cards={s1['tableCounts'].get('cards', 0)}, monsters={s1['tableCounts'].get('monsters', 0)}")

    s2 = run_stage2_asset_audit(db_path, catalog_path, valid_cards, valid_collectibles)
    print(f"  [Stage 2] Addressables 资产审计完成: status={s2['status']}")

    s3 = run_stage3_l10n_diff(db_path, zh_bytes, overlay_path, valid_cards, args.l10n_todo)
    print(
        f"  [Stage 3] 汉化缺口扫描完成: status={s3['status']}, "
        f"剩余 P0={s3['afterOverlay']['remainingP0Active']}, 总覆盖率={s3['afterOverlay']['totalCoveragePct']}%"
    )

    s4 = run_stage4_harmony_check(args.launcher_dir, managed_dir, cecil_dll, ext_shared_dll)
    if s4.get("summary"):
        sm = s4["summary"]
        print(
            f"  [Stage 4] Harmony 钩子核验完成: status={s4['status']}, "
            f"存活={sm['aliveHooks']}/{sm['gameDllHooks']} ({sm['hookSurvivalPct']}%), "
            f"死补丁={sm['deadPatchCount']}, 多重载={sm['ambiguousOverloadCount']}, DTO漂移={sm['messagePackDriftCount']}"
        )
    else:
        print(f"  [Stage 4] Harmony 钩子核验: status={s4['status']} ({s4.get('reason') or s4.get('error')})")

    s5 = run_stage5_architecture_audit(REPO_ROOT, args.launcher_dir, args.android_repo, managed_dir, cecil_dll, db_path=db_path)
    print(
        f"  [Stage 5] 双端架构与 Android Hook 核验完成: status={s5['status']}, "
        f"Android存活={s5['androidAliveHooks']}/{s5['androidGameHooks']}, 契约违规={len(s5['violations'])}"
    )

    health = compute_health_score(s1, s2, s3, s4, s5)
    report = {
        "schemaVersion": 2,
        "generatedAt": dt.datetime.now(dt.timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z"),
        "health": health,
        "stages": {
            "stage1_db_diff": s1,
            "stage2_asset_audit": s2,
            "stage3_l10n_diff": s3,
            "stage4_harmony_check": s4,
            "stage5_architecture_audit": s5,
        },
    }

    atomic_write_text(args.out_json, json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    md_text = render_markdown_report(report)
    atomic_write_text(args.out_md, md_text)

    print(f"  [Stage 5] 体检报告已生成:")
    print(f"            健康评分 : {health['score']}/100 ({health['badge']})")
    print(f"            Markdown : {args.out_md}")
    print(f"            JSON     : {args.out_json}")
    print(f"            待翻模板 : {args.l10n_todo}")

    if args.strict:
        return {"GREEN": 0, "YELLOW": 1, "RED": 2}.get(health["grade"], 2)
    return 0


if __name__ == "__main__":
    sys.exit(main())
