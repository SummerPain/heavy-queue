"""Draws load.ico, the Load panel's icon: a gauge. No libraries. python make_icon.py"""
import math, struct, zlib
from pathlib import Path


def pixel(x, y):
    """Colour at x, y in -1..1; the dial opens downwards."""
    r, a = math.hypot(x, y + 0.02), math.degrees(math.atan2(x, -(y + 0.02)))   # a: 0 at the top, clockwise positive
    if 0.62 < r < 0.9 and abs(a) < 130:
        return (242, 163, 58, 255) if a < 45 else (92, 100, 118, 255)
    along, aside = x * math.sin(math.radians(45)) - y * math.cos(math.radians(45)), x * math.cos(math.radians(45)) + y * math.sin(math.radians(45))
    if r < 0.17 or (0 < along < 0.56 and abs(aside) < 0.09 - 0.06 * along):
        return (240, 242, 246, 255)
    return (0, 0, 0, 0)


def png(n, fine=4):
    rows = b""
    for py in range(n):
        rows += b"\0"
        for px in range(n):
            s = [pixel((px + (i + .5) / fine) / n * 2 - 1, (py + (j + .5) / fine) / n * 2 - 1) for i in range(fine) for j in range(fine)]
            a = sum(c[3] for c in s)
            rows += bytes([round(sum(c[k] * c[3] for c in s) / a) if a else 0 for k in range(3)] + [round(a / len(s))])
    part = lambda kind, data: struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    return b"\x89PNG\r\n\x1a\n" + part(b"IHDR", struct.pack(">IIBBBBB", n, n, 8, 6, 0, 0, 0)) + part(b"IDAT", zlib.compress(rows, 9)) + part(b"IEND", b"")


sizes = [16, 24, 32, 48, 128]
pictures = [png(n) for n in sizes]
at, head = 6 + 16 * len(sizes), struct.pack("<HHH", 0, 1, len(sizes))
for n, p in zip(sizes, pictures):
    head += struct.pack("<BBBBHHII", n, n, 0, 0, 1, 32, len(p), at)
    at += len(p)
Path(__file__).with_name("load.ico").write_bytes(head + b"".join(pictures))
