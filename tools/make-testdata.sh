#!/bin/sh
# Builds libwebp's reference tools and a test corpus with reference decodes, into ./testdata (gitignored).
#   tools/make-testdata.sh /path/to/libwebp
# Needs: a C compiler, make, git, python3, libpng (Homebrew: brew install libpng; Debian/Ubuntu: apt install libpng-dev).
# Runs on macOS and Linux (see .github/workflows/tests.yml).
# Every .webp gets <name>.pam (dwebp's RGBA output, the reference) and, if lossy, <name>.nofancy.pam.
# Every animated .webp gets <name>.frames/dump_NNNN.pam (anim_dump's composited frames).
set -e
LIBWEBP=${1:?usage: $0 /path/to/libwebp}
ROOT=$(cd "$(dirname "$0")/.." && pwd)
OUT="$ROOT/testdata"
mkdir -p "$OUT/bin" "$OUT/generated"

# 1. Reference tools, built from a copy so the libwebp checkout stays clean. -ffp-contract=off: no fused
#    multiply-add, so float maths rounds as C# (and x86 libwebp) does - the encoder corpus depends on it.
if [ ! -x "$OUT/bin/dwebp" ] || [ ! -x "$OUT/bin/cwebp" ]; then
  rm -rf "$OUT/build" && mkdir -p "$OUT/build"
  (cd "$LIBWEBP" && tar cf - --exclude .git .) | (cd "$OUT/build" && tar xf -)
  PNGPREFIX=$(brew --prefix 2>/dev/null || echo /usr/local)
  # x86: no AVX2 - makefile.unix doesn't build libwebp's *_avx2.c files, and some compilers enable AVX2 by default.
  case $(uname -m) in x86_64|amd64|i?86) SIMDFLAGS=-mno-avx2 ;; *) SIMDFLAGS= ;; esac
  (cd "$OUT/build" && make -f makefile.unix -j8 examples/dwebp examples/cwebp examples/img2webp examples/anim_dump examples/webpinfo \
     EXTRA_FLAGS="-DWEBP_HAVE_PNG -ffp-contract=off $SIMDFLAGS -I$PNGPREFIX/include -L$PNGPREFIX/lib" PNG_LIBS="-lpng -lz" >/dev/null)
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
# 5. Encoder corpus: PAM sources and cwebp's output for each case in encode/cases.txt
#    (name|source|cwebp args). The encoder must reproduce cwebp's bytes exactly.
E="$OUT/encode"; rm -rf "$E"; mkdir -p "$E"
src() { name=$1; shift; "$BIN/cwebp" -quiet -lossless -exact "$@" -o "$E/$name.tmp.webp" && "$BIN/dwebp" -quiet -pam "$E/$name.tmp.webp" -o "$E/$name.pam" && rm "$E/$name.tmp.webp"; }
src photo -crop 4000 600 512 384 "$SRC/photo.png"
src photo_odd -crop 1234 777 77 33 "$SRC/photo.png"
src alpha -crop 0 0 400 307 "$SRC/alpha1.png"
src noise -crop 100 100 256 200 "$SRC/noise.png"
src peak "$SRC/peak.png"
src grid "$SRC/grid.png"
src tiny -crop 50 50 3 2 "$SRC/photo.png"
src one -crop 9 9 1 1 "$SRC/alpha1.png"
cat > "$E/cases.txt" <<'CASES'
lossy_default|photo|
lossy_q0|photo|-q 0
lossy_q100|photo|-q 100
lossy_m0|photo|-q 50 -m 0
lossy_m1|photo|-q 50 -m 1
lossy_m2|photo|-q 50 -m 2
lossy_m3|photo|-q 50 -m 3
lossy_m5|photo|-q 50 -m 5
lossy_m6|photo|-q 50 -m 6
lossy_sns0|photo|-q 80 -sns 0
lossy_sns100|photo|-q 80 -sns 100
lossy_f0|photo|-q 80 -f 0
lossy_sharp5|photo|-q 80 -sharpness 5
lossy_simple|photo|-q 80 -nostrong
lossy_af|photo|-q 80 -af
lossy_seg1|photo|-q 80 -segments 1
lossy_seg2|photo|-q 80 -segments 2
lossy_pass6|photo|-q 80 -pass 6
lossy_size|photo|-size 12000
lossy_psnr|photo|-psnr 38
lossy_qrange|photo|-q 90 -qrange 20 60 -size 8000
lossy_plimit|photo|-q 90 -partition_limit 70
lossy_preset_photo|photo|-preset photo
lossy_preset_drawing|photo|-preset drawing
lossy_preset_text|photo|-preset text
lossy_preset_icon|grid|-preset icon
lossy_dither|photo|-q 60 -pre 2
lossy_smooth|photo|-q 60 -pre 1
lossy_jpeglike|photo|-jpeg_like
lossy_lowmem|photo|-q 80 -low_memory
lossy_sharpyuv|photo|-q 80 -sharp_yuv
lossy_odd|photo_odd|-q 70
lossy_tiny|tiny|-q 70
lossy_one|one|-q 70
lossy_peak|peak|-q 85 -m 6
lossy_grid|grid|-q 40
lossy_noise|noise|-q 75
lossy_alpha|alpha|-q 75
lossy_alpha_q50|alpha|-q 75 -alpha_q 50
lossy_alpha_q0|alpha|-q 75 -alpha_q 0
lossy_alpha_best|alpha|-q 75 -alpha_filter best
lossy_alpha_none|alpha|-q 75 -alpha_filter none
lossy_alpha_raw|alpha|-q 75 -alpha_method 0
lossy_alpha_exact|alpha|-q 75 -exact
lossy_alpha_m6|alpha|-q 75 -m 6 -alpha_filter best -alpha_q 80
lossless_default|photo|-lossless
lossless_z0|photo|-lossless -z 0
lossless_z1|photo|-lossless -z 1
lossless_z2|photo|-lossless -z 2
lossless_z3|photo|-lossless -z 3
lossless_z4|photo|-lossless -z 4
lossless_z5|photo|-lossless -z 5
lossless_z7|photo|-lossless -z 7
lossless_z8|photo|-lossless -z 8
lossless_z9|photo|-lossless -z 9
lossless_q0m0|photo|-lossless -q 0 -m 0
lossless_q100m6|peak|-lossless -q 100 -m 6
lossless_alpha|alpha|-lossless
lossless_alpha_exact|alpha|-lossless -exact
lossless_alpha_z9|alpha|-lossless -z 9
lossless_noise|noise|-lossless
lossless_grid|grid|-lossless
lossless_grid_z9|grid|-lossless -z 9
lossless_odd|photo_odd|-lossless
lossless_tiny|tiny|-lossless
lossless_one|one|-lossless
lossless_near60|photo|-near_lossless 60
lossless_near0|photo|-near_lossless 0
lossless_near40_alpha|alpha|-near_lossless 40
lossless_hint_photo|photo|-lossless -hint photo
lossless_hint_picture|photo|-lossless -hint picture
lossless_hint_graph|grid|-lossless -hint graph
lossless_lowmem|photo|-lossless -low_memory
CASES
while IFS='|' read -r name source args; do
  [ -n "$name" ] || continue
  "$BIN/cwebp" -quiet $args "$E/$source.pam" -o "$E/$name.webp" || echo "cwebp failed: $name"
done < "$E/cases.txt"

# 6. Scaled decoding references.
"$ROOT/tools/make-scaled-testdata.sh"

# 7. Cropped decoding references.
"$ROOT/tools/make-crop-testdata.sh"

# 8. Metadata (cwebp -metadata) and mux (webpmux) references.
"$ROOT/tools/make-metadata-testdata.sh" "$LIBWEBP"

# 9. Animation encoder (img2webp) references.
"$ROOT/tools/make-anim-testdata.sh"

echo "testdata ready: $(ls "$OUT"/conformance/*.webp "$G"/*.webp | wc -l) files"
