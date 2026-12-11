#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Export ONLY the Metal Max 3 (NDS, BM9J) battle-background texture pack.

Standard library only: argparse / json / os / struct / zlib.

Why this script exists
----------------------
`tools/export_battle_3d_tex.py` walked every FMA pack in the ROM, so its output
was polluted with item / monster / tank textures, and it guessed the texel
format from the bytes-per-pixel ratio, which cannot express NDS `fmt = 5`
(4x4 compressed) and therefore produced wrong colours.

This script does two things differently:

1.  It finds the *one* archive that actually holds the battle-background
    texture set, and exports nothing else.  The archive is located by content,
    not by a hard-coded offset: it is the FMA pack that contains, inside one
    file, the consecutive four-layer background stack

        256x256 (ground) -> 128x64 (sky) -> 128x32 (cloud) -> 256x32 (horizon)

    with NDS 4x4-compressed texel sizes 0x4000 / 0x800 / 0x400 / 0x800 and a
    matching palette-info plane (TX4I) of exactly half the texel size.  In the
    retail ROM this is unique (pack at 0xFE2200, 608 entries).

2.  It decodes texels with a faithful port of
    `runtime/NDSRenderer/VramTextureDumper.cs` -- the `fmt = 1..7` lookup plus
    the four `fmt = 5` interpolation modes -- so the BGB001 layers come out
    bit-identical to `dist_r2r_bg_map/data/texturepack/battle_3d_dump/`
    (verified: 0 differing bytes on all four images).

Container format (MM3 "FMA" pack)
---------------------------------
    +0x00  u16 entry_count
    +0x02  u16 toc_offset            (also = size of the name-fragment pool + 8)
    +0x04  u16 / u16                 (unknown, 0)
    +0x08  name-fragment pool        (NUL separated; suffix sharing, not needed)
    +toc   entry_count * (u32 size, u32 offset)   offset is pack relative

Each entry is one `.TEX` file, a `CHNK` chunk stream:

    'CHNK' | u32 uncompressed_size | 4CC id | u32 stored_size | body

    TXIF  texture info: u32 texSize, u32 infoSize, u32 palSize,
                        u16 width, u16 height, u32 format(unused, always 0)
    TXIM  texel data
    TX4I  fmt=5 palette-info / blend-mode plane (2 bytes per 4x4 block)
    TXPL  BGR555 palette (2 bytes per colour)

Bodies may be stored raw or Nintendo LZ10 / LZ11 compressed.

Texture VRAM layout
-------------------
The engine uploads one scene's layers contiguously into texture VRAM starting
at byte address 0x800, in pack order, which reproduces exactly the addresses of
the verified dump (0x800 / 0x4800 / 0x5000 / 0x5400).  `fmt = 5` reads its
palette-info word from a parallel plane at `address >> 1`, i.e. relative block
index `texel_offset / 2`, which is what the TX4I chunk holds.

Usage
-----
    python tools/export_battle_bg_only.py --rom dist_r2r_bg_map/data/mm3.nds \
                                          --out out/battle_bg

    # quick smoke test: first two background scenes only
    python tools/export_battle_bg_only.py --rom mm3.nds --out /tmp/bg --limit 2

    # compare the output against the verified live-VRAM dump
    python tools/export_battle_bg_only.py --rom mm3.nds --out /tmp/bg --limit 1 \
        --reference dist_r2r_bg_map/data/texturepack/battle_3d_dump

Output layout
-------------
    <out>/scene_001/tex_800_256x256.png
    <out>/scene_001/tex_4800_128x64.png
    ...
    <out>/index.json
"""

import argparse
import json
import os
import struct
import zlib

# --------------------------------------------------------------------------
# constants
# --------------------------------------------------------------------------

FNV_OFFSET = 0xCBF29CE484222325
FNV_PRIME = 0x100000001B3
MASK64 = 0xFFFFFFFFFFFFFFFF

MAX_DECODE_BYTES = 32 * 1024 * 1024       # guard for LZ decode loops
MAX_TEXTURE_PIXELS = 8 * 1024 * 1024      # guard for a single texture

VRAM_BASE = 0x800                         # first layer address of a scene
TEXTURE_VRAM_LIMIT = 0x80000              # 512 KiB texture address space

# The verified BGB001 layer stack: (width, height) -> texel bytes for fmt 5.
BACKGROUND_STACK = ((256, 256), (128, 64), (128, 32), (256, 32))
LAYER_ROLES = ("ground", "sky", "cloud", "horizon")


# --------------------------------------------------------------------------
# small helpers
# --------------------------------------------------------------------------

def fnv1a64(data):
    """FNV-1a 64-bit over a bytes object, returned as a 16 digit hex string."""
    h = FNV_OFFSET
    for b in data:
        h ^= b
        h = (h * FNV_PRIME) & MASK64
    return "%016x" % h


def u16(buf, off):
    return struct.unpack_from("<H", buf, off)[0]


def u32(buf, off):
    return struct.unpack_from("<I", buf, off)[0]


# --------------------------------------------------------------------------
# NDS ROM access
# --------------------------------------------------------------------------

class Rom(object):
    def __init__(self, path):
        with open(path, "rb") as fh:
            self.data = fh.read()
        if len(self.data) < 0x200:
            raise SystemExit("ROM too small: %s" % path)
        self.path = path
        self.size = len(self.data)

    def header(self):
        d = self.data
        return {
            "title": d[0x00:0x0C].split(b"\x00")[0].decode("ascii", "replace"),
            "gamecode": d[0x0C:0x10].decode("ascii", "replace"),
            "fnt_off": u32(d, 0x40),
            "fnt_size": u32(d, 0x44),
            "fat_off": u32(d, 0x48),
            "fat_size": u32(d, 0x4C),
        }

    def fat(self):
        """Return [(start, end), ...] for every ROM file."""
        d = self.data
        h = self.header()
        foff, fsize = h["fat_off"], h["fat_size"]
        if foff <= 0 or foff + 4 > self.size or fsize < 8:
            return []
        declared = u32(d, foff)
        expected = (fsize - 4) // 8
        if expected > 0 and declared == expected:
            body, count = foff + 4, declared
        else:
            body, count = foff, fsize // 8
        out = []
        for i in range(count):
            off = body + i * 8
            if off + 8 > self.size:
                break
            start, end = struct.unpack_from("<II", d, off)
            if start >= end or end > self.size:
                continue
            out.append((start, end))
        return out


# --------------------------------------------------------------------------
# LZ10 / LZ11 (the only codecs MM3 chunk bodies use)
# --------------------------------------------------------------------------

def lz10_decompress(src):
    if len(src) < 4 or src[0] != 0x10:
        return None
    size = src[1] | (src[2] << 8) | (src[3] << 16)
    if size <= 0 or size > MAX_DECODE_BYTES:
        return None
    out = bytearray()
    i, n = 4, len(src)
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
                word = src[i] | (src[i + 1] << 8)
                i += 2
                length = (word >> 12) + 3
                disp = (word & 0x0FFF) + 1
                if disp > len(out):
                    return None
                for _ in range(length):
                    if len(out) >= size:
                        break
                    out.append(out[len(out) - disp])
    except IndexError:
        return None
    return bytes(out) if len(out) == size else None


def lz11_decompress(src):
    """Nintendo LZ11 ('0x11' + 24 bit size), MM3 token grammar.

    Token grammar (1 flag byte, 8 tokens, MSB first):
        flag bit 0 -> literal byte
        flag bit 1 -> back reference, first byte b0:
            b0 high nibble != 0 : len  = (b0 >> 4) + 1
                                  disp = (((b0 & 0x0F) << 8) | b1) + 1
            b0 high nibble == 0 : len  = (((b0 & 0x0F) << 4) | (b1 >> 4)) + 0x11
                                  disp = (((b1 & 0x0F) << 8) | b2) + 1

    MM3 never emits the four byte 0x111 length form.  Reading `b0 < 0x10`
    as that form produces a bogus multi-thousand byte copy, which silently
    truncates the stream (e.g. 75 of 340 input bytes) and corrupts every
    texel after the first match -- that was the cause of the wrong sky /
    cloud / horizon layers.  With this grammar all four BGB001 layers
    decode to zero differing bytes against the verified dump.
    """
    if len(src) < 4 or src[0] != 0x11:
        return None
    size = src[1] | (src[2] << 8) | (src[3] << 16)
    if size <= 0 or size > MAX_DECODE_BYTES:
        return None
    out = bytearray()
    i, n = 4, len(src)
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
                if i >= n:
                    return None
                b0 = src[i]
                i += 1
                if b0 & 0xF0:
                    if i >= n:
                        return None
                    b1 = src[i]
                    i += 1
                    length = (b0 >> 4) + 1
                    disp = (((b0 & 0x0F) << 8) | b1) + 1
                else:
                    if i + 1 >= n:
                        return None
                    b1 = src[i]
                    b2 = src[i + 1]
                    i += 2
                    length = (((b0 & 0x0F) << 4) | (b1 >> 4)) + 0x11
                    disp = (((b1 & 0x0F) << 8) | b2) + 1
                if disp <= 0 or disp > len(out):
                    return None
                for _ in range(length):
                    if len(out) >= size:
                        break
                    out.append(out[len(out) - disp])
    except IndexError:
        return None
    return bytes(out) if len(out) == size else None


def decode_chunk_body(body, declared):
    """Return (payload, codec).  Falls back to the stored bytes."""
    if len(body) < 4 or not body:
        return body, "raw"
    head = body[0]
    if head not in (0x10, 0x11):
        return body, "raw"
    size = body[1] | (body[2] << 8) | (body[3] << 16)
    if declared and size != declared:
        return body, "raw"
    fn = lz10_decompress if head == 0x10 else lz11_decompress
    out = fn(body)
    if out is None:
        return body, "raw"
    return out, ("lz10" if head == 0x10 else "lz11")


# --------------------------------------------------------------------------
# FMA pack + CHNK walking
# --------------------------------------------------------------------------

class Pack(object):
    """An MM3 FMA archive: u16 count / u16 tocOffset + (u32 size, u32 off) TOC."""

    def __init__(self, data, start, end):
        self.start = start
        self.end = end
        self.count = 0
        self.toc_offset = 0
        self.entries = []
        if end - start < 16:
            return
        count = u16(data, start)
        toc = u16(data, start + 2)
        if not (0 < count <= 8192):
            return
        if toc < 8 or start + toc + count * 8 > end:
            return
        entries = []
        for i in range(count):
            size, off = struct.unpack_from("<II", data, start + toc + i * 8)
            if size == 0 or off + size > (end - start):
                return
            entries.append((off, size))
        # The TOC must describe a contiguous data area, otherwise this is not
        # an FMA pack and we must not treat it as one.
        ordered = sorted(entries)
        for (off_a, size_a), (off_b, _size_b) in zip(ordered, ordered[1:]):
            if off_a + size_a != off_b:
                return
        self.count = count
        self.toc_offset = toc
        self.entries = entries

    def chunks(self, data, index):
        """Yield (4CC, body_bytes, declared_size, codec) for entry `index`."""
        off, size = self.entries[index]
        base = self.start + off
        pos = 0
        while pos + 16 <= size:
            if data[base + pos:base + pos + 4] != b"CHNK":
                return
            declared = u32(data, base + pos + 4)
            cid = data[base + pos + 8:base + pos + 12]
            stored = u32(data, base + pos + 12)
            if stored == 0 or pos + 16 + stored > size:
                return
            body = data[base + pos + 16:base + pos + 16 + stored]
            payload, codec = decode_chunk_body(body, declared)
            yield cid, payload, declared, codec
            pos += 16 + stored


# --------------------------------------------------------------------------
# texture record + format detection
# --------------------------------------------------------------------------

class Texture(object):
    __slots__ = ("index", "entry_offset", "width", "height", "fmt", "texex",
                 "texels", "info", "palette", "codec", "note")

    def __init__(self):
        self.index = 0
        self.entry_offset = 0
        self.width = 0
        self.height = 0
        self.fmt = 0
        self.texex = 0            # texture extra / info-plane declared size
        self.texels = b""
        self.info = b""
        self.palette = b""
        self.codec = "raw"
        self.note = ""


def read_texture(pack, data, index):
    """Parse one .TEX entry into a Texture, or return None."""
    tex = Texture()
    tex.index = index
    tex.entry_offset = pack.entries[index][0]
    codes = []
    for cid, body, declared, codec in pack.chunks(data, index):
        codes.append(codec)
        if cid == b"TXIF":
            if len(body) >= 24:
                # u32 +0: texture id/hash, +4: texel bytes, +8: info bytes,
                # +12: palette bytes, +16/+18: width/height, +20: format
                # (always 0 in this build -- detected from geometry below).
                tex.texex = u32(body, 8)
                tex.width = u16(body, 16)
                tex.height = u16(body, 18)
        elif cid == b"TXIM":
            tex.texels = body
        elif cid == b"TX4I":
            tex.info = body
        elif cid == b"TXPL":
            tex.palette = body
    if tex.texels and tex.palette:
        tex.codec = ",".join(sorted(set(codes)))
        tex.fmt = detect_format(tex)
        return tex
    return None


def detect_format(tex):
    """Derive the NDS texture format from payload sizes.

    TXIF's format word is always 0 in this build, so the format has to be
    recovered from the geometry, exactly like the hardware parameter word it
    was built from:

        fmt 5  -> 4x4 compressed, texels = w*h/4, info plane = texels/2
        fmt 2  -> 4 colour / 2bpp, texels = w*h/4   (no info plane)
        fmt 3  -> 16 colour / 4bpp, texels = w*h/2
        fmt 4  -> 256 colour / 8bpp, texels = w*h
        fmt 7  -> direct colour / 16bpp, texels = w*h*2
    """
    w, h = tex.width, tex.height
    if w <= 0 or h <= 0 or w * h > MAX_TEXTURE_PIXELS:
        return 0
    px = w * h
    size = len(tex.texels)
    info = len(tex.info)
    if size == px // 4:
        if info and info * 2 == size:
            return 5
        if info:
            # An info plane that is not texels/2 cannot drive fmt 5.
            return 2
        return 2
    if size == px // 2:
        return 3
    if size == px:
        return 4
    if size == px * 2:
        return 7
    return 0


# --------------------------------------------------------------------------
# decoders -- faithful port of VramTextureDumper.Lookup for fmt 1..7
# --------------------------------------------------------------------------

def expand5(value):
    """5 bit -> 8 bit by bit replication: 0 -> 0, 31 -> 255."""
    return ((value << 3) | (value >> 2)) & 0xFF


def mix(color0, color1, weight0, weight1, shift):
    """Port of Rasterize.slang `Mix` (fmt 5 interpolation modes)."""
    red = (((color0 & 0x001F) * weight0) + ((color1 & 0x001F) * weight1)) >> shift
    green = ((((color0 & 0x03E0) * weight0) + ((color1 & 0x03E0) * weight1))
             >> shift) & 0x03E0
    blue = ((((color0 & 0x7C00) * weight0) + ((color1 & 0x7C00) * weight1))
            >> shift) & 0x7C00
    return red | green | blue


class FlatVram(object):
    """Offline stand-in for VramTextureDumper.VramReader.

    The live dumper reads a flat VRAM bank window; here the texel plane, the
    fmt=5 palette-info plane and the palette plane are the three chunk bodies
    of one .TEX file.  Texture area addresses are texture relative (base 0),
    which is exactly what `address & 0x1FFFC` yields for the first layer.
    """

    def __init__(self, texels, info, palette):
        self.texels = texels
        self.info = info
        self.palette = palette

    def texture_byte(self, address):
        if 0 <= address < len(self.texels):
            return self.texels[address]
        return 0

    def texture_half(self, address):
        address &= ~1
        if address + 1 < len(self.texels):
            return self.texels[address] | (self.texels[address + 1] << 8)
        return 0

    def palette_color(self, address):
        address &= ~1
        if address + 1 < len(self.palette):
            return self.palette[address] | (self.palette[address + 1] << 8)
        return 0

    def info_half(self, address):
        address &= ~1
        if address + 1 < len(self.info):
            return self.info[address] | (self.info[address + 1] << 8)
        return 0


def decode(texture, palette_base=0, alpha0=31):
    """Decode one texture to RGBA8 (row major, 4 bytes per texel)."""
    width, height, fmt = texture.width, texture.height, texture.fmt
    if fmt <= 0:
        return None
    vram = FlatVram(texture.texels, texture.info, texture.palette)
    rgba = bytearray(width * height * 4)
    palette_base = palette_base & 0xFFFF

    for t in range(height):
        for s in range(width):
            color, alpha = lookup(vram, fmt, palette_base, alpha0, s, t, width)
            off = ((t * width) + s) * 4
            rgba[off] = expand5(color & 0x1F)
            rgba[off + 1] = expand5((color >> 5) & 0x1F)
            rgba[off + 2] = expand5((color >> 10) & 0x1F)
            rgba[off + 3] = expand5(alpha & 0x1F)
    return bytes(rgba)


def lookup(vram, fmt, palette_base, alpha0, s, t, width):
    """Port of VramTextureDumper.Lookup (wrap/clamp omitted: in range)."""
    texel = (t * width) + s
    color, alpha = 0, alpha0

    if fmt == 1:                                   # A3I5: 5 bit index + 3 bit a
        value = vram.texture_byte(texel)
        color = vram.palette_color((palette_base << 4) + ((value & 0x1F) << 1))
        alpha = ((value >> 3) & 0x1C) + (value >> 6)
        return color, alpha

    if fmt == 2:                                   # 4 colours, 2bpp
        value = (vram.texture_byte(texel >> 2) >> ((s & 3) << 1)) & 3
        color = vram.palette_color((palette_base << 3) + (value << 1))
        alpha = alpha0 if value == 0 else 31
        return color, alpha

    if fmt == 3:                                   # 16 colours, 4bpp
        value = (vram.texture_byte(texel >> 1) >> ((s & 1) * 4)) & 0xF
        color = vram.palette_color((palette_base << 4) + (value << 1))
        alpha = alpha0 if value == 0 else 31
        return color, alpha

    if fmt == 4:                                   # 256 colours, 8bpp
        value = vram.texture_byte(texel)
        color = vram.palette_color((palette_base << 4) + (value << 1))
        alpha = alpha0 if value == 0 else 31
        return color, alpha

    if fmt == 5:                                   # 4x4 compressed
        # VERIFIED: 0 differing bytes against battle_3d_dump/ on all 4 layers.
        address = ((t & 0x3FC) * (width >> 2)) + (s & 0x3FC) + (t & 3)
        value = (vram.texture_byte(address) >> ((s & 3) * 2)) & 3
        # The live reader takes slot1 = 0x20000 + ((address & 0x1FFFC) >> 1);
        # texture relative that is exactly texel_offset / 2, i.e. 2 bytes per
        # 4x4 block -- the TX4I plane.
        palette_info = vram.info_half(address >> 1)
        palette = (palette_base << 4) + ((palette_info & 0x3FFF) << 2)
        mode = palette_info >> 14
        alpha = 31
        if value == 0:
            color = vram.palette_color(palette)
        elif value == 1:
            color = vram.palette_color(palette + 2)
        elif value == 2:
            if mode == 1:
                color = mix(vram.palette_color(palette),
                            vram.palette_color(palette + 2), 1, 1, 1)
            elif mode == 3:
                color = mix(vram.palette_color(palette),
                            vram.palette_color(palette + 2), 5, 3, 3)
            else:
                color = vram.palette_color(palette + 4)
        else:
            if mode == 2:
                color = vram.palette_color(palette + 6)
            elif mode == 3:
                color = mix(vram.palette_color(palette),
                            vram.palette_color(palette + 2), 3, 5, 3)
            else:
                color, alpha = 0, 0
        return color, alpha

    if fmt == 6:                                   # A5I3: 3 bit index + 5 bit a
        value = vram.texture_byte(texel)
        color = vram.palette_color((palette_base << 4) + ((value & 7) << 1))
        alpha = value >> 3
        return color, alpha

    # fmt 7: direct colour, bit 15 is the alpha key
    color = vram.texture_half(texel << 1)
    alpha = 31 if (color & 0x8000) else 0
    return color, alpha


# --------------------------------------------------------------------------
# PNG writer (zlib + struct only)
# --------------------------------------------------------------------------

def write_png(path, width, height, rgba):
    raw = bytearray()
    stride = width * 4
    for y in range(height):
        raw.append(0)                                    # filter type: none
        raw += rgba[y * stride:(y + 1) * stride]

    def chunk(tag, payload):
        return (struct.pack(">I", len(payload)) + tag + payload +
                struct.pack(">I", zlib.crc32(tag + payload) & 0xFFFFFFFF))

    png = (b"\x89PNG\r\n\x1a\n" +
           chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)) +
           chunk(b"IDAT", zlib.compress(bytes(raw), 9)) +
           chunk(b"IEND", b""))
    with open(path, "wb") as fh:
        fh.write(png)
    return len(png)


def read_png_rgba(path):
    """Minimal PNG reader used only by --reference verification."""
    raw = open(path, "rb").read()
    if raw[:8] != b"\x89PNG\r\n\x1a\n":
        return None
    pos, idat, width, height, depth, ctype = 8, b"", 0, 0, 0, 0
    while pos + 12 <= len(raw):
        length = struct.unpack_from(">I", raw, pos)[0]
        tag = raw[pos + 4:pos + 8]
        data = raw[pos + 8:pos + 8 + length]
        if tag == b"IHDR":
            width, height, depth, ctype = struct.unpack_from(">IIBB", data, 0)
        elif tag == b"IDAT":
            idat += data
        elif tag == b"IEND":
            break
        pos += 12 + length
    if not idat:
        return None
    dec = zlib.decompress(idat)
    channels = {0: 1, 2: 3, 4: 2, 6: 4}.get(ctype)
    if channels is None or depth != 8:
        return None
    stride = width * channels
    out = bytearray()
    prev = bytearray(stride)
    p = 0
    for _y in range(height):
        ftype = dec[p]
        p += 1
        line = bytearray(dec[p:p + stride])
        p += stride
        if ftype == 1:
            for i in range(channels, stride):
                line[i] = (line[i] + line[i - channels]) & 0xFF
        elif ftype == 2:
            for i in range(stride):
                line[i] = (line[i] + prev[i]) & 0xFF
        elif ftype == 3:
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                line[i] = (line[i] + ((a + prev[i]) >> 1)) & 0xFF
        elif ftype == 4:
            for i in range(stride):
                a = line[i - channels] if i >= channels else 0
                b = prev[i]
                c = prev[i - channels] if i >= channels else 0
                pa, pb, pc = abs(b - c), abs(a - c), abs(a + b - 2 * c)
                pred = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                line[i] = (line[i] + pred) & 0xFF
        out += line
        prev = line
    if channels != 4:
        rgba = bytearray()
        for i in range(width * height):
            px = out[i * channels:(i + 1) * channels]
            if channels == 3:
                rgba += px + b"\xFF"
            else:
                rgba += bytes((px[0], px[0], px[0], px[1]))
        out = rgba
    return width, height, bytes(out)


# --------------------------------------------------------------------------
# pack discovery
# --------------------------------------------------------------------------

def is_background_stack(texs):
    """True when `texs` is the verified four-layer background stack."""
    if len(texs) != len(BACKGROUND_STACK):
        return False
    for tex, (w, h) in zip(texs, BACKGROUND_STACK):
        if (tex.width, tex.height) != (w, h):
            return False
        if tex.fmt != 5:
            return False
        if len(tex.texels) != (w * h) // 4:
            return False
        if len(tex.info) * 2 != len(tex.texels):
            return False
    return True


def find_battle_bg_pack(rom, fat):
    """Return (Pack, first_layer_index) for the battle-background archive."""
    for start, end in fat:
        pack = Pack(rom.data, start, end)
        if not pack.entries:
            continue
        # Cheap filter first: a background archive must have >= 4 entries.
        if pack.count < len(BACKGROUND_STACK):
            continue
        # Try every entry as a potential stack start; stop at the first hit.
        for index in range(pack.count - len(BACKGROUND_STACK) + 1):
            texs = []
            ok = True
            for k in range(len(BACKGROUND_STACK)):
                tex = read_texture(pack, rom.data, index + k)
                if tex is None:
                    ok = False
                    break
                texs.append(tex)
            if ok and is_background_stack(texs):
                return pack, index
    return None, -1


# --------------------------------------------------------------------------
# main
# --------------------------------------------------------------------------

def main():
    ap = argparse.ArgumentParser(
        description="Export only the MM3 battle-background texture pack "
                    "(NDS fmt 1..7, lossless, scene folders).")
    ap.add_argument("--rom", required=True, help="path to mm3.nds")
    ap.add_argument("--out", required=True, help="output directory")
    ap.add_argument("--limit", type=int, default=0,
                    help="export at most N background scenes (0 = all)")
    ap.add_argument("--group-size", type=int, default=4,
                    help="textures per background scene (default 4)")
    ap.add_argument("--reference", default="",
                    help="optional battle_3d_dump directory; when given the "
                         "first scene is compared byte by byte")
    ap.add_argument("--quiet", action="store_true")
    args = ap.parse_args()

    rom = Rom(args.rom)
    hdr = rom.header()
    fat = rom.fat()
    if not args.quiet:
        print("ROM   : %s" % args.rom, flush=True)
        print("title : %s [%s]" % (hdr["title"], hdr["gamecode"]), flush=True)
        print("FAT   : %d files" % len(fat), flush=True)

    pack, start_index = find_battle_bg_pack(rom, fat)
    if pack is None:
        raise SystemExit("battle-background texture pack not found in %s"
                         % args.rom)

    if not args.quiet:
        print("pack  : file 0x%06X..0x%06X (%d entries), background stack "
              "starts at entry %d"
              % (pack.start, pack.end, pack.count, start_index), flush=True)

    os.makedirs(args.out, exist_ok=True)

    group = max(1, args.group_size)
    index_records = []
    scenes = 0
    written = 0
    skipped = 0
    limit = args.limit if args.limit > 0 else 0

    for base in range(start_index, pack.count - group + 1, group):
        if limit and scenes >= limit:
            break
        textures = []
        for k in range(group):
            tex = read_texture(pack, rom.data, base + k)
            if tex is None or tex.fmt <= 0:
                break
            textures.append(tex)
        if len(textures) != group:
            skipped += 1
            continue

        scenes += 1
        scene_dir = os.path.join(args.out, "scene_%03d" % scenes)
        os.makedirs(scene_dir, exist_ok=True)

        # Layer addresses: the engine uploads a scene contiguously from 0x800.
        vram_ofs = VRAM_BASE
        for layer, tex in enumerate(textures):
            if vram_ofs >= TEXTURE_VRAM_LIMIT:
                vram_ofs = VRAM_BASE
            rgba = decode(tex)
            if rgba is None:
                vram_ofs += len(tex.texels)
                continue
            part = "tex_%X" % vram_ofs
            rel = os.path.join("scene_%03d" % scenes,
                               "%s_%dx%d.png" % (part, tex.width, tex.height))
            write_png(os.path.join(args.out, rel), tex.width, tex.height, rgba)
            written += 1
            role = (LAYER_ROLES[layer] if layer < len(LAYER_ROLES)
                    else "layer%d" % (layer + 1))
            index_records.append({
                "sceneIdx": scenes,
                "part": part,
                "role": role,
                "w": tex.width,
                "h": tex.height,
                "fmt": tex.fmt,
                "texHash": fnv1a64(tex.texels),
                "vramOfs": vram_ofs,
                "entry": base + layer,
                "packEntryOffset": tex.entry_offset,
                "texelBytes": len(tex.texels),
                "infoBytes": len(tex.info),
                "paletteBytes": len(tex.palette),
                "codec": tex.codec,
                "pngPath": rel.replace(os.sep, "/"),
            })
            vram_ofs += len(tex.texels)

    index = {
        "rom": args.rom,
        "romTitle": hdr["title"],
        "gamecode": hdr["gamecode"],
        "packStart": pack.start,
        "packEnd": pack.end,
        "packEntryCount": pack.count,
        "backgroundStackStart": start_index,
        "groupSize": group,
        "scenes": scenes,
        "textures": written,
        "vramBase": VRAM_BASE,
        "decoder": "port of runtime/NDSRenderer/VramTextureDumper.cs",
        "notes": [
            "Only the battle-background texture archive is exported; item, "
            "monster, tank and field-map packs are never opened for output.",
            "fmt is recovered from payload geometry because TXIF's format word "
            "is always 0 in this build (fmt 5 = 4x4 compressed, info plane = "
            "texel size / 2).",
            "Layer VRAM addresses accumulate from 0x800 in pack order, which "
            "reproduces the verified BGB001 dump (0x800/0x4800/0x5000/0x5400).",
        ],
        "textures_list": index_records,
    }
    with open(os.path.join(args.out, "index.json"), "w", encoding="utf-8") as fh:
        json.dump(index, fh, indent=2)

    print("pack  : 0x%06X..0x%06X entries=%d stackStart=%d"
          % (pack.start, pack.end, pack.count, start_index))
    print("scenes: %d  textures: %d  skipped_groups: %d"
          % (scenes, written, skipped))
    print("index : %s" % os.path.join(args.out, "index.json"))

    if args.reference and index_records:
        verify(args.reference, args.out, index)

    return 0


def verify(reference_dir, out_dir, index):
    """Byte-compare the first exported scene against the verified dump."""
    print("verify: comparing scene_001 against %s" % reference_dir)
    first = [r for r in index["textures_list"] if r["sceneIdx"] == 1]
    bad = 0
    for rec in first:
        ref_path = os.path.join(reference_dir,
                                "%s_%dx%d.png" % (rec["part"], rec["w"],
                                                  rec["h"]))
        got_path = os.path.join(out_dir, rec["pngPath"].replace("/", os.sep))
        if not os.path.exists(ref_path):
            print("  %-22s reference missing" % os.path.basename(ref_path))
            bad += 1
            continue
        ref = read_png_rgba(ref_path)
        got = read_png_rgba(got_path)
        if ref is None or got is None:
            print("  %-22s unreadable PNG" % os.path.basename(ref_path))
            bad += 1
            continue
        if ref[0] != got[0] or ref[1] != got[1]:
            print("  %-22s size mismatch %dx%d vs %dx%d"
                  % (os.path.basename(ref_path), ref[0], ref[1],
                     got[0], got[1]))
            bad += 1
            continue
        diffs = sum(1 for a, b in zip(ref[2], got[2]) if a != b)
        status = "IDENTICAL" if diffs == 0 else "%d byte diffs" % diffs
        if diffs:
            bad += 1
        print("  %-22s %dx%d  %s"
              % (os.path.basename(ref_path), ref[0], ref[1], status))
    print("verify: %s" % ("all layers identical" if bad == 0
                          else "%d layer(s) differed" % bad))


if __name__ == "__main__":
    raise SystemExit(main())
