#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""从 ROM 二进制表 + 原版 Excel 数据表生成肉鸽模式全量物品效果表与战车配件表。

仅使用 Python 标准库：argparse / json / pathlib / struct / zipfile / xml.etree.ElementTree。
"""

import argparse
import json
import struct
import zipfile
import xml.etree.ElementTree as ET
from pathlib import Path


# ---------------------------------------------------------------------------
# 基础小工具
# ---------------------------------------------------------------------------

DASHES = {"-", "－", "—", "–", "/", "／"}
HEADER_NAMES = {"名称", "名字", "物品名", "武器名", "防具名", "道具名", "部件名", "名", "效果", "价格", "售价"}
TAIL_HEADERS = {"特性", "效果", "备注", "特性/效果", "说明", "効果", "特性效果"}


def local_name(tag):
    return tag.rsplit("}", 1)[-1] if "}" in tag else tag


def to_text(value):
    if value is None:
        return ""
    return str(value).strip()


def parse_float(value):
    """从 Excel 单元格文本中取出数字，容忍 *、t、% 等单位符号。"""
    if value is None or isinstance(value, bool):
        return None
    if isinstance(value, (int, float)):
        return float(value)
    s = str(value).strip()
    if not s:
        return None
    for ch in ("*", "＊", ",", "，", " ", "\u3000", "\u00a0", "\t", "\n", "\r",
               "t", "T", "g", "G", "＋", "+", "%", "％"):
        s = s.replace(ch, "")
    conv = []
    for ch in s:
        o = ord(ch)
        if 0xFF10 <= o <= 0xFF19 or o == 0xFF0E:  # 全角数字 / 小数点
            ch = chr(o - 0xFEE0)
        conv.append(ch)
    s = "".join(conv)
    buf = []
    dot = False
    for ch in s:
        if ch.isdigit():
            buf.append(ch)
        elif ch == "." and not dot and buf:
            buf.append(ch)
            dot = True
        elif ch == "-" and not buf and len(buf) == 0:
            buf.append(ch)
        elif buf:
            break
    if not buf or buf in (["-"], ["."], ["-", "."]):
        return None
    try:
        return float("".join(buf))
    except ValueError:
        return None


def parse_int(value, default=0):
    f = parse_float(value)
    if f is None:
        return default
    return int(round(f))


def norm_key(text):
    return "".join(str(text or "").split()).upper()


def has_cjk(text):
    for ch in str(text or ""):
        o = ord(ch)
        if 0x4E00 <= o <= 0x9FFF or 0x3400 <= o <= 0x4DBF or 0xF900 <= o <= 0xFAFF:
            return True
    return False


def is_good_cn_name(text):
    s = to_text(text)
    if not s or not has_cjk(s):
        return False
    if "#" in s or "＃" in s:
        return False
    if "未知" in s or "未确认" in s or "待确认" in s:
        return False
    if s.startswith("部件") or s.startswith("战车部件"):
        return False
    return True


def get_field(obj, key, default=None):
    """大小写不敏感地读取 dict 字段。"""
    if not isinstance(obj, dict):
        return default
    if key in obj and obj[key] is not None:
        return obj[key]
    low = key[0].lower() + key[1:]
    if low in obj and obj[low] is not None:
        return obj[low]
    lowall = key.lower()
    if lowall in obj and obj[lowall] is not None:
        return obj[lowall]
    return default


def load_json(path, default):
    try:
        if Path(path).exists():
            text = Path(path).read_text(encoding="utf-8-sig")
            data = json.loads(text)
            return data if data is not None else default
    except (OSError, ValueError):
        pass
    return default


def write_json(path, data):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def normalize_zip_path(path):
    parts = []
    for seg in str(path).replace("\\", "/").split("/"):
        if not seg or seg == ".":
            continue
        if seg == "..":
            if parts:
                parts.pop()
        else:
            parts.append(seg)
    return "/".join(parts)


# ---------------------------------------------------------------------------
# Excel (.xlsx) 解析
# ---------------------------------------------------------------------------

def column_index(letters):
    n = 0
    for ch in letters.upper():
        if "A" <= ch <= "Z":
            n = n * 26 + (ord(ch) - ord("A") + 1)
    return n


def norm_sheet_name(text):
    out = []
    for ch in str(text or "").strip():
        o = ord(ch)
        if 0xFF01 <= o <= 0xFF5E:
            ch = chr(o - 0xFEE0)
        elif o == 0x3000:
            ch = " "
        out.append(ch)
    return "".join(out).strip().upper().replace(" ", "")


def parse_sheet(xml_bytes, shared_strings):
    """解析一个 worksheet，返回稀疏结构：{行号(1-based): {列号(0-based): 文本}}。"""
    root = ET.fromstring(xml_bytes)
    rows = {}
    last_row = 0
    for row in root.iter():
        if local_name(row.tag) != "row":
            continue
        r_attr = row.attrib.get("r")
        try:
            row_no = int(r_attr) if r_attr else last_row + 1
        except ValueError:
            row_no = last_row + 1
        last_row = row_no
        cells = {}
        cursor = 0
        for c in row:
            if local_name(c.tag) != "c":
                continue
            ref = c.attrib.get("r", "")
            letters = "".join(ch for ch in ref if ch.isalpha())
            col = column_index(letters) - 1 if letters else cursor
            cursor = col + 1
            ctype = c.attrib.get("t", "n")
            value = None
            if ctype == "inlineStr":
                is_el = None
                for child in c:
                    if local_name(child.tag) == "is":
                        is_el = child
                        break
                if is_el is not None:
                    value = "".join((t.text or "") for t in is_el.iter() if local_name(t.tag) == "t")
            else:
                v_el = None
                for child in c:
                    if local_name(child.tag) == "v":
                        v_el = child
                        break
                if v_el is not None:
                    raw = v_el.text or ""
                    if ctype == "s":
                        try:
                            value = shared_strings[int(raw)]
                        except (ValueError, IndexError):
                            value = ""
                    elif ctype == "b":
                        value = "TRUE" if raw == "1" else "FALSE"
                    else:
                        value = raw
            if value is not None:
                cells[col] = value
        if cells:
            rows[row_no] = cells
    return rows


def load_excel(path):
    """读取 xlsx 中所有工作表，返回 {规范化表名: 稀疏行 dict}。"""
    path = Path(path)
    if not path.exists():
        return {}
    try:
        with zipfile.ZipFile(str(path)) as z:
            names = z.namelist()
            names_set = set(names)

            def read_member(member):
                if member in names_set:
                    return z.read(member)
                low = member.lower()
                for n in names:
                    if n.lower() == low:
                        return z.read(n)
                return None

            shared = []
            raw_shared = read_member("xl/sharedStrings.xml")
            if raw_shared is not None:
                root = ET.fromstring(raw_shared)
                for si in list(root):
                    if local_name(si.tag) != "si":
                        continue
                    pieces = [t.text or "" for t in si.iter() if local_name(t.tag) == "t"]
                    shared.append("".join(pieces))

            raw_wb = read_member("xl/workbook.xml")
            raw_rels = read_member("xl/_rels/workbook.xml.rels")
            if raw_wb is None or raw_rels is None:
                return {}
            wb = ET.fromstring(raw_wb)
            rels_root = ET.fromstring(raw_rels)
            rel_map = {}
            for rel in rels_root.iter():
                if local_name(rel.tag) != "Relationship":
                    continue
                rid = rel.attrib.get("Id")
                target = rel.attrib.get("Target")
                if rid and target:
                    rel_map[rid] = target

            sheets = {}
            for node in wb.iter():
                if local_name(node.tag) != "sheet":
                    continue
                sheet_name = node.attrib.get("name", "")
                rid = ""
                for k, v in node.attrib.items():
                    if k == "r:id" or k.endswith("}id"):
                        rid = v
                        break
                target = rel_map.get(rid)
                if not target:
                    continue
                if target.startswith("/"):
                    full = normalize_zip_path(target.lstrip("/"))
                elif target.replace("\\", "/").startswith("xl/"):
                    full = normalize_zip_path(target)
                else:
                    full = normalize_zip_path("xl/" + target)
                raw_sheet = read_member(full)
                if raw_sheet is None:
                    base = full.rsplit("/", 1)[-1].lower()
                    for n in names:
                        if n.rsplit("/", 1)[-1].lower() == base:
                            raw_sheet = z.read(n)
                            break
                if raw_sheet is None:
                    continue
                sheets[norm_sheet_name(sheet_name)] = parse_sheet(raw_sheet, shared)
            return sheets
    except (zipfile.BadZipFile, KeyError, ET.ParseError, OSError, ValueError):
        return {}


def get_sheet(sheets, name):
    key = norm_sheet_name(name)
    if key in sheets:
        return sheets[key]
    if name == "S-E":
        for alt in ("SE", "S－E", "S—E"):
            k = norm_sheet_name(alt)
            if k in sheets:
                return sheets[k]
    return {}


def iter_rows(sheet):
    if not sheet:
        return []
    return [(r, sheet[r]) for r in sorted(sheet.keys())]


def cell_text(cells, col):
    if not cells:
        return ""
    return to_text(cells.get(col))


def looks_like_header(name):
    n = to_text(name)
    return (not n) or n in HEADER_NAMES or "名称" == n or "名字" == n


def collect_classes(cells, first_col, last_col):
    values = []
    for col in range(first_col, last_col + 1):
        t = cell_text(cells, col)
        if not t or t in DASHES:
            continue
        values.append(t)
    return values


def tail_effect(cells, start_col):
    if not cells:
        return ""
    values = []
    last_col = max(cells.keys())
    for col in range(start_col, last_col + 1):
        t = cell_text(cells, col)
        if not t or t in DASHES or t in TAIL_HEADERS:
            continue
        if t not in values:
            values.append(t)
    return " · ".join(values)


# ---------------------------------------------------------------------------
# Excel 各表 -> 中间行结构
# ---------------------------------------------------------------------------

def parse_human_weapons(sheet):
    rows = []
    for _, cells in iter_rows(sheet):
        name = cell_text(cells, 1)
        if looks_like_header(name):
            continue
        price_f = parse_float(cell_text(cells, 2))
        atk_f = parse_float(cell_text(cells, 3))
        if price_f is None and atk_f is None:
            continue
        price = int(round(price_f)) if price_f is not None else 0
        atk = int(round(atk_f)) if atk_f is not None else 0
        rng = cell_text(cells, 4)
        attr = cell_text(cells, 5)
        classes = collect_classes(cells, 6, 13)
        stats_bits = ["攻 %d" % atk]
        summary_bits = ["攻 %d" % atk]
        if rng:
            stats_bits.append("范围 %s" % rng)
            summary_bits.append("范围 %s" % rng)
        if attr:
            stats_bits.append("属性 %s" % attr)
            summary_bits.append("属性 %s" % attr)
        if classes:
            summary_bits.append("职业 " + "/".join(classes))
        rows.append({
            "cat": 1, "name": name, "price": price, "atk": atk, "def": 0,
            "range": rng, "attribute": attr, "classes": classes,
            "stats": " · ".join(stats_bits), "summary": " · ".join(summary_bits),
            "effect": " · ".join(summary_bits),
        })
    return rows


def armor_cat_from_title(text):
    t = to_text(text)
    if "头" in t:
        return 2
    if "身" in t:
        return 3
    if "足" in t:
        return 4
    if "手" in t:
        return 5
    if "饰" in t:
        return 6
    return 0


def parse_human_armors(sheet):
    rows = []
    current_cat = 0
    for _, cells in iter_rows(sheet):
        title = cell_text(cells, 0)
        if title:
            c = armor_cat_from_title(title)
            if c:
                current_cat = c
        name = cell_text(cells, 2)
        if looks_like_header(name):
            continue
        price_f = parse_float(cell_text(cells, 3))
        def_f = parse_float(cell_text(cells, 4))
        atk_f = parse_float(cell_text(cells, 5))
        if price_f is None and def_f is None and atk_f is None:
            continue
        if current_cat not in (2, 3, 4, 5, 6):
            continue
        price = int(round(price_f)) if price_f is not None else 0
        defense = int(round(def_f)) if def_f is not None else 0
        atk = int(round(atk_f)) if atk_f is not None else 0
        spd = parse_int(cell_text(cells, 6), 0)
        man = parse_int(cell_text(cells, 7), 0)
        resist = cell_text(cells, 8)
        classes = collect_classes(cells, 9, 16)
        bits = ["防 %d" % defense]
        if atk:
            bits.append("攻 %d" % atk)
        if spd:
            bits.append("速 %d" % spd)
        if man:
            bits.append("气概 %d" % man)
        if resist and resist not in DASHES:
            bits.append("耐性 %s" % resist)
        if classes:
            bits.append("职业 " + "/".join(classes))
        summary = " · ".join(bits)
        rows.append({
            "cat": current_cat, "name": name, "price": price, "atk": atk, "def": defense,
            "spd": spd, "man": man, "resist": resist, "classes": classes,
            "stats": " · ".join(bits[:5] if len(bits) >= 5 else bits),
            "summary": summary, "effect": summary,
        })
    return rows


def parse_consumables(sheet):
    rows = []
    for _, cells in iter_rows(sheet):
        name = cell_text(cells, 3)
        if looks_like_header(name):
            continue
        price_f = parse_float(cell_text(cells, 4))
        effect = cell_text(cells, 5)
        if price_f is None and not effect:
            continue
        price = int(round(price_f)) if price_f is not None else 0
        rows.append({
            "name": name, "price": price, "effect": effect, "summary": effect,
        })
    return rows


def parse_vehicle_weapon_sheet(sheet, cat):
    rows = []
    for _, cells in iter_rows(sheet):
        name = cell_text(cells, 1)
        if looks_like_header(name):
            continue
        star = cell_text(cells, 2)
        if star and star not in DASHES:
            continue
        price_f = parse_float(cell_text(cells, 3))
        atk_f = parse_float(cell_text(cells, 4))
        if price_f is None and atk_f is None:
            continue
        defense_f = parse_float(cell_text(cells, 6))
        weight_f = parse_float(cell_text(cells, 8))
        ammo_text = cell_text(cells, 10)
        if "∞" in ammo_text or "inf" in ammo_text.lower():
            max_ammo = 0
        else:
            max_ammo = parse_int(ammo_text, 0)
        rows.append({
            "cat": cat, "name": name,
            "price": int(round(price_f)) if price_f is not None else 0,
            "atk": int(round(atk_f)) if atk_f is not None else 0,
            "def": int(round(defense_f)) if defense_f is not None else 0,
            "weight": int(round(weight_f * 100)) if weight_f is not None else 0,
            "maxAmmo": max_ammo, "effect": "",
        })
    return rows


def parse_cunit_sheet(sheet):
    rows = []
    for _, cells in iter_rows(sheet):
        name = cell_text(cells, 1)
        if looks_like_header(name):
            continue
        star = cell_text(cells, 2)
        if star and star not in DASHES:
            continue
        price_f = parse_float(cell_text(cells, 3))
        hit_f = parse_float(cell_text(cells, 4))
        if price_f is None and hit_f is None:
            continue
        eva_f = parse_float(cell_text(cells, 6))
        def_f = parse_float(cell_text(cells, 8))
        weight_f = parse_float(cell_text(cells, 10))
        rows.append({
            "cat": 13, "name": name,
            "price": int(round(price_f)) if price_f is not None else 0,
            "atk": int(round(hit_f)) if hit_f is not None else 0,
            "def": int(round(def_f)) if def_f is not None else 0,
            "maxAmmo": int(round(eva_f)) if eva_f is not None else 0,
            "weight": int(round(weight_f * 100)) if weight_f is not None else 0,
            "effect": "",
        })
    return rows


def parse_engine_sheet(sheet):
    rows = []
    for _, cells in iter_rows(sheet):
        name = cell_text(cells, 1)
        if looks_like_header(name):
            continue
        star = cell_text(cells, 2)
        if star and star not in DASHES:
            continue
        price_f = parse_float(cell_text(cells, 3))
        load_f = parse_float(cell_text(cells, 4))
        if price_f is None and load_f is None:
            continue
        def_f = parse_float(cell_text(cells, 5))
        weight_f = parse_float(cell_text(cells, 7))
        rows.append({
            "cat": 12, "name": name,
            "price": int(round(price_f)) if price_f is not None else 0,
            "atk": int(round(load_f)) if load_f is not None else 0,
            "def": int(round(def_f)) if def_f is not None else 0,
            "weight": int(round(weight_f * 100)) if weight_f is not None else 0,
            "maxAmmo": 0, "effect": "",
        })
    return rows


# ---------------------------------------------------------------------------
# 匹配 / 排序 / 分位数 Tier
# ---------------------------------------------------------------------------

def build_name_index(rows):
    idx = {}
    for r in rows:
        key = norm_key(r.get("name"))
        if key:
            idx.setdefault(key, []).append(r)
    return idx


def lookup_name(index, name, cat=None):
    arr = index.get(norm_key(name))
    if not arr:
        return None
    if cat is not None:
        filtered = [r for r in arr if r.get("cat") == cat]
        if filtered:
            arr = filtered
        elif len(arr) > 1:
            return None
    return arr[0]


def pick_unique_row(arr):
    if not arr:
        return None
    names = {norm_key(r.get("name")) for r in arr}
    if len(names) == 1:
        return arr[0]
    return None


def unique_name_from_nameset(mapping, key):
    names = mapping.get(key)
    if not names or len(names) != 1:
        return ""
    return next(iter(names))


def apply_tiers(pairs):
    """pairs: [(group, obj, value)]；按同组数值分位数写入 obj['tier'] (1..5)。"""
    groups = {}
    for group, obj, value in pairs:
        groups.setdefault(group, []).append((obj, value))
    for items in groups.values():
        values = sorted(v for _, v in items)
        n = len(values)
        if n == 0:
            continue
        cuts = [values[min(n - 1, int((n - 1) * p))] for p in (0.2, 0.4, 0.6, 0.8)]
        for obj, value in items:
            tier = 1 + sum(1 for cut in cuts if value > cut)
            obj["tier"] = max(1, min(5, tier))


def tier_distribution(objs):
    counts = {1: 0, 2: 0, 3: 0, 4: 0, 5: 0}
    for o in objs:
        t = parse_int(o.get("tier"), 0)
        if 1 <= t <= 5:
            counts[t] += 1
    return " ".join("T%d=%d" % (i, counts[i]) for i in range(1, 6))


# ---------------------------------------------------------------------------
# ROM 二进制表
# ---------------------------------------------------------------------------

def find_rom_file(rom_dir, filename):
    rom_dir = Path(rom_dir)
    if not rom_dir.exists():
        return None
    direct = rom_dir / filename
    if direct.exists():
        return direct
    low = filename.lower()
    try:
        for p in rom_dir.iterdir():
            if p.is_file() and p.name.lower() == low:
                return p
        for p in rom_dir.rglob("*"):
            if p.is_file() and p.name.lower() == low:
                return p
    except OSError:
        return None
    return None


def read_rom(rom_dir, filename):
    p = find_rom_file(rom_dir, filename)
    if p is None:
        return None
    try:
        return p.read_bytes()
    except OSError:
        return None


MASK_CLASSES = (
    (0x0001, "主角"),
    (0x0002, "猎人"),
    (0x0004, "机械师"),
    (0x0008, "战士"),
    (0x0010, "护士"),
    (0x0020, "摔跤手"),
    (0x0040, "艺术家"),
)


def decode_class_mask(mask):
    mask = int(mask)
    classes = [label for bit, label in MASK_CLASSES if mask & bit]
    is_dog = (mask & 0x8000) != 0 and (mask & 0x7FFF) == 0
    if mask & 0x8000:
        classes.append("随行犬")
    return classes, is_dog


# ---------------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------------

def main():
    default_excel = (
        r"C:\Users\WETALWAX\Documents\MMProject\MetalMaxRoguelike"
        r"\Doc\原版数据表格\重装机兵3\重装机兵3数据.xlsx"
    )
    parser = argparse.ArgumentParser(description="生成肉鸽模式全量物品效果表与战车配件表")
    parser.add_argument("--rom-tables", default="build/rom_tables")
    parser.add_argument("--catalog", default="src/host/Roguelike/roguelike_catalog.json")
    parser.add_argument("--existing-effects", default="src/host/Roguelike/roguelike_item_effects.json")
    parser.add_argument("--existing-vparts", default="src/host/Roguelike/roguelike_vehicle_parts.json")
    parser.add_argument("--excel", default=default_excel)
    parser.add_argument("--out-dir", default="src/host/Roguelike")
    args = parser.parse_args()

    rom_dir = Path(args.rom_tables)
    catalog_path = Path(args.catalog)
    existing_effects_path = Path(args.existing_effects)
    existing_vparts_path = Path(args.existing_vparts)
    out_dir = Path(args.out_dir)

    catalog = load_json(catalog_path, {})
    if isinstance(catalog, dict):
        items = catalog.get("Items")
        if items is None:
            items = catalog.get("items")
    else:
        items = None
    if not isinstance(items, list):
        items = []

    def catalog_item(pid):
        if 0 <= pid < len(items) and isinstance(items[pid], dict):
            return items[pid]
        return None

    def catalog_cat(pid):
        ci = catalog_item(pid)
        return parse_int(get_field(ci, "Cat"), 0) if ci else 0

    def catalog_price(pid):
        ci = catalog_item(pid)
        return parse_int(get_field(ci, "Price"), 0) if ci else 0

    def catalog_name(pid):
        ci = catalog_item(pid)
        return to_text(get_field(ci, "Name")) if ci else ""

    # ---------------- Excel ----------------
    sheets = load_excel(Path(args.excel))
    human_weapon_rows = parse_human_weapons(get_sheet(sheets, "人类武器"))
    human_armor_rows = parse_human_armors(get_sheet(sheets, "人类防具"))
    consumable_rows = parse_consumables(get_sheet(sheets, "道具"))
    part_weapon_rows = []
    part_weapon_rows += parse_vehicle_weapon_sheet(get_sheet(sheets, "主炮"), 14)
    part_weapon_rows += parse_vehicle_weapon_sheet(get_sheet(sheets, "副炮"), 15)
    part_weapon_rows += parse_vehicle_weapon_sheet(get_sheet(sheets, "S-E"), 16)
    part_cunit_rows = parse_cunit_sheet(get_sheet(sheets, "C装置"))
    part_engine_rows = parse_engine_sheet(get_sheet(sheets, "引擎"))
    part_excel_rows = part_weapon_rows + part_cunit_rows + part_engine_rows

    # ---------------- 旧 item effects ----------------
    existing_effects = load_json(existing_effects_path, {})
    if not isinstance(existing_effects, dict):
        existing_effects = {}

    def make_effect():
        return {
            "tier": 0, "name": "", "summary": "", "stats": "",
            "effect": "", "classes": [], "atk": 0, "def": 0, "isDog": False,
        }

    effects = {}
    for k, v in existing_effects.items():
        if not isinstance(v, dict):
            continue
        e = dict(v)
        e["summary"] = to_text(e.get("summary", e.get("Summary", "")))
        e["stats"] = to_text(e.get("stats", e.get("Stats", "")))
        e["effect"] = to_text(e.get("effect", e.get("Effect", "")))
        cls = e.get("classes", e.get("Classes", []))
        e["classes"] = [to_text(x) for x in cls] if isinstance(cls, list) else []
        e["atk"] = parse_int(e.get("atk", e.get("Atk", 0)), 0)
        e["def"] = parse_int(e.get("def", e.get("Def", 0)), 0)
        dog = e.get("isDog", e.get("IsDog", False))
        e["isDog"] = bool(dog)
        e["tier"] = parse_int(e.get("tier", e.get("Tier", 0)), 0)
        e["name"] = to_text(e.get("name", e.get("Name", "")))
        for old_key in ("Tier", "Name", "Summary", "Stats", "Effect", "Classes", "Atk", "Def", "IsDog"):
            if old_key in e:
                del e[old_key]
        effects[str(k)] = e

    def ensure_effect(pid):
        key = str(pid)
        e = effects.get(key)
        if e is None:
            e = make_effect()
            effects[key] = e
        return e

    # ---------------- ROM 人类装备 ----------------
    rom_weapons = {}
    buf = read_rom(rom_dir, "NINGEN_BUKI.ARR")
    if buf:
        count = min(113, len(buf) // 8)
        for i in range(count):
            u = struct.unpack_from("<HHBBH", buf, i * 8)
            rom_weapons[542 + i] = {"mask": int(u[0]), "atk": int(u[1])}

    rom_armors = {}
    buf = read_rom(rom_dir, "NINGEN_BOUGU.ARR")
    if buf:
        count = min(185, len(buf) // 14)
        for i in range(count):
            u = struct.unpack_from("<HbBbb", buf, i * 14)
            rom_armors[357 + i] = {
                "mask": int(u[0]), "atk": int(u[1]), "def": int(u[2]),
                "spd": int(u[3]), "man": int(u[4]),
            }

    # ---------------- 人类装备 Excel 索引 ----------------
    human_weapon_name_idx = build_name_index(human_weapon_rows)
    human_armor_name_idx = build_name_index(human_armor_rows)
    human_weapon_key_idx = {}
    for r in human_weapon_rows:
        human_weapon_key_idx.setdefault((r["cat"], r["price"], r["atk"]), []).append(r)
    human_armor_key_idx = {}
    for r in human_armor_rows:
        human_armor_key_idx.setdefault((r["cat"], r["price"], r["def"]), []).append(r)

    consumable_name_idx = build_name_index(consumable_rows)
    consumable_price_idx = {}
    for r in consumable_rows:
        if r["price"] > 0:
            consumable_price_idx.setdefault(r["price"], []).append(r)

    def apply_item_row(e, row):
        if row is None:
            return
        rname = to_text(row.get("name"))
        if rname and not to_text(e.get("name")):
            e["name"] = rname
        if not to_text(e.get("stats")) and row.get("stats"):
            e["stats"] = to_text(row.get("stats"))
        if not to_text(e.get("classes")) and isinstance(row.get("classes"), list) and row["classes"]:
            e["classes"] = list(row["classes"])
        if not to_text(e.get("effect")) and row.get("effect"):
            e["effect"] = to_text(row.get("effect"))
        if not to_text(e.get("summary")) and row.get("summary"):
            e["summary"] = to_text(row.get("summary"))
        if not to_text(e.get("effect")) and to_text(e.get("summary")):
            e["effect"] = to_text(e.get("summary"))
        if not to_text(e.get("summary")) and to_text(e.get("effect")):
            e["summary"] = to_text(e.get("effect"))

    updated_item_ids = set()

    for pid in range(357, 655):
        ci = catalog_item(pid)
        cat = catalog_cat(pid)
        if pid >= 542:
            if cat != 1:
                cat = 1
            rom = rom_weapons.get(pid)
        else:
            if cat not in (2, 3, 4, 5, 6):
                cat = cat if cat in (2, 3, 4, 5, 6) else 0
            rom = rom_armors.get(pid)
        e = ensure_effect(pid)
        updated_item_ids.add(pid)

        if rom is not None:
            if pid >= 542:
                e["atk"] = int(rom["atk"])
            else:
                e["atk"] = int(rom["atk"])
                e["def"] = int(rom["def"])
                e["spd"] = int(rom["spd"])
                e["man"] = int(rom["man"])
            classes, is_dog = decode_class_mask(rom.get("mask", 0))
            if classes:
                e["classes"] = classes
            e["isDog"] = is_dog

        cname = catalog_name(pid)
        if not to_text(e.get("name")) and cname:
            e["name"] = cname

        price = catalog_price(pid)
        atk = parse_int(e.get("atk"), 0)
        defense = parse_int(e.get("def"), 0)

        if pid >= 542:
            row = None
            if to_text(e.get("name")):
                row = lookup_name(human_weapon_name_idx, e.get("name"), 1)
            if row is None and price > 0:
                row = pick_unique_row(human_weapon_key_idx.get((1, price, atk)))
            apply_item_row(e, row)
        else:
            row = None
            if to_text(e.get("name")) and cat in (2, 3, 4, 5, 6):
                row = lookup_name(human_armor_name_idx, e.get("name"), cat)
            if row is None and price > 0 and cat in (2, 3, 4, 5, 6):
                row = pick_unique_row(human_armor_key_idx.get((cat, price, defense)))
            apply_item_row(e, row)

        if not to_text(e.get("name")) and cname:
            e["name"] = cname

    # ---------------- 消耗品 (cat 8/9) ----------------
    consumable_ids = []
    for pid in range(len(items)):
        if catalog_cat(pid) in (8, 9):
            consumable_ids.append(pid)

    for pid in consumable_ids:
        e = ensure_effect(pid)
        updated_item_ids.add(pid)
        cname = catalog_name(pid)
        if not to_text(e.get("name")) and cname:
            e["name"] = cname
        price = catalog_price(pid)

        row = None
        if to_text(e.get("name")):
            row = lookup_name(consumable_name_idx, e.get("name"))
        if row is None and price > 0:
            row = pick_unique_row(consumable_price_idx.get(price))
        apply_item_row(e, row)

        if not to_text(e.get("name")) and cname:
            e["name"] = cname
        if not to_text(e.get("effect")) and to_text(e.get("summary")):
            e["effect"] = to_text(e.get("summary"))
        if not to_text(e.get("summary")) and to_text(e.get("effect")):
            e["summary"] = to_text(e.get("effect"))

    # ---------------- item effects Tier ----------------
    item_tier_pairs = []
    for pid in sorted(updated_item_ids):
        e = effects[str(pid)]
        cat = catalog_cat(pid)
        if cat == 0:
            cat = 1 if pid >= 542 else (2 if pid < 542 else 0)
        core = parse_int(e.get("atk"), 0) + parse_int(e.get("def"), 0)
        item_tier_pairs.append((cat, e, core))
    apply_tiers(item_tier_pairs)

    def id_sort_key(k):
        try:
            return int(k)
        except (TypeError, ValueError):
            return 10 ** 9

    ordered_effects = {k: effects[k] for k in sorted(effects.keys(), key=id_sort_key)}
    effects_out_path = out_dir / "roguelike_item_effects.json"
    write_json(effects_out_path, ordered_effects)

    equip_total = 298
    equip_named = sum(1 for i in range(357, 655) if to_text(ordered_effects.get(str(i), {}).get("name")))
    equip_summary = sum(1 for i in range(357, 655)
                        if to_text(ordered_effects.get(str(i), {}).get("summary"))
                        or to_text(ordered_effects.get(str(i), {}).get("effect")))
    cons_total = len(consumable_ids)
    cons_named = sum(1 for i in consumable_ids if to_text(ordered_effects.get(str(i), {}).get("name")))
    cons_summary = sum(1 for i in consumable_ids
                       if to_text(ordered_effects.get(str(i), {}).get("summary"))
                       or to_text(ordered_effects.get(str(i), {}).get("effect")))
    print("[item_effects] 输出 %d 条 -> %s" % (len(ordered_effects), effects_out_path))
    print("[item_effects] 人类装备 357..654：名称覆盖 %d/%d，摘要/效果覆盖 %d/%d"
          % (equip_named, equip_total, equip_summary, equip_total))
    print("[item_effects] 消耗品 cat 8/9：名称覆盖 %d/%d，摘要/效果覆盖 %d/%d"
          % (cons_named, cons_total, cons_summary, cons_total))
    print("[item_effects] Tier 分布（本次补齐集合）：%s"
          % tier_distribution([ordered_effects[str(i)] for i in sorted(updated_item_ids)]))

    # ---------------- 旧 vehicle parts ----------------
    existing_vparts_doc = load_json(existing_vparts_path, {})
    if not isinstance(existing_vparts_doc, dict):
        existing_vparts_doc = {}
    chassis_holes = existing_vparts_doc.get("chassisHoles")
    if chassis_holes is None:
        chassis_holes = existing_vparts_doc.get("ChassisHoles", {})
    if not isinstance(chassis_holes, dict):
        chassis_holes = {}
    existing_parts_raw = existing_vparts_doc.get("parts")
    if existing_parts_raw is None:
        existing_parts_raw = existing_vparts_doc.get("Parts", [])
    if not isinstance(existing_parts_raw, list):
        existing_parts_raw = []

    def canon_part(raw, fallback_id=0):
        if not isinstance(raw, dict):
            raw = {}
        return {
            "id": parse_int(get_field(raw, "Id"), fallback_id),
            "cat": parse_int(get_field(raw, "Cat"), 0),
            "name": to_text(get_field(raw, "Name")),
            "price": parse_int(get_field(raw, "Price"), 0),
            "atk": parse_int(get_field(raw, "Atk"), 0),
            "def": parse_int(get_field(raw, "Def"), 0),
            "maxAmmo": parse_int(get_field(raw, "MaxAmmo"), 0),
            "weight": parse_int(get_field(raw, "Weight"), 0),
            "tier": parse_int(get_field(raw, "Tier"), 0),
            "effect": to_text(get_field(raw, "Effect")),
        }

    existing_by_id = {}
    for raw in existing_parts_raw:
        if not isinstance(raw, dict):
            continue
        p = canon_part(raw)
        if p["id"] > 0:
            existing_by_id[p["id"]] = p

    parts = {}
    for pid, p in existing_by_id.items():
        if is_good_cn_name(p.get("name")):
            parts[pid] = p
    if 659 in existing_by_id:
        parts[659] = existing_by_id[659]

    # ---------------- cat 20（装甲片 / 修理道具） ----------------
    for pid in range(len(items)):
        if catalog_cat(pid) != 20:
            continue
        cname = catalog_name(pid)
        if not is_good_cn_name(cname):
            continue
        base = parts.get(pid)
        if base is None:
            base = existing_by_id.get(pid)
        if base is None:
            base = canon_part({}, pid)
            base["cat"] = 20
        base["id"] = pid
        base["cat"] = 20
        if not is_good_cn_name(base.get("name")):
            base["name"] = cname
        if base.get("price", 0) == 0:
            base["price"] = catalog_price(pid)
        if not base.get("effect"):
            eff = effects.get(str(pid), {})
            base["effect"] = to_text(eff.get("effect")) or to_text(eff.get("summary"))
        parts[pid] = base

    # ---------------- ROM ENGINE / CUNIT / CARWEPON ----------------
    buf = read_rom(rom_dir, "ENGINE.ARR")
    if buf:
        count = min(90, len(buf) // 10)
        for i in range(count):
            pid = 716 + i
            u = struct.unpack_from("<5H", buf, i * 10)
            base = parts.get(pid)
            if base is None:
                base = existing_by_id.get(pid)
            if base is None:
                base = canon_part({}, pid)
            base["id"] = pid
            base["cat"] = 12
            base["weight"] = int(u[1])
            base["def"] = int(u[2] & 0xFF)
            base["atk"] = int(u[3])
            base["maxAmmo"] = parse_int(base.get("maxAmmo"), 0)
            if base.get("price", 0) == 0:
                base["price"] = catalog_price(pid)
            parts[pid] = base

    buf = read_rom(rom_dir, "CUNIT.ARR")
    if buf:
        count = min(40, len(buf) // 12)
        for i in range(count):
            pid = 806 + i
            u = struct.unpack_from("<HHBBBBBBH", buf, i * 12)
            base = parts.get(pid)
            if base is None:
                base = existing_by_id.get(pid)
            if base is None:
                base = canon_part({}, pid)
            base["id"] = pid
            base["cat"] = 13
            base["weight"] = int(u[1])
            base["def"] = int(u[2])
            base["atk"] = int(u[4])
            base["maxAmmo"] = int(u[5])
            if base.get("price", 0) == 0:
                base["price"] = catalog_price(pid)
            parts[pid] = base

    weapon_stats_idx = {}
    for r in part_weapon_rows:
        weapon_stats_idx.setdefault((r["atk"], r["def"], r["weight"]), []).append(r)

    buf = read_rom(rom_dir, "CARWEPON.ARR")
    if buf:
        count = min(352, len(buf) // 20)
        for i in range(count):
            pid = 846 + i
            u = struct.unpack_from("<10H", buf, i * 20)
            atk = int(u[3])
            if atk <= 0:
                continue
            c = catalog_cat(pid)
            if c not in (14, 15, 16):
                continue
            cat = c
            weight = int(u[1])
            defense = int(u[2] & 0xFF)
            existing_p = existing_by_id.get(pid)
            base = parts.get(pid)
            if base is None:
                base = existing_by_id.get(pid)
            if base is None:
                base = canon_part({}, pid)
            base["id"] = pid
            base["cat"] = cat
            base["weight"] = weight
            base["def"] = defense
            base["atk"] = atk
            base["maxAmmo"] = int((u[6] >> 8) & 0xFF)
            if base.get("price", 0) == 0:
                base["price"] = catalog_price(pid)
            parts[pid] = base

    # ---------------- 战车配件 Excel 匹配 ----------------
    part_name_idx = {}
    part_stats_idx = {}
    part_price_idx = {}
    for r in part_excel_rows:
        if not is_good_cn_name(r.get("name")):
            continue
        part_name_idx.setdefault(norm_key(r["name"]), []).append(r)
        part_stats_idx.setdefault((r["cat"], r["atk"], r["def"], r["weight"]), set()).add(r["name"])
        if r.get("price", 0) > 0:
            part_price_idx.setdefault((r["cat"], r["price"], r["atk"]), set()).add(r["name"])

    matched_excel_parts = 0
    for pid, p in list(parts.items()):
        cat = parse_int(p.get("cat"), 0)
        if not is_good_cn_name(p.get("name")):
            cname = catalog_name(pid)
            if is_good_cn_name(cname):
                p["name"] = cname

        row = None
        if is_good_cn_name(p.get("name")):
            row = lookup_name(part_name_idx, p.get("name"), cat)

        if row is None:
            name_from_stat = unique_name_from_nameset(
                part_stats_idx, (cat, p.get("atk", 0), p.get("def", 0), p.get("weight", 0)))
            name_from_price = ""
            if p.get("price", 0) > 0:
                name_from_price = unique_name_from_nameset(
                    part_price_idx, (cat, p.get("price", 0), p.get("atk", 0)))
            candidate_name = name_from_stat or name_from_price
            if candidate_name:
                if not is_good_cn_name(p.get("name")):
                    p["name"] = candidate_name
                if norm_key(candidate_name) == norm_key(p.get("name")):
                    row = lookup_name(part_name_idx, candidate_name, cat)

        if row is not None:
            matched_excel_parts += 1
            if p.get("price", 0) == 0 and row.get("price", 0) > 0:
                p["price"] = int(row["price"])
            reffect = to_text(row.get("effect"))
            if reffect:
                old = to_text(p.get("effect"))
                if not old:
                    p["effect"] = reffect
                elif reffect not in old:
                    p["effect"] = old + " · " + reffect

    final_parts = []
    for pid, p in parts.items():
        if not is_good_cn_name(p.get("name")):
            continue
        if p.get("cat") == 20:
            nm20 = to_text(p.get("name"))
            if parse_int(p.get("atk"), 0) <= 0 and not any(k in nm20 for k in ("装甲片", "修理", "烟幕", "维修", "消火")):
                continue
            if not to_text(p.get("effect")):
                eff = effects.get(str(pid), {})
                p["effect"] = to_text(eff.get("effect")) or to_text(eff.get("summary"))
        p["name"] = to_text(p.get("name"))
        p["effect"] = to_text(p.get("effect"))
        final_parts.append(p)

    def part_core(p):
        cat = parse_int(p.get("cat"), 0)
        atk_v = parse_int(p.get("atk"), 0)
        def_v = parse_int(p.get("def"), 0)
        if cat == 12:
            return atk_v
        if cat == 13:
            return atk_v + parse_int(p.get("maxAmmo"), 0) + def_v // 10
        if cat in (14, 15, 16):
            return atk_v
        if cat == 20:
            return atk_v if atk_v > 0 else parse_int(p.get("price"), 0)
        return atk_v + def_v

    part_tier_pairs = [(parse_int(p.get("cat"), 0), p, part_core(p)) for p in final_parts]
    apply_tiers(part_tier_pairs)
    final_parts.sort(key=lambda x: (parse_int(x.get("cat"), 0), parse_int(x.get("id"), 0)))

    vparts_doc = {}
    for k, v in existing_vparts_doc.items():
        if norm_key(k) in ("CHASSISHOLES", "PARTS"):
            continue
        vparts_doc[k] = v
    vparts_doc["chassisHoles"] = chassis_holes
    vparts_doc["parts"] = final_parts

    vparts_out_path = out_dir / "roguelike_vehicle_parts.json"
    write_json(vparts_out_path, vparts_doc)

    per_cat = {}
    for p in final_parts:
        c = parse_int(p.get("cat"), 0)
        per_cat[c] = per_cat.get(c, 0) + 1
    cat_summary = " ".join("cat%d=%d" % (c, per_cat[c]) for c in sorted(per_cat))
    print("[vehicle_parts] 输出 %d 条 -> %s" % (len(final_parts), vparts_out_path))
    print("[vehicle_parts] 名称覆盖 %d/%d；Excel 匹配 %d 条；分类：%s"
          % (sum(1 for p in final_parts if to_text(p.get("name"))), len(final_parts),
             matched_excel_parts, cat_summary))
    print("[vehicle_parts] Tier 分布：%s" % tier_distribution(final_parts))


if __name__ == "__main__":
    main()
