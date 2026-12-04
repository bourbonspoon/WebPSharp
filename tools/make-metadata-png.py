#!/usr/bin/env python3
# Writes a PNG carrying metadata for the cwebp -metadata corpus (tools/make-metadata-testdata.sh), stdlib only.
#   python3 -I make-metadata-png.py SOURCE.pam OUT_PREFIX ICC_FILE|- EXIF_SIZE EXIF_MODE XMP_SIZE
# Writes OUT_PREFIX.png (RGBA, same pixels as the PAM) plus the exact payloads cwebp should extract:
# OUT_PREFIX.icc (from iCCP), OUT_PREFIX.exif (eXIf, or a "Raw profile type exif" tEXt chunk when EXIF_MODE is
# "raw"), OUT_PREFIX.xmp (iTXt "XML:com.adobe.xmp"). A size of 0 (or ICC "-") leaves that one out.
import struct
import sys
import zlib


def read_pam(path):
    with open(path, "rb") as f:
        data = f.read()
    header_end = data.index(b"ENDHDR\n") + len(b"ENDHDR\n")
    fields = {}
    for line in data[:header_end].decode("ascii").splitlines():
        parts = line.split()
        if len(parts) == 2:
            fields[parts[0]] = parts[1]
    w, h, depth = int(fields["WIDTH"]), int(fields["HEIGHT"]), int(fields["DEPTH"])
    if depth != 4 or fields.get("MAXVAL") != "255":
        raise SystemExit("expected an 8-bit RGBA PAM: " + path)
    return w, h, data[header_end:header_end + w * h * 4]


def chunk(tag, payload):
    body = tag + payload
    return struct.pack(">I", len(payload)) + body + struct.pack(">I", zlib.crc32(body) & 0xffffffff)


def filler(size, seed):
    # Deterministic, non-repeating bytes (a tiny LCG), so every run makes the same files.
    out = bytearray()
    x = seed
    while len(out) < size:
        x = (x * 1103515245 + 12345) & 0x7fffffff
        out.append((x >> 16) & 0xff)
    return bytes(out)


def make_exif(size):
    # Big-endian TIFF header (libpng's eXIf check wants "MM" or "II"), then filler.
    head = b"MM\x00\x2a\x00\x00\x00\x08"
    return (head + filler(size, 7))[:size] if size >= len(head) else head[:size]


def make_xmp(size):
    head = (b'<?xpacket begin="\xef\xbb\xbf" id="W5M0MpCehiHzreSzNTczkc9d"?>'
            b'<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">'
            b'<rdf:Description rdf:about="" xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>WebPSharp</dc:title>'
            b'</rdf:Description></rdf:RDF></x:xmpmeta>')
    tail = b'<?xpacket end="w"?>'
    pad = size - len(head) - len(tail)
    if pad < 0:
        raise SystemExit("XMP size too small: %d" % size)
    return head + b" " * pad + tail


def raw_profile(name, data):
    # ImageMagick's format: "\n<name>\n<length %8lu>\n<hex, 72 chars a line>\n".
    hexs = data.hex()
    lines = "\n".join(hexs[i:i + 72] for i in range(0, len(hexs), 72))
    return ("\n%s\n%8d\n%s\n" % (name, len(data), lines)).encode("ascii")


def main():
    if len(sys.argv) != 7:
        raise SystemExit(__doc__ if __doc__ else "usage: SOURCE.pam OUT_PREFIX ICC|- EXIF_SIZE EXIF_MODE XMP_SIZE")
    pam, prefix, icc_path, exif_size, exif_mode, xmp_size = sys.argv[1:]
    w, h, rgba = read_pam(pam)
    exif_size, xmp_size = int(exif_size), int(xmp_size)

    png = [b"\x89PNG\r\n\x1a\n", chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))]
    if icc_path != "-":
        with open(icc_path, "rb") as f:
            icc = f.read()
        png.append(chunk(b"iCCP", b"ICC Profile\x00\x00" + zlib.compress(icc, 9)))
        with open(prefix + ".icc", "wb") as f:
            f.write(icc)
    if exif_size > 0:
        exif = make_exif(exif_size)
        if exif_mode == "raw":
            png.append(chunk(b"tEXt", b"Raw profile type exif\x00" + raw_profile("exif", exif)))
        else:
            png.append(chunk(b"eXIf", exif))
        with open(prefix + ".exif", "wb") as f:
            f.write(exif)
    if xmp_size > 0:
        xmp = make_xmp(xmp_size)
        png.append(chunk(b"iTXt", b"XML:com.adobe.xmp\x00\x00\x00\x00\x00" + xmp))
        with open(prefix + ".xmp", "wb") as f:
            f.write(xmp)
    stride = w * 4
    raw = b"".join(b"\x00" + rgba[y * stride:(y + 1) * stride] for y in range(h))
    png.append(chunk(b"IDAT", zlib.compress(raw, 6)))
    png.append(chunk(b"IEND", b""))
    with open(prefix + ".png", "wb") as f:
        f.write(b"".join(png))


main()
