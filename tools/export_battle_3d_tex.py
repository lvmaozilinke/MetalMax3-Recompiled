#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Export Metal Max 3 (NDS, game code BM9J) battle-scene 3D part textures.

Standard library only (argparse/json/os/struct/zlib).  No PIL, no numpy.

What it does
------------
1. Reads the NDS ROM header, then the NDS FAT (and FNT when present) to
   enumerate the ROM's top level files.
2. Every file that is an MM3 "FMA" pack (u16 count / u16 tocOffset / u16 /
   u16 header + NUL separated name-fragment pool + (u32 size, u32 offset)
   TOC) is walked.
3. Inside each pack, each file is walked as a "CHNK" chunk stream:
       'CHNK' | u32 uncompressed_size | 4CC | u32 stored_size | body
   The chunk ids that matter here are TXIF (texture info), TXIM (texels),
   TXPL (palette, BGR555) and TX4I (extra 1 bpp plane).
4. TXIM/TXPL/TX4I bodies may be raw (uncompressed_size == 0) or LZ compressed
   (first body byte 0x10 / 0x11 / 0x30).  Raw and 0x11 (LZ11) are decoded
   exactly; 0x10 (LZ10) and 0x30 are decoded best-effort and reported.
5. Each texture is converted to RGBA8 and written as a hand-rolled PNG.
6. index.json records pack / texName / palName / format / width / height /
   texHash (FNV-1a 64 over the raw texel bytes) / pngPath.

Usage
-----
    python tools/export_battle_3d_tex.py --rom dist_r2r_bg_map/data/mm3.nds \
                                         --out out/battle_tex

    # only packs whose name pool mentions a battle tag
    python tools/export_battle_3d_tex.py --rom mm3.nds --out out/battle \
                                         --battle-only

Notes / limitations are printed at the end of the run and are also stored in
index.json under "notes".
"""

import argparse
import json
import os
import struct
import zlib

# --------------------------------------------------------------------------
# small helpers
# --------------------------------------------------------------------------

FNV_OFFSET = 0xCBF29CE484222325
FNV_PRIME = 0x100000001B3
MASK64 = 0xFFFFFFFFFFFFFFFF

# Hard ceiling for one decompressed chunk.  Guards every LZ loop against a
# corrupt 24-bit size field turning into an effectively endless decode.
MAX_DECODE_BYTES = 32 * 1024 * 1024


def fnv1a64(data):
    """FNV-1a 64-bit of a bytes object, returned as a hex string."""
    h = FNV_OFFSET
    for b in data:
        h ^= b
        h = (h * FNV_PRIME) & MASK64
    return "%016x" % h


def u16(buf, off):
    return struct.unpack_from("<H", buf, off)[0]


def u32(buf, off):
    return struct.unpack_from("<I", buf, off)[0]


def safe_name(text, fallback="unnamed"):
    """Filesystem friendly file name component."""
    out = []
    for ch in text:
        if ch.isalnum() or ch in "._-":
            out.append(ch)
        else:
            out.append("_")
    name = "".join(out).strip("._")
    return name or fallback


# --------------------------------------------------------------------------
# NDS ROM: header, FAT, FNT
# --------------------------------------------------------------------------

class Rom(object):
    def __init__(self, path):
        self.path = path
        with open(path, "rb") as fh:
            self.data = fh.read()
        if len(self.data) < 0x200:
            raise SystemExit("ROM too small: %s" % path)
        self.size = len(self.data)

    # -- header ------------------------------------------------------------
    def header(self):
        d = self.data
        h = {
            "title": d[0x00:0x0C].split(b"\x00")[0].decode("ascii", "replace"),
            "gamecode": d[0x0C:0x10].decode("ascii", "replace"),
            "makercode": d[0x10:0x12].decode("ascii", "replace"),
            "arm9_off": u32(d, 0x20),
            "arm9_size": u32(d, 0x2C),
            "arm7_off": u32(d, 0x30),
            "fnt_off": u32(d, 0x40),
            "fnt_size": u32(d, 0x44),
            "fat_off": u32(d, 0x48),
            "fat_size": u32(d, 0x4C),
            "banner_off": u32(d, 0x60),
            "rom_size": u32(d, 0x80),
        }
        return h

    # -- FAT ---------------------------------------------------------------
    def fat(self):
        """Return [(start, end), ...].

        Retail DS ROMs store a u32 entry count at fat_off.  This MM3 build
        stores the (start, end) pairs directly, so the count is only trusted
        when it agrees with fat_size.  Both layouts are supported.
        """
        d = self.data
        h = self.header()
        foff, fsize = h["fat_off"], h["fat_size"]
        if foff <= 0 or foff + 4 > self.size:
            return []

        declared = u32(d, foff)
        expected = (fsize - 4) // 8
        entries = []

        if expected > 0 and declared == expected:
            body = foff + 4
            count = declared
        else:
            # count-less table: fat_size is exactly N * 8
            body = foff
            count = fsize // 8

        for i in range(count):
            off = body + i * 8
            if off + 8 > self.size:
                break
            start, end = struct.unpack_from("<II", d, off)
            if start >= end or end > self.size:
                continue
            entries.append((start, end))
        return entries

    # -- FNT ---------------------------------------------------------------
    def fnt_files(self):
        """Best-effort standard NDS FNT walk -> {path: (start, end)}.

        MM3's FNT is a non-standard table, so this usually returns {} and the
        caller falls back to pack sniffing.  Kept for retail-clean ROMs.
        """
        d = self.data
        h = self.header()
        fnt_off, fnt_size = h["fnt_off"], h["fnt_size"]
        if fnt_off <= 0 or fnt_size <= 0 or fnt_off + fnt_size > self.size:
            return {}
        fat = self.fat()
        if not fat:
            return {}

        # Hard budgets.  A non-standard FNT (like this MM3 build) decodes into
        # garbage directory indices that would otherwise recurse for ever, so
        # every step is bounded and we bail out to "no names" instead.
        MAX_DIRS = 512
        MAX_ENTRIES = 20000
        MAX_DEPTH = 12
        fnt_end = fnt_off + fnt_size

        out = {}
        visited = set()
        budget = [MAX_ENTRIES]

        def read_dir(pos):
            """Parse one directory table -> (files, subdirs) or None."""
            if pos < fnt_off or pos + 2 > fnt_end:
                return None
            n = u16(d, pos)
            pos += 2
            if n > 4096:                     # implausible: not a real table
                return None
            files, subdirs = [], []
            for _ in range(n):
                budget[0] -= 1
                if budget[0] <= 0 or pos + 1 > fnt_end:
                    return None
                typ = d[pos]
                pos += 1
                ln = typ & 0x7F
                if ln == 0 or pos + ln > fnt_end:
                    return None
                raw = d[pos:pos + ln]
                name = raw.decode("ascii", "replace")
                if any(not (32 <= c < 127) for c in raw):
                    return None              # garbage -> not a real FNT
                pos += ln
                if pos + 2 > fnt_end:
                    return None
                idx = u16(d, pos)
                pos += 2
                if typ & 0x80:
                    subdirs.append((idx, name))
                else:
                    files.append((idx, name))
            return files, subdirs

        root = read_dir(fnt_off + u16(d, fnt_off))
        if root is None:
            return {}
        stack = [("", root)]
        while stack and len(visited) < MAX_DIRS:
            prefix, (files, subdirs) = stack.pop()
            for fid, name in files:
                if fid < len(fat):
                    out[(prefix + "/" + name).lstrip("/")] = fat[fid]
            for idx, name in subdirs:
                if idx in visited or len(visited) >= MAX_DIRS:
                    continue
                visited.add(idx)
                base = fnt_off + idx * 8
                if base + 8 > fnt_end:
                    continue
                sub = read_dir(fnt_off + u16(d, base))
                if sub is None:
                    continue
                stack.append((prefix + "/" + name, sub))
        return out


# --------------------------------------------------------------------------
# LZ codecs used by the MM3 pack chunks
# --------------------------------------------------------------------------

def lz11_decompress(src):
    """Nintendo LZ11 ('0x11' + 24-bit size).

    Token grammar (1 flag byte, 8 tokens, MSB first):
        bit 0 -> literal byte
        bit 1 -> back reference, first byte b0
                 b0 high nibble != 0 : len = (b0>>4)+1
                                       disp = ((b0&0xF)<<8 | b1) + 1
                 b0 high nibble == 0 : b1 high nibble != 0
                                       len = ((b0&0xF)<<4 | b1>>4) + 0x11
                                       disp = ((b1&0xF)<<8 | b2) + 1
                 else                : len = ((b0&0xF)<<12 | (b1&0xF)<<8 | b2) + 0x111
                                       disp = b3 + 1
    Returns bytes on success, None when the stream does not decode exactly.
    """
    if len(src) < 4:
        return None
    size = src[1] | (src[2] << 8) | (src[3] << 16)
    if size <= 0 or size > MAX_DECODE_BYTES:
        return None
    out = bytearray()
    i = 4
    n = len(src)
    try:
        while len(out) < size:
            if i >= n:
                return None
            flags = src[i]
            i += 1
            for k in range(8):
                if len(out) >= size:
                    break
                if not (flags >> (7 - k)) & 1:
                    if i >= n:
                        return None
                    out.append(src[i])
                    i += 1
                    continue
                b0 = src[i]
                i += 1
                if b0 & 0xF0:
                    if i >= n:
                        return None
                    b1 = src[i]
                    i += 1
                    length = (b0 >> 4) + 1
                    disp = ((b0 & 0x0F) << 8 | b1) + 1
                else:
                    if i + 1 >= n:
                        return None
                    b1 = src[i]
                    b2 = src[i + 1]
                    i += 2
                    if b1 & 0xF0:
                        length = ((b0 & 0x0F) << 4 | (b1 >> 4)) + 0x11
                        disp = ((b1 & 0x0F) << 8 | b2) + 1
                    else:
                        if i >= n:
                            return None
                        b3 = src[i]
                        i += 1
                        length = ((b0 & 0x0F) << 12 | (b1 & 0x0F) << 8 | b2) + 0x111
                        disp = b3 + 1
                if disp <= 0 or disp > len(out):
                    return None
                for _ in range(length):
                    if len(out) >= size:
                        break
                    out.append(out[len(out) - disp])
    except IndexError:
        return None
    return bytes(out) if len(out) == size else None


def lz10_decompress(src):
    """Nintendo LZ10 ('0x10' + 24-bit size): 1 bit flags, 12-bit distance."""
    if len(src) < 4 or src[0] != 0x10:
        return None
    size = src[1] | (src[2] << 8) | (src[3] << 16)
    if size <= 0 or size > MAX_DECODE_BYTES:
        return None
    out = bytearray()
    i = 4
    n = len(src)
    try:
        while len(out) < size:
            if i >= n:
                return None
            flags = src[i]
            i += 1
            for k in range(8):
                if len(out) >= size:
                    break
                if not (flags >> (7 - k)) & 1:
                    if i >= n:
                        return None
                    out.append(src[i])
                    i += 1
                    continue
                if i + 1 >= n:
                    return None
                b = src[i] | (src[i + 1] << 8)
                i += 2
                length = (b >> 12) + 3
                disp = (b & 0x0FFF) + 1
                if disp > len(out):
                    return None
                for _ in range(length):
                    if len(out) >= size:
                        break
                    out.append(out[len(out) - disp])
    except IndexError:
        return None
    return bytes(out) if len(out) == size else None


def lz30_decompress(src):
    """Best-effort decoder for the '0x30' variant.

    The 0x30 streams carry the same 'type + 24-bit size' header but use a
    different token packing; this tries the LZ11 grammar with 2-bit
    indicators first and then a plain 16-bit reference LZ.  Returns None when
    neither reproduces the declared length exactly.
    """
    size = src[1] | (src[2] << 8) | (src[3] << 16)
    if size <= 0 or size > MAX_DECODE_BYTES:
        return None
    n = len(src)

    # variant A: 2-bit indicators, 4 tokens per flag byte
    out = bytearray()
    i = 4
    try:
        while len(out) < size:
            if i >= n:
                break
            flags = src[i]
            i += 1
            for k in range(4):
                if len(out) >= size:
                    break
                ind = (flags >> ((3 - k) * 2)) & 3
                if ind == 0:
                    if i >= n:
                        raise IndexError
                    out.append(src[i])
                    i += 1
                    continue
                if i + 1 >= n:
                    raise IndexError
                b0 = src[i]
                b1 = src[i + 1]
                i += 2
                if ind == 1:
                    length = (b0 >> 4) + 1
                    disp = ((b0 & 0x0F) << 8 | b1) + 1
                else:
                    length = (b0 & 0x0F) + 1
                    disp = ((b1 & 0xF0) << 4 | (b0 >> 4) << 8 | (b1 & 0x0F)) + 1
                if disp <= 0 or disp > len(out):
                    raise IndexError
                for _ in range(length):
                    if len(out) >= size:
                        break
                    out.append(out[len(out) - disp])
    except IndexError:
        pass
    if len(out) == size:
        return bytes(out)

    # variant B: LZ11 grammar but the 0x30 header
    alt = bytearray(src)
    alt[0] = 0x11
    res = lz11_decompress(bytes(alt))
    if res is not None and len(res) == size:
        return res
    return None


CODECS = {
    0x00: None,          # raw
    0x10: lz10_decompress,
    0x11: lz11_decompress,
    0x30: lz30_decompress,
}


def decode_stream(body, declared):
    """Decode a chunk body.  Returns (payload, codec_name, ok)."""
    if not body:
        return b"", "empty", True
    first = body[0]
    if first in CODECS and CI_hdr_ok(body, declared):
        fn = CODECS[first]
        if fn is None:
            return body, "raw", True
        out = fn(body)
        if out is not None:
            return out, "lz%02x" % first, True
        return body, "lz%02x?" % first, False
    return body, "raw", True


def CI_hdr_ok(body, declared):
    """True when the LZ header is self consistent with the declared size."""
    if declared <= 0:
        return False
    if len(body) < 4:
        return False
    size = body[1] | (body[2] << 8) | (body[3] << 16)
    return size == declared


# --------------------------------------------------------------------------
# MM3 FMA pack + CHNK chunk walking
# --------------------------------------------------------------------------

class Pack(object):
    """count/tocOffset header + name-fragment pool + (size, offset) TOC."""

    def __init__(self, data, start, end):
        self.start = start
        self.end = end
        self.count = u16(data, start)
        self.toc_offset = u16(data, start + 2)
        self.entries = []
        self.pool = b""
        if not (0 < self.count <= 8192):
            return
        if self.toc_offset < 8 or start + self.toc_offset > end:
            return
        self.pool = bytes(data[start + 8:start + self.toc_offset])
        toc = start + self.toc_offset
        for i in range(self.count):
            off = toc + i * 8
            if off + 8 > end:
                break
            size, doff = struct.unpack_from("<II", data, off)
            if doff + size > (end - start):
                continue
            self.entries.append((start + doff, size))

    def label(self):
        return "pack_%03d" % self.start

    def pool_text(self):
        return bytes(c if 32 <= c < 127 else 32 for c in self.pool).decode("ascii")


def walk_chunks(data, start, size):
    """Yield (4CC bytes, body_offset, body_size, declared_uncompressed)."""
    pos = 0
    while pos + 16 <= size:
        base = start + pos
        if data[base:base + 4] != b"CHNK":
            return
        declared = u32(data, base + 4)
        cid = data[base + 8:base + 12]
        stored = u32(data, base + 12)
        if stored == 0 or pos + 16 + stored > size:
            return
        yield cid, base + 16, stored, declared
        pos += 16 + stored


class TexRecord(object):
    __slots__ = ("tex_id", "width", "height", "fmt", "tex_bytes", "codec",
                 "pal_bytes", "pal_count", "ok", "extra_bytes")

    def __init__(self):
        self.tex_id = 0
        self.width = 0
        self.height = 0
        self.fmt = 0
        self.tex_bytes = b""
        self.codec = "raw"
        self.pal_bytes = b""
        self.pal_count = 0
        self.ok = True
        self.extra_bytes = b""


def parse_tex_file(data, start, size):
    """Parse one .TEX style file -> TexRecord or None.

    A texture file is  TXIF [, TXIM] [, TX4I] , TXPL  (in that order).
    """
    if size < 32:
        return None
    info = None
    texel = None
    extra = b""
    palette = None
    codec = "raw"
    ok = True

    for cid, boff, bsize, declared in walk_chunks(data, start, size):
        body = data[boff:boff + bsize]
        if cid == b"TXIF":
            if bsize < 24:
                return None
            info = {
                "tex_id": u32(body, 0),
                "tex_size": u32(body, 4),
                "extra_size": u32(body, 8),
                "pal_size": u32(body, 12),
                "width": u16(body, 16),
                "height": u16(body, 18),
                "fmt": u32(body, 20),
            }
        elif cid == b"TXIM":
            texel, codec, ok = decode_stream(body, declared)
        elif cid == b"TX4I":
            if declared:
                extra, _c, _ok = decode_stream(body, declared)
            else:
                extra = body
        elif cid == b"TXPL":
            palette, _c, _ok = decode_stream(body, declared)
        # TXPI / TXLT / TXLS are not texel data

    if info is None or texel is None:
        return None

    rec = TexRecord()
    rec.tex_id = info["tex_id"]
    rec.width = info["width"]
    rec.height = info["height"]
    rec.fmt = info["fmt"]
    rec.tex_bytes = texel
    rec.codec = codec
    rec.extra_bytes = extra
    rec.ok = ok and info["width"] > 0 and info["height"] > 0
    if palette is not None:
        rec.pal_bytes = palette
        rec.pal_count = len(palette) // 2
    return rec


# --------------------------------------------------------------------------
# texture -> RGBA
# --------------------------------------------------------------------------

def bgr555_to_rgba(color, alpha_bit):
    r = (color & 0x1F) * 255 // 31
    g = ((color >> 5) & 0x1F) * 255 // 31
    b = ((color >> 10) & 0x1F) * 255 // 31
    if color == 0:
        return (0, 0, 0, 0)
    a = 255
    if alpha_bit:
        a = 255 if (color & 0x8000) else 0
    return (r, g, b, a)


def rgb_to_rgba(rgb, alpha):
    r = (rgb & 0x1F) * 255 // 31
    g = ((rgb >> 5) & 0x1F) * 255 // 31
    b = ((rgb >> 10) & 0x1F) * 255 // 31
    return (r, g, b, alpha)


def guess_bpp(rec):
    """Bytes-per-pixel derived from the real texel payload length."""
    px = rec.width * rec.height
    if px <= 0 or not rec.tex_bytes:
        return None
    return len(rec.tex_bytes) / float(px)


_EXP5 = [(i * 255) // 31 for i in range(32)]
_BLANK = b"\x00\x00\x00\x00"


def _color_rgba(color, alpha_bit=False):
    """BGR555 -> RGBA.  Colour value 0 means fully transparent."""
    if color == 0:
        return _BLANK
    r = _EXP5[color & 0x1F]
    g = _EXP5[(color >> 5) & 0x1F]
    b = _EXP5[(color >> 10) & 0x1F]
    if alpha_bit:
        a = 255 if (color & 0x8000) else 0
    else:
        a = 255
    return bytes((r, g, b, a))


def decode_rgba(rec, force_bits=None):
    """Return (rgba_bytes, bits) or (None, None) when undecodable.

    Byte-wise (table + join) so a 256x256 texture is a few thousand C-level
    operations instead of a Python loop per pixel.
    """
    if not rec.ok or not rec.tex_bytes:
        return None, None
    bpp = guess_bpp(rec)
    if bpp is None:
        return None, None

    if force_bits:
        bits = force_bits
    elif bpp <= 0.26:
        bits = 2
    elif bpp <= 0.51:
        bits = 4
    elif bpp <= 1.01:
        bits = 8
    elif bpp <= 2.01:
        bits = 16
    else:
        # not a plain texel dump (compressed / custom layout)
        return None, None

    w, h = rec.width, rec.height
    if w <= 0 or h <= 0 or w * h > 8 * 1024 * 1024:
        return None, None

    data = rec.tex_bytes

    if bits == 16:
        n = min(w * h, len(data) // 2)
        out = bytearray(b"".join(
            [_color_rgba(data[i * 2] | (data[i * 2 + 1] << 8), True)
             for i in range(n)]))
        out += _BLANK * (w * h - n)
        return bytes(out), bits

    # 2 / 4 / 8 bpp palette indices: one 4-byte RGBA entry per index
    entry = [_BLANK] * 256
    pal = rec.pal_bytes
    for i in range(min(256, len(pal) // 2)):
        entry[i] = _color_rgba(pal[i * 2] | (pal[i * 2 + 1] << 8))

    out = bytearray()
    if bits == 8:
        for y in range(h):
            row = data[y * w:(y + 1) * w]
            if len(row) < w:
                row = row + b"\x00" * (w - len(row))
            out += b"".join([entry[b] for b in row])
        return bytes(out), bits

    per_byte = 4 if bits == 2 else 2
    mask = 3 if bits == 2 else 15
    shift = 2 if bits == 2 else 4
    stride = (w + per_byte - 1) // per_byte
    for y in range(h):
        row = data[y * stride:(y + 1) * stride]
        if len(row) < stride:
            row = row + b"\x00" * (stride - len(row))
        parts = []
        for b in row:
            parts.append(entry[b & mask])
            parts.append(entry[(b >> shift) & mask])
            if per_byte == 4:
                parts.append(entry[(b >> 4) & mask])
                parts.append(entry[(b >> 6) & mask])
        out += b"".join(parts[:w])
    return bytes(out), bits


# --------------------------------------------------------------------------
# PNG writer (zlib + struct only)
# --------------------------------------------------------------------------

def write_png(path, width, height, rgba):
    raw = bytearray()
    stride = width * 4
    for y in range(height):
        raw.append(0)                                  # filter: none
        raw += rgba[y * stride:(y + 1) * stride]

    def chunk(tag, payload):
        return (struct.pack(">I", len(payload)) + tag + payload +
                struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF))

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    png = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) +
           chunk(b"IDAT", zlib.compress(bytes(raw), 9)) +
           chunk(b"IEND", b""))
    with open(path, "wb") as fh:
        fh.write(png)
    return len(png)


# --------------------------------------------------------------------------
# main driver
# --------------------------------------------------------------------------

BATTLE_TAGS = ("BGB", "BATTLE", "Battle", "efm", "efs", "efg", "BTK", "TANK")


def is_battle_pack(pack):
    text = pack.pool_text()
    return any(tag in text for tag in BATTLE_TAGS)


def main():
    ap = argparse.ArgumentParser(
        description="Export MM3 battle-scene 3D part textures to RGBA8 PNG")
    ap.add_argument("--rom", required=True, help="path to mm3.nds")
    ap.add_argument("--out", required=True, help="output directory")
    ap.add_argument("--battle-only", action="store_true",
                    help="only packs whose name pool looks battle related")
    ap.add_argument("--max-textures", type=int, default=0,
                    help="stop after N textures (0 = no limit)")
    ap.add_argument("--limit", type=int, default=0,
                    help="process at most N packs/scenes (0 = all). "
                         "Use --limit 5 for a quick test run.")
    ap.add_argument("--force-bpp", type=int, default=0,
                    help="force 2/4/8/16 bit texel width instead of guessing")
    ap.add_argument("--quiet", action="store_true")
    args = ap.parse_args()

    rom = Rom(args.rom)
    hdr = rom.header()
    fat = rom.fat()
    if not args.quiet:
        print("ROM      : %s" % args.rom, flush=True)
        print("title    : %s [%s]" % (hdr["title"], hdr["gamecode"]), flush=True)
        print("FAT      : off=0x%X size=0x%X -> %d files"
              % (hdr["fat_off"], hdr["fat_size"], len(fat)), flush=True)
    fnt = rom.fnt_files()
    if not args.quiet:
        print("FNT      : off=0x%X size=0x%X -> %d named entries"
              % (hdr["fnt_off"], hdr["fnt_size"], len(fnt)), flush=True)

    os.makedirs(args.out, exist_ok=True)

    index = []
    stats = {"packs": 0, "tex_files": 0, "png": 0, "undecodable": 0,
             "codecs": {}}
    limit_reached = False

    for fi, (start, end) in enumerate(fat):
        pack = Pack(rom.data, start, end)
        if not pack.entries:
            continue
        if args.battle_only and not is_battle_pack(pack):
            continue
        if args.limit and stats["packs"] >= args.limit:
            limit_reached = True
            break
        stats["packs"] += 1

        pack_dir = "pack_%03d_%07X" % (fi, pack.start)
        battle = is_battle_pack(pack)
        sub_dir = os.path.join(args.out, pack_dir)
        made_dir = False
        if not args.quiet:
            print("[%d] %s  files=%d  battle=%s"
                  % (stats["packs"], pack_dir, len(pack.entries),
                     "yes" if battle else "no"), flush=True)

        for j, (fstart, fsize) in enumerate(pack.entries):
            rec = parse_tex_file(rom.data, fstart, fsize)
            if rec is None:
                continue
            stats["tex_files"] += 1

            rgba, bits = decode_rgba(rec, args.force_bpp or None)
            if rgba is None:
                stats["undecodable"] += 1

            tex_name = "tex_%04X" % (rec.tex_id & 0xFFFF)
            if not rec.ok:
                tex_name += "_raw"
            pal_name = "pal_%04X" % (rec.tex_id & 0xFFFF)
            fname = "%s_%dx%d.png" % (srcname(tex_name), rec.width, rec.height)

            png_path = os.path.join(pack_dir, fname).replace(os.sep, "/")
            if rgba is not None:
                if not made_dir:
                    os.makedirs(sub_dir, exist_ok=True)
                    made_dir = True
                write_png(os.path.join(sub_dir, fname), rec.width, rec.height, rgba)
                stats["png"] += 1
            else:
                png_path = ""

            stats["codecs"][rec.codec] = stats["codecs"].get(rec.codec, 0) + 1

            index.append({
                "pack": pack_dir,
                "packOffset": "0x%X" % start,
                "packIndex": fi,
                "scene": "battle" if battle else "",
                "texName": tex_name,
                "palName": pal_name,
                "format": rec.fmt,
                "bits": bits or 0,
                "width": rec.width,
                "height": rec.height,
                "texHash": fnv1a64(rec.tex_bytes),
                "texBytes": len(rec.tex_bytes),
                "palBytes": len(rec.pal_bytes),
                "palColors": rec.pal_count,
                "codec": rec.codec,
                "decoded": rgba is not None,
                "pngPath": png_path,
            })

            if args.max_textures and stats["png"] >= args.max_textures:
                limit_reached = True
                break
        if limit_reached:
            break

    notes = [
        "Packs are MM3 'FMA' archives: u16 count, u16 tocOffset, u16, u16, "
        "NUL-separated name-fragment pool, then count*(u32 size,u32 offset).",
        "Each pack entry is a 'CHNK' stream: 'CHNK'|u32 uncompressed|4CC|"
        "u32 stored|body. Texture ids: TXIF(info) TXIM(texels) TX4I(extra "
        "1bpp plane) TXPL(palette, BGR555).",
        "Texel data may be raw or LZ compressed; raw and 0x11 (LZ11) decode "
        "exactly, 0x10 (LZ10) and 0x30 are best-effort.",
        "No Nitro TEX0/BTX0 container exists in this ROM: there is no "
        "DS-native fmt 1..7 / fmt 5 4x4 texel-compressed payload. Texture "
        "format is the MM3 TXIF 'format' word plus a bit depth derived from "
        "the real payload length.",
        "Palette is BGR555 little endian; colour 0x0000 is treated as "
        "transparent.",
    ]

    doc = {
        "rom": os.path.abspath(args.rom),
        "romTitle": hdr["title"],
        "gameCode": hdr["gamecode"],
        "textureCount": len(index),
        "pngCount": stats["png"],
        "stats": stats,
        "notes": notes,
        "textures": index,
    }
    with open(os.path.join(args.out, "index.json"), "w", encoding="utf-8") as fh:
        json.dump(doc, fh, indent=1)

    if not args.quiet:
        print("packs scanned   : %d" % stats["packs"])
        print("texture files   : %d" % stats["tex_files"])
        print("png written     : %d" % stats["png"])
        print("undecodable     : %d" % stats["undecodable"])
        print("codecs          : %s" % stats["codecs"])
        print("index           : %s" % os.path.join(args.out, "index.json"))


def srcname(text):
    return safe_name(text, "tex")


if __name__ == "__main__":
    main()
