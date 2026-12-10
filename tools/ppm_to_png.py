"""Converts a binary PPM (P6, maxval 255) to PNG with the standard library only, for looking at Webcam's output.

Usage: python -I tools/ppm_to_png.py in.ppm out.png
"""
import struct, sys, zlib
from pathlib import Path


def read_ppm(data):
    """(width, height, rgb bytes) of a P6 image; ValueError if it isn't one."""
    fields, at = [], 2
    if data[:2] != b"P6":
        raise ValueError("not a binary PPM (P6)")
    while len(fields) < 3:
        while data[at:at + 1].isspace():
            at += 1
        if data[at:at + 1] == b"#":
            at = data.index(b"\n", at) + 1
            continue
        start = at
        while data[at:at + 1].isdigit():
            at += 1
        if at == start:
            raise ValueError("bad PPM header")
        fields.append(int(data[start:at]))
    width, height, maxval = fields
    if maxval != 255 or width <= 0 or height <= 0:
        raise ValueError(f"unsupported PPM: {width}x{height} maxval {maxval}")
    pixels = data[at + 1:at + 1 + width * height * 3]
    if len(pixels) != width * height * 3:
        raise ValueError(f"PPM truncated: {len(pixels)} of {width * height * 3} pixel bytes")
    return width, height, pixels


def png(width, height, rgb):
    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))
    stride = width * 3
    raw = b"".join(b"\0" + rgb[y * stride:(y + 1) * stride] for y in range(height))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


def main():
    if len(sys.argv) != 3:
        print(__doc__.strip(), file=sys.stderr)
        return 2
    width, height, rgb = read_ppm(Path(sys.argv[1]).read_bytes())
    Path(sys.argv[2]).write_bytes(png(width, height, rgb))
    print(f"{width}x{height} -> {sys.argv[2]}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
