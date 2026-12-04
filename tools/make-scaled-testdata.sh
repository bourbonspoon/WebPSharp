#!/bin/sh
# Reference decodes for scaled decoding (dwebp -resize), into testdata/scaled. Run by make-testdata.sh;
# needs its testdata/bin tools and corpus. scaled/cases.txt lists name|source|width height|extra dwebp flags.
set -e
ROOT=$(cd "$(dirname "$0")/.." && pwd)
OUT="$ROOT/testdata"
BIN="$OUT/bin"
S="$OUT/scaled"
mkdir -p "$S"
cat > "$S/cases.txt" <<'CASES'
lossy_half|conformance/test.webp|64 64|
lossy_100|conformance/test.webp|100 100|
lossy_up_aspect|conformance/test.webp|200 0|
lossy_h_aspect|conformance/test.webp|0 37|
lossy_odd|conformance/test.webp|333 77|
lossy_nofancy|conformance/test.webp|90 50|-nofancy
lossy_alpha_quarter|conformance/lossy_alpha1.webp|250 0|
lossy_alpha_near|conformance/lossy_alpha1.webp|999 300|
lossy_alpha_up|conformance/lossy_alpha1.webp|1500 461|
lossy_alpha_tiny|conformance/lossy_alpha1.webp|10 3|
lossy_alpha_nofancy|conformance/lossy_alpha1.webp|300 0|-nofancy
lossy_big_thumb|generated/photo_q95.webp|1024 0|
lossy_big_64bit|generated/photo_q95.webp|1 1|
lossy_big_strip|generated/photo_q95.webp|0 100|
lossy_odd_src|generated/photo_odd.webp|100 31|
lossy_1x1_up|conformance/small_1x1.webp|5 5|
lossy_13x1|conformance/small_13x1.webp|26 3|
lossy_1x13|conformance/small_1x13.webp|1 6|
lossless_big|generated/photo_lossless.webp|500 0|
lossless_alpha_small|generated/alpha_exact_lossless.webp|77 0|
lossless_alpha_up|generated/alpha_exact_lossless.webp|1600 600|
lossless_grid_up|generated/grid_odd_lossless.webp|40 20|
lossless_grid_one|generated/grid_odd_lossless.webp|1 1|
lossless_vec|conformance/lossless_vec_2_7.webp|50 0|
lossless_noise_64bit|conformance/lossless_big_random_alpha.webp|1 0|
lossless_noise_half|conformance/lossless_big_random_alpha.webp|1024 1024|
CASES
while IFS='|' read -r name source size extra; do
  [ -n "$name" ] || continue
  "$BIN/dwebp" -quiet -pam $extra -resize $size "$OUT/$source" -o "$S/$name.pam" || echo "dwebp failed: $name"
done < "$S/cases.txt"

# Animations: the first frame (anim_dump), stored lossless, scaled by dwebp - what a scaled still decode
# of the animation must give.
for a in anim_lossless_alpha:64x0 anim_mixed:100x75; do
  name=${a%%:*}; size=$(echo ${a#*:} | tr x ' ')
  "$BIN/cwebp" -quiet -lossless -exact "$OUT/generated/$name.frames/dump_0000.pam" -o "$S/$name.first.webp"
  "$BIN/dwebp" -quiet -pam -resize $size "$S/$name.first.webp" -o "$S/${name}_first.pam"
  rm "$S/$name.first.webp"
  echo "${name}_first|generated/$name.webp|$size|" >> "$S/cases.txt"
done
echo "scaled references: $(ls "$S"/*.pam | wc -l)"
