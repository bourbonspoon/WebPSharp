#!/bin/sh
# Builds libwebp's reference tools and a test corpus with reference decodes, into ./testdata (gitignored).
#   tools/make-testdata.sh /path/to/libwebp
# Needs: a C compiler, make, git, libpng (Homebrew: brew install libpng).
# Every .webp gets <name>.pam (dwebp's RGBA output, the reference) and, if lossy, <name>.nofancy.pam.
# Every animated .webp gets <name>.frames/dump_NNNN.pam (anim_dump's composited frames).
set -e
LIBWEBP=${1:?usage: $0 /path/to/libwebp}
ROOT=$(cd "$(dirname "$0")/.." && pwd)
OUT="$ROOT/testdata"
mkdir -p "$OUT/bin" "$OUT/generated"

# 1. Reference tools, built from a copy so the libwebp checkout stays clean.
if [ ! -x "$OUT/bin/dwebp" ]; then
  rm -rf "$OUT/build" && mkdir -p "$OUT/build"
  (cd "$LIBWEBP" && tar cf - --exclude .git .) | (cd "$OUT/build" && tar xf -)
  PNGPREFIX=$(brew --prefix 2>/dev/null || echo /usr/local)
  (cd "$OUT/build" && make -f makefile.unix -j8 examples/dwebp examples/cwebp examples/img2webp examples/anim_dump examples/webpinfo \
     EXTRA_FLAGS="-DWEBP_HAVE_PNG -I$PNGPREFIX/include -L$PNGPREFIX/lib" PNG_LIBS="-lpng -lz" >/dev/null)
  for t in dwebp cwebp img2webp anim_dump webpinfo; do cp "$OUT/build/examples/$t" "$OUT/bin/"; done
fi
BIN="$OUT/bin"

# 2. Google's conformance corpus.
[ -d "$OUT/conformance" ] || git clone --depth 1 https://chromium.googlesource.com/webm/libwebp-test-data "$OUT/conformance"

# 3. Generated files covering encoder options the corpus doesn't.
G="$OUT/generated"
SRC="$OUT/src"; mkdir -p "$SRC"
"$BIN/dwebp" -quiet "$OUT/conformance/bryce.webp" -o "$SRC/photo.png"
"$BIN/dwebp" -quiet "$OUT/conformance/lossy_alpha1.webp" -o "$SRC/alpha1.png"
"$BIN/dwebp" -quiet "$OUT/conformance/lossless_big_random_alpha.webp" -o "$SRC/noise.png"
cp "$OUT/conformance/peak.png" "$OUT/conformance/grid.png" "$SRC/"
gen() { name=$1; shift; "$BIN/cwebp" -quiet "$@" -o "$G/$name.webp"; }
gen photo_q0 -q 0 "$SRC/photo.png"
gen photo_q50 -q 50 "$SRC/photo.png"
gen photo_q95 -q 95 "$SRC/photo.png"
gen photo_q100_m6 -q 100 -m 6 "$SRC/photo.png"
gen photo_sharp -q 75 -sharp_yuv "$SRC/photo.png"
gen photo_f0 -q 70 -f 0 "$SRC/photo.png"
gen photo_f100_sharp7 -q 70 -f 100 -sharpness 7 "$SRC/photo.png"
gen photo_simple -q 70 -nostrong "$SRC/photo.png"
gen photo_seg1 -q 70 -segments 1 "$SRC/photo.png"
gen photo_part3 -q 70 -partition_limit 50 -pass 4 "$SRC/photo.png"
gen photo_odd -q 80 -crop 3 5 333 217 "$SRC/photo.png"
gen photo_tiny -q 80 -resize 7 3 "$SRC/photo.png"
gen photo_lossless -lossless "$SRC/photo.png"
gen photo_lossless_z0 -lossless -z 0 "$SRC/photo.png"
gen photo_lossless_z9 -lossless -z 9 "$SRC/photo.png"
gen photo_near60 -near_lossless 60 "$SRC/photo.png"
gen alpha_q50 -q 50 "$SRC/alpha1.png"
gen alpha_aq20_best -q 80 -alpha_q 20 -alpha_filter best "$SRC/alpha1.png"
gen alpha_none_raw -q 80 -alpha_filter none -alpha_method 0 "$SRC/alpha1.png"
gen alpha_fast -q 80 -alpha_filter fast "$SRC/alpha1.png"
gen alpha_exact_lossless -lossless -exact "$SRC/alpha1.png"
gen alpha_lossless_z9 -lossless -z 9 "$SRC/alpha1.png"
gen noise_lossless -lossless "$SRC/noise.png"
gen noise_lossy -q 90 "$SRC/noise.png"
gen peak_lossless_m0 -lossless -m 0 "$SRC/peak.png"
gen grid_lossless -lossless "$SRC/grid.png"
gen grid_lossy -q 60 "$SRC/grid.png"
gen grid_odd_lossless -lossless -crop 1 1 13 7 "$SRC/grid.png"

# Animations: frames from cropped/shifted stills, mixed lossy and lossless.
for i in 0 1 2 3; do
  "$BIN/cwebp" -quiet -q 80 -crop $((i*20)) $((i*10)) 200 150 "$SRC/photo.png" -o "$SRC/f$i.webp"
  "$BIN/cwebp" -quiet -lossless -crop $((i*7)) 0 128 96 "$SRC/alpha1.png" -o "$SRC/a$i.webp"
done
"$BIN/img2webp" -loop 0 -lossy -q 70 -d 80 "$SRC/f0.webp" "$SRC/f1.webp" "$SRC/f2.webp" "$SRC/f3.webp" -o "$G/anim_lossy.webp" >/dev/null
"$BIN/img2webp" -loop 2 -lossless -d 50 "$SRC/a0.webp" "$SRC/a1.webp" "$SRC/a2.webp" "$SRC/a3.webp" -o "$G/anim_lossless_alpha.webp" >/dev/null
"$BIN/img2webp" -mixed -d 100 "$SRC/f0.webp" "$SRC/f1.webp" -lossless "$SRC/f2.webp" -lossy -q 30 "$SRC/f3.webp" -o "$G/anim_mixed.webp" >/dev/null

# 4. Reference decodes.
for f in "$OUT"/conformance/*.webp "$G"/*.webp; do
  base="${f%.webp}"
  if "$BIN/webpinfo" -quiet "$f" 2>/dev/null | grep -q . ; then :; fi
  if "$BIN/webpinfo" "$f" 2>/dev/null | grep -q "Animation: 1"; then
    rm -rf "$base.frames" && mkdir -p "$base.frames"
    "$BIN/anim_dump" -folder "$base.frames" -pam "$f" >/dev/null 2>&1 || echo "anim_dump failed: $f"
  else
    "$BIN/dwebp" -quiet -pam "$f" -o "$base.pam" 2>/dev/null || { echo "invalid (no ref): ${f##*/}"; continue; }
    if "$BIN/webpinfo" "$f" 2>/dev/null | grep -q "Format: Lossy"; then
      "$BIN/dwebp" -quiet -nofancy -pam "$f" -o "$base.nofancy.pam"
    fi
  fi
done
echo "testdata ready: $(ls "$OUT"/conformance/*.webp "$G"/*.webp | wc -l) files"
