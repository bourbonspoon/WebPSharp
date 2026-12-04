#!/bin/sh
# Reference decodes for cropped decoding (dwebp -crop, with -resize and -nofancy), into testdata/cropped. Run by
# make-testdata.sh; needs its testdata/bin tools and corpus. cropped/cases.txt lists
# name|source|x y width height|scaled width height (empty = not scaled)|extra dwebp flags.
set -e
ROOT=$(cd "$(dirname "$0")/.." && pwd)
OUT="$ROOT/testdata"
BIN="$OUT/bin"
C="$OUT/cropped"
mkdir -p "$C"
cat > "$C/cases.txt" <<'CASES'
lossy_center|conformance/test.webp|32 32 64 64||
lossy_odd|conformance/test.webp|17 33 51 29||
lossy_odd_nofancy|conformance/test.webp|17 33 51 29||-nofancy
lossy_edge_bottom_right|conformance/test.webp|100 90 28 38||
lossy_edge_top_left|conformance/test.webp|0 0 37 41||
lossy_snap_overhang|conformance/test.webp|1 1 128 128||
lossy_1px|conformance/test.webp|63 63 1 1||
lossy_1px_corner|conformance/test.webp|127 127 1 1||
lossy_1px_corner_nofancy|conformance/test.webp|127 127 1 1||-nofancy
lossy_full|conformance/test.webp|0 0 128 128||
lossy_row|conformance/test.webp|0 77 128 1||
lossy_column|conformance/test.webp|91 0 1 128||
lossy_simple_filter|conformance/test-nostrong.webp|45 21 60 70||
lossy_simple_filter_nofancy|conformance/test-nostrong.webp|45 21 60 70||-nofancy
lossy_simple_filter_deep|conformance/test-nostrong.webp|99 113 29 15||
lossy_comprehensive|conformance/vp80-00-comprehensive-007.webp|33 47 99 51||
lossy_odd_src|generated/photo_odd.webp|101 3 231 213||
lossy_odd_src_nofancy|generated/photo_odd.webp|101 3 231 213||-nofancy
lossy_big|generated/photo_q95.webp|5001 1001 700 500||
lossy_big_edge|generated/photo_f100_sharp7.webp|8000 1500 3158 656||
lossy_big_nofilter|generated/photo_f0.webp|777 333 222 111||
lossy_very_short|conformance/very_short.webp|1 1 61 64||
lossy_31x13|conformance/small_31x13.webp|3 5 27 7||
lossy_13x1|conformance/small_13x1.webp|5 0 3 1||
lossy_1x13|conformance/small_1x13.webp|0 7 1 5||
lossy_1x1|conformance/small_1x1.webp|0 0 1 1||
lossy_alpha_center|conformance/lossy_alpha1.webp|301 101 400 150||
lossy_alpha_nofancy|conformance/lossy_alpha1.webp|301 101 400 150||-nofancy
lossy_alpha_1px|conformance/lossy_alpha1.webp|999 306 1 1||
lossy_alpha_bottom|conformance/lossy_alpha2.webp|0 150 1000 157||
lossy_alpha_top|conformance/lossy_alpha2.webp|7 0 993 19||
lossy_alpha_quantized|generated/alpha_aq20_best.webp|123 45 678 201||
alpha_filter_1_method_0|conformance/alpha_filter_1_method_0.webp|13 27 77 91||
alpha_filter_2_method_1|conformance/alpha_filter_2_method_1.webp|13 27 77 91||
alpha_filter_3_method_1|conformance/alpha_filter_3_method_1.webp|64 64 64 64||
alpha_filter_0_method_1|conformance/alpha_filter_0_method_1.webp|5 99 100 29||
alpha_no_compression|conformance/alpha_no_compression.webp|3 3 9 11||
alpha_color_cache|conformance/alpha_color_cache.webp|11 21 31 41||
lossless_vec|conformance/lossless_vec_2_7.webp|17 33 51 29||
lossless_color_transform|conformance/lossless_color_transform.webp|101 7 300 400||
lossless_random_alpha_edge|conformance/lossless_big_random_alpha.webp|1023 1 1025 2047||
lossless_1px|generated/grid_odd_lossless.webp|12 6 1 1||
lossless_grid|generated/grid_odd_lossless.webp|1 1 11 5||
lossless_dual_transform|conformance/dual_transform.webp|3 5 97 25||
lossless_full|conformance/color_cache_bits_11.webp|0 0 128 128||
lossless_photo|generated/photo_lossless.webp|3333 999 1001 777||
lossless_alpha_exact|generated/alpha_exact_lossless.webp|1 1 998 305||
lossless_row|generated/alpha_exact_lossless.webp|0 306 1000 1||
scaled_lossy_down|generated/photo_q95.webp|1001 503 4000 1000|500 0|
scaled_lossy_down_near|generated/photo_q95.webp|3 5 900 700|800 650|
scaled_lossy_up|conformance/test.webp|31 17 40 30|97 61|
scaled_lossy_aspect|generated/photo_odd.webp|5 5 200 100|0 33|
scaled_lossy_1px_up|conformance/test.webp|9 9 1 1|4 3|
scaled_lossy_alpha_down|conformance/lossy_alpha1.webp|101 51 600 200|150 0|
scaled_lossy_alpha_up|conformance/lossy_alpha1.webp|7 9 11 13|50 60|
scaled_lossy_simple|conformance/test-nostrong.webp|21 37 70 61|35 30|
scaled_lossless_down|conformance/lossless_big_random_alpha.webp|100 200 900 700|300 0|
scaled_lossless_up|generated/grid_odd_lossless.webp|1 2 5 3|20 13|
scaled_lossless_photo|generated/photo_lossless.webp|1 2 2000 1000|0 100|
CASES
while IFS='|' read -r name source crop size extra; do
  [ -n "$name" ] || continue
  resize=""
  [ -n "$size" ] && resize="-resize $size"
  "$BIN/dwebp" -quiet -pam $extra -crop $crop $resize "$OUT/$source" -o "$C/$name.pam" || echo "dwebp failed: $name"
done < "$C/cases.txt"

# Animations: the first frame (anim_dump), stored lossless, cropped by dwebp (lossless: no corner snapping) -
# what a cropped still decode of the animation must give.
for a in "anim_lossless_alpha:7 11 100 80:" "anim_mixed:51 33 99 77:" "anim_mixed:1 1 199 149:60 0" "anim_lossy:150 100 50 50:"; do
  name=${a%%:*}; rest=${a#*:}; crop=${rest%%:*}; size=${rest#*:}
  case=${name}_first_$(echo "$crop" | tr ' ' '_')
  resize=""
  [ -n "$size" ] && resize="-resize $size" && case=${case}_scaled
  "$BIN/cwebp" -quiet -lossless -exact "$OUT/generated/$name.frames/dump_0000.pam" -o "$C/$case.first.webp"
  "$BIN/dwebp" -quiet -pam -crop $crop $resize "$C/$case.first.webp" -o "$C/$case.pam"
  rm "$C/$case.first.webp"
  echo "$case|generated/$name.webp|$crop|$size|" >> "$C/cases.txt"
done
echo "cropped references: $(ls "$C"/*.pam | wc -l)"
