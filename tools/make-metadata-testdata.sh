#!/bin/sh
# Metadata and mux corpus, into testdata/metadata. Run by make-testdata.sh (needs its testdata/bin tools, src/ and
# encode/ sources); builds webpmux into testdata/bin if it's missing.
#   tools/make-metadata-testdata.sh /path/to/libwebp
# - PNGs carrying an ICC profile (iCCP), EXIF (eXIf, or a "Raw profile type exif" tEXt) and XMP (iTXt), written by
#   make-metadata-png.py from the encode/ PAMs, with the raw payloads beside them (<set>.icc/.exif/.xmp). The ICC
#   profiles come from macOS's ColorSync folder: local corpus only, never committed.
# - cases.txt: name|png set|PAM source|cwebp args. <name>.webp is cwebp's output from <set>.png.
# - webpmux -set/-strip/-frame outputs (mux_*.webp), and conf/<name>.webp: every conformance file after
#   webpmux -set exif (missing where webpmux refuses the file).
set -e
LIBWEBP=${1:?usage: $0 /path/to/libwebp}
ROOT=$(cd "$(dirname "$0")/.." && pwd)
OUT="$ROOT/testdata"
BIN="$OUT/bin"
SRC="$OUT/src"
E="$OUT/encode"
M="$OUT/metadata"

# webpmux, built as make-testdata.sh builds the other tools (-ffp-contract=off), in its own copy of libwebp.
if [ ! -x "$BIN/webpmux" ]; then
  B="$OUT/build-webpmux"
  rm -rf "$B" && mkdir -p "$B"
  (cd "$LIBWEBP" && tar cf - --exclude .git .) | (cd "$B" && tar xf -)
  PNGPREFIX=$(brew --prefix 2>/dev/null || echo /usr/local)
  # x86: no AVX2 - makefile.unix doesn't build libwebp's *_avx2.c files, and some compilers enable AVX2 by default.
  case $(uname -m) in x86_64|amd64|i?86) SIMDFLAGS=-mno-avx2 ;; *) SIMDFLAGS= ;; esac
  (cd "$B" && make -f makefile.unix -j8 examples/webpmux \
     EXTRA_FLAGS="-DWEBP_HAVE_PNG -ffp-contract=off $SIMDFLAGS -I$PNGPREFIX/include -L$PNGPREFIX/lib" PNG_LIBS="-lpng -lz" >/dev/null 2>&1)
  cp "$B/examples/webpmux" "$BIN/"
fi

rm -rf "$M"; mkdir -p "$M/conf"
# Two made-up but valid ICC profiles of different sizes (the same on every OS).
ICC1="$M/test_display.icc"; python3 -I "$ROOT/tools/make-icc.py" "$ICC1" 536 "WebPSharp test display"
ICC2="$M/test_rgb.icc";     python3 -I "$ROOT/tools/make-icc.py" "$ICC2" 1992 "WebPSharp test RGB"
png() { python3 -I "$ROOT/tools/make-metadata-png.py" "$E/$2.pam" "$M/$1" "$3" "$4" "$5" "$6"; }
#   set          PAM        ICC      EXIF size/mode  XMP size
png photo_meta   photo      "$ICC1"  210 exif        1200
png alpha_meta   alpha      "$ICC2"  210 exif        1200
png odd_meta     photo_odd  "$ICC1"  101 exif        333
png rawexif_meta grid       -        57  raw         0
png xmponly_meta one        -        0   -           501

cat > "$M/cases.txt" <<'CASES'
lossy_all|photo_meta|photo|-metadata all
lossy_icc|photo_meta|photo|-metadata icc
lossy_exif|photo_meta|photo|-metadata exif
lossy_xmp|photo_meta|photo|-metadata xmp
lossy_exif_xmp|photo_meta|photo|-metadata exif,xmp
lossy_none|photo_meta|photo|-metadata none
lossy_alpha_all|alpha_meta|alpha|-metadata all -q 60
lossy_alpha_icc|alpha_meta|alpha|-metadata icc
lossless_all|photo_meta|photo|-metadata all -lossless
lossless_xmp|photo_meta|photo|-metadata xmp -lossless -z 2
lossless_alpha_all|alpha_meta|alpha|-metadata all -lossless
lossless_alpha_exif|alpha_meta|alpha|-metadata exif -lossless -exact
lossy_odd_all|odd_meta|photo_odd|-metadata all
lossless_odd_all|odd_meta|photo_odd|-metadata all -lossless
lossy_rawexif|rawexif_meta|grid|-metadata all -q 40
lossy_one_xmp|xmponly_meta|one|-metadata all
lossless_one_xmp|xmponly_meta|one|-metadata all -lossless
CASES
while IFS='|' read -r name set source args; do
  [ -n "$name" ] || continue
  "$BIN/cwebp" -quiet $args "$M/$set.png" -o "$M/$name.webp" || echo "cwebp failed: $name"
done < "$M/cases.txt"

# webpmux. The tests rebuild each of these with WebPMux / WebPMetadata.Apply (MuxTests.cs lists them).
G="$OUT/generated"
mux() { out=$1; shift; "$BIN/webpmux" "$@" -o "$M/$out.webp" >/dev/null 2>&1 || echo "webpmux failed: $out"; }
mux mux_set_icc_lossy       -set icc "$M/photo_meta.icc" "$G/photo_q50.webp"
mux mux_set_exif_lossless   -set exif "$M/odd_meta.exif" "$G/grid_lossless.webp"
mux mux_set_xmp_alpha       -set xmp "$M/odd_meta.xmp" "$G/alpha_q50.webp"
mux mux_set_xmp_anim        -set xmp "$M/xmponly_meta.xmp" "$G/anim_lossy.webp"
mux mux_set_icc_anim_alpha  -set icc "$M/alpha_meta.icc" "$G/anim_lossless_alpha.webp"
mux mux_set_icc_replace     -set icc "$M/alpha_meta.icc" "$M/lossy_all.webp"
mux mux_strip_icc           -strip icc "$M/lossy_all.webp"
mux mux_strip_icc_exif      -strip exif "$M/mux_strip_icc.webp"
mux mux_strip_all           -strip xmp "$M/mux_strip_icc_exif.webp"
mux mux_strip_exif_alpha    -strip exif "$M/lossless_alpha_all.webp"
mux mux_strip_xmp_odd       -strip xmp "$M/lossy_odd_all.webp"
mux mux_set_loop            -set loop 7 "$G/anim_lossless_alpha.webp"
mux mux_frames -frame "$SRC/f0.webp" +100 -frame "$SRC/f1.webp" +50+11+21 -frame "$SRC/a0.webp" +80+0+0+1-b \
               -frame "$SRC/a1.webp" +40+30+20+0+b -loop 5 -bgcolor 255,10,20,30
mux mux_frames_single -frame "$SRC/f0.webp" +100 -loop 3
mux mux_frames_lossless -frame "$SRC/a2.webp" +10 -frame "$SRC/a3.webp" +20+2+2+1+b

for f in "$OUT"/conformance/*.webp; do
  n=$(basename "$f" .webp)
  "$BIN/webpmux" -set exif "$M/rawexif_meta.exif" "$f" -o "$M/conf/$n.webp" >/dev/null 2>&1 || rm -f "$M/conf/$n.webp"
done
echo "metadata corpus: $(ls "$M"/*.webp | wc -l) files, $(ls "$M"/conf/*.webp | wc -l) conformance re-muxes"
