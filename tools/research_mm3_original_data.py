#!/usr/bin/env python3
"""Decode the original MM3 tables needed by the roguelike rewrite.

This is a read-only research tool.  It consumes the ROM tables produced by
tools/extract_mm3_original_research_tables.py and a *draft* glyph dictionary.
The numeric record layout and raw glyph sequences are direct observations;
the draft dictionary is only a best-effort reading aid and is not authoritative
for names.  Field semantics marked "candidate" still require a consumer or
live-game verification.
"""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import struct


ROOT = Path(__file__).resolve().parents[1]
UNKNOWN = "▢"
CATEGORY_LABELS = {
    0: "空记录", 1: "人类武器", 2: "头部防具", 3: "身体防具", 4: "足部防具",
    5: "手部防具", 6: "饰品", 7: "普通道具", 8: "治疗道具", 9: "战斗道具",
    11: "战车本体/车型", 12: "引擎", 13: "C装置", 14: "车载武器(14类)",
    15: "车载武器(15类)", 16: "车载武器(16类)", 17: "车载武器(17类)",
    18: "车载武器(18类)", 19: "车载武器(19类)", 20: "车载物资(20类)",
    21: "车载物资(21类)", 22: "车载物资(22类)", 23: "车载物资(23类)",
    25: "废铁(25类)", 26: "事件/素材(26类)", 27: "弹药(27类)",
}
HUMAN_SLOTS = ("weapon1", "weapon2", "weapon3", "head", "body", "hands", "feet", "accessory")


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def read_bytes(tables: Path, name: str) -> bytes:
    return (tables / name).read_bytes()


def glyphs_at(pool: bytes, byte_offset: int) -> list[int]:
    if byte_offset < 0 or byte_offset + 1 >= len(pool) or byte_offset % 2:
        raise ValueError(f"invalid NAM byte offset 0x{byte_offset:x}")
    out = []
    p = byte_offset
    while p + 1 < len(pool):
        glyph = struct.unpack_from("<H", pool, p)[0]
        if glyph == 0:
            break
        out.append(glyph)
        p += 2
        if len(out) > 512:
            raise ValueError(f"unterminated NAM string at 0x{byte_offset:x}")
    else:
        raise ValueError(f"unterminated NAM string at 0x{byte_offset:x}")
    return out


def decode_glyphs(glyphs: list[int], glyph_map: dict[int, str]) -> tuple[str, int]:
    out = []
    unknown = 0
    for glyph in glyphs:
        ch = glyph_map.get(glyph)
        if ch is None:
            out.append(UNKNOWN)
            unknown += 1
        else:
            out.append(ch)
    return "".join(out), unknown


def named_string(pool: bytes, byte_offset: int, glyph_map: dict[int, str]) -> dict:
    glyphs = glyphs_at(pool, byte_offset)
    text, unknown = decode_glyphs(glyphs, glyph_map)
    # A non-empty exact glyph sequence is only complete when every glyph is known.
    return {"name": text, "glyphs": glyphs, "unknownGlyphs": unknown,
            "complete": bool(text) and unknown == 0}


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--tables", type=Path, default=ROOT / "build" / "rom_tables")
    ap.add_argument("--glyph-map", type=Path, default=ROOT / "tools" / "mm3_glyph_map_draft.json")
    ap.add_argument("--out", type=Path, default=ROOT / "build" / "research" / "original_data_parsed.json")
    args = ap.parse_args()

    raw_map = json.loads(args.glyph_map.read_text(encoding="utf-8"))
    glyph_map = {int(k, 16): v for k, v in raw_map.items()}
    if len(glyph_map) != len(raw_map) or any(len(v) != 1 for v in glyph_map.values()):
        raise ValueError("glyph map must map distinct u16 IDs to single characters")

    table_names = (
        "ITEMLIST.ARR", "ITEMLIST.NAM", "PLAYER_INITDATA.ARR", "PLAYER_INITDATA.NAM",
        "CARINIT_INITDATA.ARR", "CARINIT_INITDATA.NAM", "ENE_MONSTER.ARR", "ENE_MONSTER.NAM",
        "ENGINE.ARR", "CUNIT.ARR", "CHASSIS.ARR", "CARWEPON.ARR", "CARITEM.ARR",
        "NINGEN_BUKI.ARR", "NINGEN_BOUGU.ARR", "NINGEN_DOUGU.ARR",
        "POPITEM_DATA.ARR", "TAKARA_TAKARABAKO.ARR", "TAKARA_TAKARABAKO_IDX.ARR",
        "HORIDASI_DATA.ARR", "HORIDASI_DATA_IDX.ARR", "FLAG_DEFINE.ARR", "FLAG_INIT.ARR",
        "SLOT_DATA.ARR", "MAP_INFO.ARR", "SYSWORD_JOBNAME.NAM", "SYSWORD_SUBCLASSNAME.NAM",
        "WANTED_DATA.NAM", "WANTED_INFO.NAM",
    )
    source_files = {name: {"bytes": (args.tables / name).stat().st_size,
                           "sha256": sha256(args.tables / name)} for name in table_names}

    item_arr = read_bytes(args.tables, "ITEMLIST.ARR")
    item_nam = read_bytes(args.tables, "ITEMLIST.NAM")
    if len(item_arr) % 12:
        raise ValueError("ITEMLIST.ARR is not a 12-byte record table")
    items = []
    item_by_id = {}
    for i in range(len(item_arr) // 12):
        name_off, cat, byte3, price, flag0, flag1, detail = struct.unpack_from("<HBBIBBH", item_arr, i * 12)
        # Native ITEMLIST.NAM references use byte offsets into a u16 array.
        info = named_string(item_nam, name_off, glyph_map)
        rec = {
            "id": i, "category": cat, "categoryLabel": CATEGORY_LABELS.get(cat, f"原版类别{cat}"),
            "price": price, "flags": [flag0, flag1], "detail": detail, "rawByte3": byte3,
            "name": info["name"], "nameComplete": info["complete"],
            "unknownGlyphs": info["unknownGlyphs"], "glyphs": info["glyphs"],
        }
        items.append(rec)
        item_by_id[i] = rec

    def item_ref(item_id: int) -> dict | None:
        if not item_id:
            return None
        item = item_by_id.get(item_id)
        if item is None:
            return {"id": item_id, "missing": True}
        return {"id": item_id, "category": item["category"], "categoryLabel": item["categoryLabel"],
                "name": item["name"], "nameComplete": item["nameComplete"]}

    player_arr = read_bytes(args.tables, "PLAYER_INITDATA.ARR")
    player_nam = read_bytes(args.tables, "PLAYER_INITDATA.NAM")
    if len(player_arr) % 28:
        raise ValueError("PLAYER_INITDATA.ARR is not a 28-byte record table")
    player_templates = []
    for i in range(len(player_arr) // 28):
        record = player_arr[i * 28:(i + 1) * 28]
        name_off = struct.unpack_from("<H", record)[0]
        words = list(struct.unpack_from("<13H", record, 2))
        info = named_string(player_nam, name_off, glyph_map)
        equipment = []
        for slot, item_id in zip(HUMAN_SLOTS, words[5:]):
            equipment.append({"slot": slot, "item": item_ref(item_id)})
        player_templates.append({
            "index": i, "name": info["name"], "glyphs": info["glyphs"],
            "nameComplete": info["complete"], "nameOffset": name_off,
            "headerWordsCandidate": words[:5],
            "equipmentCandidate": equipment,
            "equipmentIdsRaw": words[5:],
        })

    car_arr = read_bytes(args.tables, "CARINIT_INITDATA.ARR")
    car_nam = read_bytes(args.tables, "CARINIT_INITDATA.NAM")
    if len(car_arr) % 38:
        raise ValueError("CARINIT_INITDATA.ARR is not a 38-byte record table")
    vehicle_templates = []
    for i in range(len(car_arr) // 38):
        record = car_arr[i * 38:(i + 1) * 38]
        name_off = struct.unpack_from("<H", record)[0]
        words = list(struct.unpack_from("<18H", record, 2))
        info = named_string(car_nam, name_off, glyph_map)
        item_words = []
        for word_index, item_id in enumerate(words[:14], start=1):
            item_words.append({"word": word_index, "item": item_ref(item_id)})
        vehicle_templates.append({
            "index": i, "name": info["name"], "glyphs": info["glyphs"],
            "nameComplete": info["complete"], "nameOffset": name_off,
            "itemWordsCandidate": item_words,
            "trailingFlagWords": words[14:18],
            "allWordsRaw": words,
        })

    enemy_arr = read_bytes(args.tables, "ENE_MONSTER.ARR")
    enemy_nam = read_bytes(args.tables, "ENE_MONSTER.NAM")
    if len(enemy_arr) % 108:
        raise ValueError("ENE_MONSTER.ARR is not a 108-byte record table")
    monsters = []
    for i in range(len(enemy_arr) // 108):
        record = enemy_arr[i * 108:(i + 1) * 108]
        name_off = struct.unpack_from("<H", record)[0]
        stats = struct.unpack_from("<6H", record, 4)
        drops = [struct.unpack_from("<HH", record, off) for off in (0x60, 0x64, 0x68)]
        info = named_string(enemy_nam, name_off, glyph_map)
        monsters.append({
            "id": i, "name": info["name"], "glyphs": info["glyphs"],
            "nameComplete": info["complete"], "nameOffset": name_off,
            "level": record[0x15],
            "statsCandidate": {"hp": stats[0], "attack": stats[1], "defense": stats[2],
                               "speed": stats[3], "experience": stats[4], "money": stats[5]},
            "dropsCandidate": [{"item": item_ref(item), "quantity": qty} for item, qty in drops if item or qty],
            "rawDrops": [list(pair) for pair in drops],
        })

    layouts = {
        "ENGINE.ARR": {"bytes": 900, "rowBytes": 10, "rows": 90, "format": "<5H",
                        "alignment": "id=716..805 category12 (90/90)", "semantics": "unverified"},
        "CUNIT.ARR": {"bytes": 480, "rowBytes": 16, "rows": 30, "format": "<8H",
                       "alignment": "candidate only; category13 has 40 items, 30 rows", "semantics": "unverified"},
        "CHASSIS.ARR": {"bytes": 21268, "rowBytes": 52, "rows": 409, "format": "<26H",
                         "alignment": "id=1198..1606 category11 (409/409)", "semantics": "unverified"},
        "CARWEPON.ARR": {"bytes": 7040, "rowBytes": 20, "rows": 352, "format": "<10H",
                          "alignment": "id=846..1197 categories14..19 (352/352)", "semantics": "unverified"},
        "NINGEN_BUKI.ARR": {"bytes": 904, "rowBytes": 8, "rows": 113, "format": "<4H",
                             "alignment": "id=542..654 category1 (113/113)", "semantics": "unverified"},
        "NINGEN_BOUGU.ARR": {"bytes": 2590, "rowBytes": 14, "rows": 185, "format": "<7H",
                              "alignment": "id=357..541 categories2..6 (185/185)", "semantics": "unverified"},
        "NINGEN_DOUGU.ARR": {"bytes": 1368, "rowBytes": 8, "rows": 171, "format": "<4H",
                              "alignment": "unverified", "semantics": "unverified"},
        "CARITEM.ARR": {"bytes": 366, "recordBytes": "not established", "alignment": "unverified"},
        "STAFF_LIST.ARR": {"bytes": 9848, "rowBytes": 8, "rows": 1231, "semantics": "not identified as character stats"},
        "POPITEM_DATA.ARR": {"bytes": 1920, "recordBytes": "not established", "semantics": "reward/pop item candidates; unverified"},
        "TAKARA_TAKARABAKO.ARR": {"bytes": 2208, "recordBytes": "not established", "semantics": "treasure/reward candidates; unverified"},
        "TAKARA_TAKARABAKO_IDX.ARR": {"bytes": 1452, "recordBytes": "not established"},
        "FLAG_DEFINE.ARR": {"bytes": 6192, "candidateRowBytes": 6, "candidateRows": 1032, "semantics": "event flags; unverified"},
        "FLAG_INIT.ARR": {"bytes": 640, "semantics": "event flags; unverified"},
        "SLOT_DATA.ARR": {"bytes": 246, "semantics": "unverified"},
    }
    summary = {
        "items": len(items),
        "itemsCompleteName": sum(x["nameComplete"] for x in items),
        "itemsPartialName": sum(x["unknownGlyphs"] > 0 for x in items),
        "itemsEmptyName": sum(not x["name"] for x in items),
        "itemCategoryCounts": {str(k): sum(x["category"] == k for x in items)
                               for k in sorted({x["category"] for x in items})},
        "players": len(player_templates),
        "playersCompleteName": sum(x["nameComplete"] for x in player_templates),
        "vehicles": len(vehicle_templates),
        "vehiclesCompleteName": sum(x["nameComplete"] for x in vehicle_templates),
        "monsters": len(monsters),
        "monstersCompleteName": sum(x["nameComplete"] for x in monsters),
        "glyphs": len(glyph_map),
    }
    result = {
        "schema": "mm3-original-data-research-v1",
        "generatedBy": "tools/research_mm3_original_data.py",
        "warning": "Only layouts explicitly marked verified/candidate below were inferred from the shipped tables. "
                   "Raw glyph IDs are observed; text is a non-authoritative draft reading (see map status). "
                   "Unresolved glyphs remain the literal marker ▢ and must not be presented as decoded names.",
        "nameMapStatus": "draft-unverified",
        "sourceFiles": source_files,
        "glyphMapSha256": sha256(args.glyph_map),
        "summary": summary,
        "layouts": layouts,
        "items": items,
        "playerTemplates": player_templates,
        "vehicleTemplates": vehicle_templates,
        "monsters": monsters,
    }
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(result, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    print(f"wrote {args.out} ({args.out.stat().st_size} bytes)")


if __name__ == "__main__":
    main()
