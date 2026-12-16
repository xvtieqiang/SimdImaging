#!/bin/sh
# NativeAOT smoke: the published binary must produce byte-identical PNG/JPEG output to the JIT build.
#
# Two publishes, on purpose. x64 defaults to an SSE2 baseline, and against it ILC folds
# Vector256.IsHardwareAccelerated to false and trims the AVX2 kernels — the smoke would pass while
# never running them. So:
#   A. /p:IlcInstructionSet=avx2  -> keeps and exercises the AVX2 paths
#   B. default baseline           -> exercises the Vector128 / scalar fallback
set -eu
cd "$(dirname "$0")"

DOTNET="${DOTNET:-dotnet}"
RID="${RID:-win-x64}"
PROJECT="SimdImaging.AotSmoke.csproj"

publish() {
  out="$1"; shift
  # -p:, not /p:: Git Bash rewrites /p:... into a path, and MSBuild then sees two projects.
  if ! "$DOTNET" publish "$PROJECT" -c Release -r "$RID" -o "$out" "$@" > "$out.log" 2>&1; then
    echo "FAIL: publish to $out failed; last lines of $out.log:" >&2
    tail -25 "$out.log" >&2
    exit 1
  fi
  exe="$out/SimdImaging.AotSmoke"
  if [ -f "$exe.exe" ]; then exe="$exe.exe"; fi
  echo "$exe"
}

echo "== JIT =="
# PublishAot=true also flips the IsDynamicCodeSupported feature switch for ordinary builds,
# so the JIT baseline is built with it off.
"$DOTNET" run -c Release -p:PublishAot=false --project "$PROJECT" > jit.txt
cat jit.txt

echo "== NativeAOT (IlcInstructionSet=avx2) =="
avx2_exe=$(publish out-avx2 -p:IlcInstructionSet=avx2)
"$avx2_exe" > avx2.txt
cat avx2.txt

echo "== NativeAOT (default SSE2 baseline) =="
base_exe=$(publish out-base)
"$base_exe" > base.txt
cat base.txt

# The AVX2 publish must actually report AVX2, or the run below proves nothing.
if ! grep -q 'avx2=True' avx2.txt; then
  echo "FAIL: the AVX2 AOT publish does not report avx2=True; the kernels were trimmed." >&2
  exit 1
fi

grep -q 'dynamic-code-supported=True' jit.txt || { echo "FAIL: the JIT baseline reports no dynamic code." >&2; exit 1; }
grep -q 'dynamic-code-supported=False' avx2.txt || { echo "FAIL: the AOT build does not look AOT-compiled." >&2; exit 1; }

# An operator whose implementation changed but is missing from this list makes a green smoke
# meaningless. Extend REQUIRED in the same commit that changes an operator (AGENTS.md:156-160).
REQUIRED="fusion.stage-cache.Rgba8 fusion.stage-cache.Rgba16 fusion.stage-cache.Rgba32F fusion.short.Rgba8 fusion.short.Rgba16 fusion.short.Rgba32F import.surface import.native import.native.plan import.planar crop.native crop.native.surface flip.native flip.native.surface rotate.native rotate.native.surface resize.native resize.native.surface import.semiplanar export.surface export.yuv export.yuv.roundtrip export.yuy2 export.yuy2.roundtrip batch.run frame.run icc.lut gainmap.hdr rl rl.motion seam seam.insert dt nlm ll ll.pyramid.odd ll.pyramid.hdr dehaze fusion fusion.pyramid.odd convolve median5 pointchain morph morph.open morph.open.plan morph.tophat laplacian bilateral guided guided.cross invert16 quantize quantize.wu quantize.octree warp samplepixel warp.linear warp.premul resize.options rotate.options perspective.options ewa.rotate plan.fused resize.bicubic resize.nearest rotate90.f32 rotate17 perspective stream.plan region.plan region.tiff resize.stream resize.plan region.resize region.resizeplan resize.after plan.resize plan.physical.resize file.builder file.geometry"
REQUIRED="$REQUIRED resize.bilinear resize.lanczos3 resize16 resize.opaque.bicubic resize.f32 blur.gaussian blur.box"
REQUIRED="$REQUIRED rl.u16 rl.f32 rl.motion.u16 rl.motion.f32 sharpen sharpen.large sharpen.fused blur.box.u16 blur.box.f32 blur.gaussian.u16 blur.gaussian.f32 global.glow global.normalize global.vignette global.clahe global.noise global.tonemap global.dither global.reducecolors global.chroma global.threshold"
REQUIRED="$REQUIRED resize.planar.Bilinear.shrink resize.planar.Bilinear.shrink.stream resize.planar.Bilinear.up resize.planar.Bilinear.up.stream resize.planar.Bicubic.shrink resize.planar.Bicubic.shrink.stream resize.planar.Bicubic.up resize.planar.Bicubic.up.stream"
REQUIRED="$REQUIRED resize.planar.Bilinear.half resize.planar.Bilinear.half.stream resize.planar.Bicubic.half resize.planar.Bicubic.half.stream resize.planar.Bilinear.chain resize.planar.Bilinear.chain.stream resize.planar.Bicubic.chain resize.planar.Bicubic.chain.stream"
REQUIRED="$REQUIRED plan.costed.Rgba8 plan.costed.Rgba16 plan.costed.Rgba32F point.inplace.Rgba8 point.inplace.Rgba16 point.inplace.Rgba32F"
REQUIRED="$REQUIRED plan.compact.Rgba8 plan.compact.Rgba16 plan.compact.Rgba32F"
REQUIRED="$REQUIRED resize.phase.Rgba8 resize.phase.Rgba16 resize.phase.Rgba32F resize.polyphase.Rgba8 resize.polyphase.Rgba16 resize.polyphase.Rgba32F"
REQUIRED="$REQUIRED fusion.shared-windows blur.columns.box.Rgba8 blur.columns.gaussian.Rgba8 plan.slabs.Rgba8 blur.columns.box.Rgba16 blur.columns.gaussian.Rgba16 plan.slabs.Rgba16 blur.columns.box.Rgba32F blur.columns.gaussian.Rgba32F plan.slabs.Rgba32F"
REQUIRED="$REQUIRED fusion.owned.Rgba8 fusion.owned.Rgba16 fusion.owned.Rgba32F fusion.owned.zero"
for key in $REQUIRED; do
  for f in jit avx2 base; do
    grep -q "^${key} sha=" "$f.txt" || {
      echo "FAIL: '$key' hash absent from $f.txt — the AOT smoke would not cover it." >&2
      exit 1
    }
  done
done
echo "PASS: required operator hashes present in jit / avx2 / base"

for f in jit avx2 base; do
  grep -v -e '^tier' -e '^dynamic-code-supported' "$f.txt" > "$f.body.txt"
done

diff -u jit.body.txt avx2.body.txt
diff -u jit.body.txt base.body.txt

echo "OK: both AOT builds match the JIT output byte for byte."
