#!/bin/sh
# Reference animations for the animation encoder (img2webp, i.e. WebPAnimEncoder), into testdata/animenc. Run by
# make-testdata.sh; needs its testdata/bin tools and testdata/encode/photo.pam. Frame sets are animenc/<set>/frameN.pam
# (tools/make-anim-frames.py). cases.txt lists name|set|img2webp arguments, where @N is frame N of the set and @* is
# every frame in order; options before a frame apply to it and the frames after it, as in img2webp.
set -e
ROOT=$(cd "$(dirname "$0")/.." && pwd)
OUT="$ROOT/testdata"
BIN="$OUT/bin"
A="$OUT/animenc"
mkdir -p "$A"
python3 "$ROOT/tools/make-anim-frames.py" "$OUT/encode/photo.pam" "$A"
cat > "$A/cases.txt" <<'CASES'
sprite_lossless|sprite|@*
sprite_lossy|sprite|-lossy @*
sprite_lossy_q30_m6|sprite|-lossy -q 30 -m 6 @*
sprite_lossy_m0|sprite|-lossy -m 0 @*
sprite_mixed|sprite|-mixed @*
sprite_mixed_minsize|sprite|-mixed -min_size @*
sprite_minsize|sprite|-min_size @*
sprite_minsize_lossy|sprite|-min_size -lossy @*
sprite_exact|sprite|-exact @*
sprite_loop3|sprite|-loop 3 @*
sprite_durations|sprite|-d 50 @0 -d 120 @1 -d 33 @2 @3 -d 1000 @4 @5 -d 7 @6 @7
sprite_switch|sprite|-lossy @0 @1 -lossless @2 @3 -lossy -q 90 @4 @5 -lossless -m 6 @6 @7
sprite_kmin1_kmax2_mixed|sprite|-mixed -kmin 1 -kmax 2 @*
alpha_lossless|alpha|@*
alpha_lossy|alpha|-lossy @*
alpha_lossy_q90|alpha|-lossy -q 90 @*
alpha_mixed|alpha|-mixed @*
alpha_exact|alpha|-exact @*
alpha_minsize_lossy|alpha|-min_size -lossy @*
alpha_kmax2|alpha|-kmax 2 @*
pan_lossless|pan|@*
pan_lossy|pan|-lossy @*
pan_kmin2_kmax5|pan|-kmin 2 -kmax 5 @*
pan_kmin2_kmax5_lossy|pan|-kmin 2 -kmax 5 -lossy @*
pan_kmax1|pan|-kmax 1 @*
pan_kmax1_lossy|pan|-kmax 1 -lossy @*
pan_kmax3_lossy|pan|-kmax 3 -lossy @*
pan_kmin_negative|pan|-kmin -5 -kmax 8 @*
pan_kmax0|pan|-kmax 0 @*
pan_kmin1_kmax40|pan|-kmin 1 -kmax 40 -lossy @*
pan_sharp_yuv|pan|-sharp_yuv -lossy @*
pan_mixed|pan|-mixed @*
pan_mixed_kmax4|pan|-mixed -kmin 2 -kmax 4 @*
noise_lossless|noise|@*
noise_lossy|noise|-lossy @*
noise_mixed|noise|-mixed @*
noise_near_lossless|noise|-near_lossless 60 @*
grid_lossless|grid|@*
grid_lossy|grid|-lossy @*
grid_mixed|grid|-mixed @*
grid_mixed_minsize|grid|-mixed -min_size @*
fade_lossless|fade|@*
fade_lossy|fade|-lossy @*
fade_lossy_q95|fade|-lossy -q 95 @*
fade_lossy_q10|fade|-lossy -q 10 @*
fade_mixed|fade|-mixed @*
still_lossless|still|@*
still_lossy|still|-lossy @*
still_mixed|still|-mixed @*
still_alpha_lossless|still_alpha|@*
still_alpha_lossy|still_alpha|-lossy @*
still_alpha_mixed|still_alpha|-mixed @*
photo_lossless|photo|@*
photo_lossy|photo|-lossy @*
same_lossless|same|@*
same_lossy|same|-lossy @*
same_split|same|-d 9000000 @*
same_split_lossy|same|-lossy -d 9000000 @*
same_split_mixed|same|-mixed -d 9000000 @*
same_split_kmax2|same|-kmin 1 -kmax 2 -d 9000000 @*
CASES
while IFS='|' read -r name set args; do
  [ -n "$name" ] || continue
  n=$(ls "$A/$set"/frame*.pam | wc -l | tr -d ' ')
  all=""
  i=0
  while [ $i -lt "$n" ]; do all="$all $A/$set/frame$i.pam"; i=$((i + 1)); done
  expanded=""
  for t in $args; do
    case "$t" in
      '@*') expanded="$expanded$all" ;;
      @*) expanded="$expanded $A/$set/frame${t#@}.pam" ;;
      *) expanded="$expanded $t" ;;
    esac
  done
  # shellcheck disable=SC2086
  "$BIN/img2webp" $expanded -o "$A/$name.webp" 2>/dev/null || echo "img2webp failed: $name"
done < "$A/cases.txt"
echo "animenc: $(ls "$A"/*.webp | wc -l | tr -d ' ') animations"
