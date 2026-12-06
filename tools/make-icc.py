# WebPSharp test tools: writes a small, deterministic, structurally valid ICC v2 RGB display profile of a given size,
# for the metadata tests (they only need real-looking ICC bytes that libpng accepts in an iCCP chunk).
#   python3 make-icc.py out.icc SIZE NAME
import struct, sys

out, size, name = sys.argv[1], int(sys.argv[2]), sys.argv[3].encode("ascii")
tag_off = 128 + 4 + 12
assert size >= tag_off + 12 + len(name) + 1 and size % 4 == 0, "size too small or not a multiple of 4"
desc_len = size - tag_off
header = bytearray(128)
struct.pack_into(">I", header, 0, size)          # profile size
header[4:8] = b"none"                           # preferred CMM
struct.pack_into(">I", header, 8, 0x02100000)    # version 2.1
header[12:16] = b"mntr"                         # display class
header[16:20] = b"RGB "                         # data colour space
header[20:24] = b"XYZ "                         # PCS
struct.pack_into(">6H", header, 24, 2026, 1, 1, 0, 0, 0)
header[36:40] = b"acsp"
struct.pack_into(">3i", header, 68, 63190, 65536, 54061)  # D50 illuminant, s15Fixed16
tags = struct.pack(">I4sII", 1, b"desc", tag_off, desc_len)
text = name + b"\0"
desc = b"desc" + bytes(4) + struct.pack(">I", len(text)) + text
desc += bytes((i * 37 + len(name)) & 0xFF for i in range(desc_len - len(desc)))  # deterministic filler
data = bytes(header) + tags + desc
assert len(data) == size
open(out, "wb").write(data)
