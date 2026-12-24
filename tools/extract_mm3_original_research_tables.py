#!/usr/bin/env python3
"""Extract the read-only original tables used by the roguelike data research.

The NDS archive reader comes from the already-installed MM3 modkit guide vendor.
No files in the game installation are modified.  Output is written to a new or
explicitly-overwritten research directory; the game's build/rom_tables copy is
kept separate from source control.
"""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import sys


DEFAULT_MODKIT = Path(r"C:\Games\MM3\mm3-modkit")
DEFAULT_ROM = Path(__file__).resolve().parents[1] / "build" / "rogue_verify" / "data" / "mm3.nds"

# xls/data/pack_data.pak members consumed by data research.  Other members
# (maps, text/blob assets without tables) are deliberately not mirrored here.
TABLES = (
    "PLAYER_INITDATA.ARR", "PLAYER_INITDATA.NAM",
    "CARINIT_INITDATA.ARR", "CARINIT_INITDATA.NAM",
    "ITEMLIST.ARR", "ITEMLIST.NAM",
    "ENE_MONSTER.ARR", "ENE_MONSTER.NAM",
    "ENGINE.ARR", "CUNIT.ARR", "CHASSIS.ARR", "CARWEPON.ARR", "CARITEM.ARR",
    "NINGEN_BUKI.ARR", "NINGEN_BOUGU.ARR", "NINGEN_DOUGU.ARR",
    "POPITEM_DATA.ARR", "TAKARA_TAKARABAKO.ARR", "TAKARA_TAKARABAKO_IDX.ARR",
    "HORIDASI_DATA.ARR", "HORIDASI_DATA_IDX.ARR",
    "FLAG_DEFINE.ARR", "FLAG_INIT.ARR", "SLOT_DATA.ARR",
    "MAP_INFO.ARR", "MAP_INFOA.NAM", "MAP_INFOW.NAM",
    "SHOP_RENTALMENU.ARR", "SHOP_RENTALMENU.NAM",
    "SHOP_SAKABADATA.ARR", "SHOP_SAKABAJOUHOU.ARR", "SHOP_SAKABAJOUHOU.NAM",
    "SHOP_SAKABAURERU.ARR", "WANTED_DATA.NAM", "WANTED_INFO.NAM",
    "SYSWORD_JOBNAME.NAM", "SYSWORD_SUBCLASSNAME.NAM",
    "SYSWORD_SUBABILITYNAME.NAM", "SYSWORD_KOUKANDO.NAM", "SYSWORD_TOORINA.NAM",
)


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--rom", type=Path, default=DEFAULT_ROM)
    ap.add_argument("--modkit", type=Path, default=DEFAULT_MODKIT)
    ap.add_argument("--out", type=Path, required=True)
    ap.add_argument("--overwrite", action="store_true")
    args = ap.parse_args()

    if args.out.exists() and any(args.out.iterdir()) and not args.overwrite:
        ap.error(f"Output directory is not empty: {args.out}")
    guide = args.modkit / "vendor" / "mm3_guide"
    sys.path[:0] = [str(guide), str(guide / "vendor")]
    from ndspy.rom import NintendoDSRom
    from portable_resources import pak_members

    rom = NintendoDSRom.fromFile(str(args.rom))
    members = pak_members(rom.getFileByName("xls/data/pack_data.pak"))
    args.out.mkdir(parents=True, exist_ok=True)
    manifest = {
        "sourceRom": str(args.rom.resolve()),
        "sourceRomSha256": hashlib.sha256(args.rom.read_bytes()).hexdigest(),
        "archive": "xls/data/pack_data.pak",
        "members": {},
    }
    for name in TABLES:
        data = members[name]
        (args.out / name).write_bytes(data)
        manifest["members"][name] = {"bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()}
    (args.out / "research_manifest.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"extracted {len(TABLES)} research tables -> {args.out}")
    print(f"ROM SHA-256: {manifest['sourceRomSha256']}")


if __name__ == "__main__":
    main()
