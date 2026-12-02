#!/usr/bin/env bash
# Builds the real-video fixture the P5 frame tests run on: short clips encoded by real video codecs, plus
# the raw yuv420p frames each codec decoded back to.
#
#   bash tests/Fixtures/make-video.sh [output-dir]                # synthetic, reproducible from CC0 + lavfi
#   bash tests/Fixtures/make-video.sh --real <dir> [output-dir]   # import local footage, first N frames
#   FFMPEG=/path/to/ffmpeg bash tests/Fixtures/make-video.sh
#
# Why generated instead of downloaded: a clip is test data, and this repo never commits test pixels. The
# content is a CC0 photograph panned (real texture, real inter-frame motion, the thing a video codec actually
# compresses) and ffmpeg's own gradient source (strong chroma, so 4:2:0 handling is exercised rather than
# assumed). Nothing is pinned by hash on purpose: a decoder update may change the bytes, and the tests assert
# frame-path == still-path on whatever the codec produced, not that the codec produced a given byte.
#
# The --real mode is the same contract with footage nobody can regenerate: it decodes REAL_FRAMES (16) frames
# from REAL_START (1 s) of each source at native geometry (no scale, no range conversion) and writes the same
# sidecar plus `source=` and `sha256=` lines. It refuses a source that is not already 8-bit 4:2:0 limited
# BT.709 rather than converting it, because the sidecar's matrix and range are what the surface claims to the
# conversion.
#
# Output (git-ignored, under tests/Fixtures/.cache/video by default):
#   <clip>.<codec>.yuv    raw yuv420p, frames concatenated, no padding
#   <clip>.<codec>.txt    width/height/fps/frames/pix_fmt/matrix/range/chroma (+ source/sha256 when real)
# Codecs are libx264, libx265 and libaom-av1; whichever the ffmpeg build lacks is skipped with a note.

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root" || exit 1

real_source=""
if [ "${1:-}" = "--real" ]; then
    real_source="${2:-}"
    if [ -z "$real_source" ]; then
        echo "make-video: --real needs a directory of source clips" >&2
        exit 2
    fi
    if [ ! -d "$real_source" ]; then
        echo "make-video: $real_source is not a directory" >&2
        exit 2
    fi
    shift 2
fi

out="${1:-${SIMDIMAGING_VIDEO_CORPUS:-tests/Fixtures/.cache/video}}"
source_photo="${SIMDIMAGING_VIDEO_SOURCE:-tests/Fixtures/.cache/cc0-architecture.jpg}"

ffmpeg="${FFMPEG:-}"
if [ -z "$ffmpeg" ]; then
    if command -v ffmpeg >/dev/null 2>&1; then
        ffmpeg=ffmpeg
    else
        echo "make-video: ffmpeg not found. Install it, or set FFMPEG=/path/to/ffmpeg." >&2
        exit 2
    fi
fi

mkdir -p "$out"

write_sidecar() { # clip codec frames width height fps [source sha256]
    {
        printf 'width=%s\n' "$4"
        printf 'height=%s\n' "$5"
        printf 'fps=%s\n' "$6"
        printf 'frames=%s\n' "$3"
        printf 'pix_fmt=yuv420p\n'
        printf 'matrix=bt709\n'
        printf 'range=limited\n'
        printf 'chroma=left\n'
        printf 'codec=%s\n' "$2"
        printf 'clip=%s\n' "$1"
        if [ -n "${7:-}" ]; then
            printf 'source=%s\n' "$7"
            printf 'sha256=%s\n' "${8:-}"
        fi
    } > "$out/$1.$2.txt"
}

check_size() { # name codec raw frames width height
    local expected=$(( $4 * $5 * $6 * 3 / 2 ))
    local actual
    actual=$(wc -c < "$3" | tr -d ' ')
    if [ "$actual" -ne "$expected" ]; then
        echo "make-video: $1.$2 decoded to $actual B, expected $expected B for $4 frames of $5x$6" >&2
        return 1
    fi
}

# --- real footage ---------------------------------------------------------------------------------------
if [ -n "$real_source" ]; then
    real_frames="${REAL_FRAMES:-16}"
    real_start="${REAL_START:-1}"
    index=0

    while IFS= read -r src; do
        index=$((index + 1))
        name=$(printf 'real%02d' "$index")
        stream=$("$ffmpeg" -hide_banner -i "$src" 2>&1 | grep -m1 'Stream #.*: Video:' || true)
        if [ -z "$stream" ]; then
            echo "make-video: $src has no video stream" >&2
            exit 1
        fi

        # Refuse rather than convert: the sidecar states BT.709 limited, so the source must already be that.
        case "$stream" in
            *'yuv420p(tv, bt709'*) ;;
            *)
                echo "make-video: $src is not 8-bit 4:2:0 limited BT.709:" >&2
                echo "  $stream" >&2
                echo "  Importing it would make the sidecar's matrix/range a lie; transcode it first." >&2
                exit 1
                ;;
        esac

        codec=$(printf '%s' "$stream" | sed -n 's/.*Video: \([a-z0-9_]*\).*/\1/p' | head -1)
        case "$codec" in
            h264|hevc|av1) ;;
            *) echo "make-video: $src is coded as '$codec'; the fixture labels are h264 / hevc / av1." >&2; exit 1 ;;
        esac

        size=$(printf '%s' "$stream" | grep -oE '[0-9]{2,5}x[0-9]{2,5}' | tail -1)
        w=${size%x*}
        h=${size#*x}
        fps=$(printf '%s' "$stream" | grep -oE '[0-9]+(\.[0-9]+)? fps' | head -1 | cut -d' ' -f1)
        if [ -z "$fps" ]; then
            echo "make-video: cannot read the frame rate of $src; pass REAL_FPS=<rate>" >&2
            exit 1
        fi
        fps=$(awk -v v="$fps" 'BEGIN { printf "%d", v + 0.5 }')

        raw="$out/$name.$codec.yuv"
        # -ss before -i seeks by keyframe; the frames are a real decode from a real bitstream either way.
        "$ffmpeg" -y -hide_banner -loglevel error -ss "$real_start" -i "$src" -an \
            -frames:v "$real_frames" -f rawvideo -pix_fmt yuv420p "$raw"

        check_size "$name" "$codec" "$raw" "$real_frames" "$w" "$h"

        sum=$(sha256sum "$src" | cut -d' ' -f1)
        write_sidecar "$name" "$codec" "$real_frames" "$w" "$h" "$fps" "$src" "$sum"
        printf '%-18s %-5s %8s B raw (%s frames, %sx%s @ %s fps from %s)\n' \
            "$name.$codec" "$codec" "$(wc -c < "$raw" | tr -d ' ')" "$real_frames" "$w" "$h" "$fps" "$(basename "$src")"
    done < <(find "$real_source" -maxdepth 1 -type f \( -iname '*.mp4' -o -iname '*.mkv' -o -iname '*.mov' \) | sort)

    if [ "$index" = "0" ]; then
        echo "make-video: no .mp4/.mkv/.mov files in $real_source" >&2
        exit 2
    fi

    echo
    echo "fixture written to $out"
    echo "run the frame tests with: SIMDIMAGING_VIDEO_CORPUS=$out dotnet test --filter RealVideoFrameTests"
    exit 0
fi

# --- synthetic ------------------------------------------------------------------------------------------
if [ ! -f "$source_photo" ]; then
    echo "make-video: $source_photo is missing; run tests/Fixtures/download-corpus.sh first." >&2
    echo "  (or point SIMDIMAGING_VIDEO_SOURCE at any 8-bit image; --real needs no photo at all)" >&2
    exit 2
fi

# One geometry for every clip, so the tests do not need a per-file parser beyond the sidecar.
w=640
h=360
fps=30
pan_frames=60      # 2 s of a real photograph panning
colour_frames=30   # 1 s of moving gradients

# RGB -> YUV 4:2:0 limited BT.709 is stated explicitly. Leaving it to swscale's size heuristic gives BT.601
# for anything below 576 lines, which would make the surface's declared matrix a lie at 640x360.
pan_filter="scale=1280:720:force_original_aspect_ratio=increase,crop=1280:720,crop=640:360:x='(in_w-out_w)*t/2':y='(in_h-out_h)/2',scale=w=640:h=360:out_color_matrix=bt709:out_range=tv:flags=bicubic"
colour_filter="scale=w=640:h=360:out_color_matrix=bt709:out_range=tv"
colour_source="gradients=s=640x360:speed=0.02:c0=0x203060:c1=0xE0A020:c2=0x208040:c3=0xC02040"

encode_clip() { # name codec ext filter frames  (uses input_args and enc_opts)
    local name=$1 codec=$2 ext=$3 filter=$4 frames=$5
    local video="$out/$name.$codec.$ext"
    local raw="$out/$name.$codec.yuv"

    # shellcheck disable=SC2086
    "$ffmpeg" -y -hide_banner -loglevel error "${input_args[@]}" \
        -frames:v "$frames" -r "$fps" -vf "$filter" \
        -c:v "$enc" "${enc_opts[@]}" -pix_fmt yuv420p \
        -colorspace bt709 -color_primaries bt709 -color_trc bt709 -color_range tv \
        "$video"

    "$ffmpeg" -y -hide_banner -loglevel error -i "$video" -f rawvideo -pix_fmt yuv420p "$raw"

    check_size "$name" "$codec" "$raw" "$frames" "$w" "$h"
    write_sidecar "$name" "$codec" "$frames" "$w" "$h" "$fps"
    printf '%-18s %-5s %8s B video %10s B raw (%s frames)\n' \
        "$name.$codec" "$codec" "$(wc -c < "$video" | tr -d ' ')" "$(wc -c < "$raw" | tr -d ' ')" "$frames"
}

for codec in h264 hevc av1; do
    case "$codec" in
        h264) enc=libx264;    ext=mp4; enc_opts=(-preset medium -crf 18) ;;
        hevc) enc=libx265;    ext=mp4; enc_opts=(-preset ultrafast -crf 26 -x265-params log-level=none) ;;
        av1)  enc=libaom-av1; ext=mkv; enc_opts=(-cpu-used 8 -crf 40 -row-mt 1) ;;
    esac

    if ! "$ffmpeg" -hide_banner -encoders 2>/dev/null | grep -q " $enc "; then
        echo "skip $codec: this ffmpeg build has no $enc"
        continue
    fi

    input_args=(-loop 1 -i "$source_photo")
    encode_clip pan "$codec" "$ext" "$pan_filter" "$pan_frames"

    input_args=(-f lavfi -i "$colour_source")
    encode_clip colour "$codec" "$ext" "$colour_filter" "$colour_frames"
done

echo
echo "fixture written to $out"
echo "run the frame tests with: SIMDIMAGING_VIDEO_CORPUS=$out dotnet test --filter RealVideoFrameTests"
