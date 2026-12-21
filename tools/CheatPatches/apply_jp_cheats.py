import difflib
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path


def parse_patch(path: Path):
    hunks = []
    current = None
    lines = path.read_text(encoding="utf-8").splitlines()
    i = 0
    while i < len(lines):
        line = lines[i]
        if line.startswith("diff --git "):
            m = re.search(r"b/(.+)$", line)
            current = m.group(1) if m else None
            i += 1
            continue
        if line.startswith("@@ "):
            header = line
            old = []
            new = []
            i += 1
            while i < len(lines) and not lines[i].startswith(("@@ ", "diff --git ", "-- ")):
                entry = lines[i]
                if entry.startswith("\\") or not entry:
                    i += 1
                    continue
                if entry.startswith(" "):
                    old.append(entry[1:])
                    new.append(entry[1:])
                elif entry.startswith("-"):
                    old.append(entry[1:])
                elif entry.startswith("+"):
                    new.append(entry[1:])
                else:
                    old.append(entry)
                    new.append(entry)
                i += 1
            hunks.append((current, header, old, new))
            continue
        i += 1
    return hunks


def addresses(lines):
    found = []
    for line in lines:
        found.extend(re.findall(r"// (?:L_)?0?([0-9A-Fa-f]{8}):", line))
    return found


def replace_in_file(lines, old, new):
    if old == new:
        return True, "noop"
    if "\n".join(new) in "\n".join(lines):
        return True, "already"

    for i in range(len(lines) - len(old) + 1):
        if lines[i:i + len(old)] == old:
            lines[i:i + len(old)] = new
            return True, "exact"

    addrs = addresses(old)
    candidates = []
    for addr in addrs:
        for i, line in enumerate(lines):
            if re.search(rf"// (?:L_)?0?{addr}:", line, re.I):
                candidates.append(i)
    candidates = sorted(set(candidates))

    best = None
    best_ratio = 0.0
    for anchor in candidates:
        lo = max(0, anchor - len(old) - 20)
        hi = min(len(lines) - len(old), anchor + len(old) + 20)
        for start in range(lo, hi + 1):
            segment = lines[start:start + len(old)]
            ratio = difflib.SequenceMatcher(None, old, segment).ratio()
            if ratio > best_ratio:
                best_ratio = ratio
                best = start
    if best is not None and best_ratio >= 0.45:
        lines[best:best + len(old)] = new
        return True, f"address {best_ratio:.2f}@{best + 1}"

    return False, f"failed ratio={best_ratio:.2f}"


def main():
    if len(sys.argv) < 2:
        raise SystemExit("usage: apply_jp_cheats.py <recompiled-root>")
    root = Path(sys.argv[1])
    arm9 = root / "ARM9"

    existing = sum(
        path.read_text(encoding="utf-8", errors="ignore").count("ActiveCheatFlags")
        for path in arm9.glob("*.cs")
    )
    if existing >= 55:
        print(f"[CHEAT] already applied: active_flags={existing}")
        return

    patch = Path(__file__).with_name("arm9_cheats.patch")
    hunks = parse_patch(patch)

    files = {}
    address_index = defaultdict(set)
    for path in arm9.glob("*.cs"):
        lines = path.read_text(encoding="utf-8").splitlines()
        files[path] = lines
        for number, line in enumerate(lines):
            for addr in re.findall(r"// (?:L_)?0?([0-9A-Fa-f]{8}):", line):
                address_index[addr].add(path)

    stats = {}
    failed = []
    for rel, header, old, new in hunks:
        preferred = root / rel if rel else None
        candidates = []
        if preferred in files:
            candidates.append(preferred)
        scores = Counter()
        for addr in addresses(old):
            for path in address_index.get(addr, ()):
                scores[path] += 1
        for path, _ in scores.most_common():
            if path not in candidates:
                candidates.append(path)

        ok = False
        how = "no candidates"
        for path in candidates:
            ok, how = replace_in_file(files[path], old, new)
            if ok:
                break
        stats[how] = stats.get(how, 0) + 1
        if not ok:
            failed.append((rel, header, how))

    for path, lines in files.items():
        path.write_text("\n".join(lines) + "\n", encoding="utf-8")

    count = sum(text.count("ActiveCheatFlags") for text in (
        path.read_text(encoding="utf-8", errors="ignore") for path in arm9.glob("*.cs")
    ))
    print(f"[CHEAT] hunks={len(hunks)} stats={stats} active_flags={count}")
    for rel, header, how in failed:
        print(f"[CHEAT] FAILED {rel} {header} {how}")
    if count < 55:
        raise SystemExit("cheat patch did not install enough ActiveCheatFlags hooks")


if __name__ == "__main__":
    main()
