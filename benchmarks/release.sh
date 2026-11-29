#!/usr/bin/env bash
# Packs the three packages and publishes them in dependency order under one version.
#
# The API key is the one thing this cannot do for you: `dotnet nuget push` needs a key scoped to the package
# owners on nuget.org, and a key in a script is a key in a diff. Pass it through the environment:
#
#     NUGET_API_KEY=... bash benchmarks/release.sh
#
# Without the key the script packs, verifies and prints the push commands, so the packaging half is still
# checkable on a machine that has no publishing rights.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

version="$(sed -n 's/.*<VersionPrefix>\(.*\)<\/VersionPrefix>.*/\1/p' Directory.Build.props)"
suffix="$(sed -n 's/.*<VersionSuffix>\(.*\)<\/VersionSuffix>.*/\1/p' Directory.Build.props)"
full_version="${version}${suffix:+-$suffix}"
out="$repo_root/artifacts/packages"

echo "=== version: $full_version ==="
if [ -z "$version" ]; then
  echo "FAIL: could not read VersionPrefix from Directory.Build.props" >&2
  exit 1
fi

# A tag that already exists means this version is out; pushing a second time either fails or, worse, replaces
# what a consumer already resolved.
if git rev-parse -q --verify "refs/tags/v$full_version" >/dev/null; then
  echo "FAIL: tag v$full_version already exists; bump VersionPrefix/VersionSuffix before releasing" >&2
  exit 1
fi

if [ -n "$(git status --porcelain)" ]; then
  echo "FAIL: working tree is dirty; a package must be built from a commit that exists" >&2
  git status --short >&2
  exit 1
fi

echo
echo "=== gates ==="
bash benchmarks/gates.sh --aot

echo
echo "=== pack ==="
rm -rf "$out"
mkdir -p "$out"

# Order matters on push, not on pack: Abstractions has no SimdImaging dependency, Processing needs
# Abstractions, SimdImaging needs both.
for project in SimdImaging.Abstractions SimdImaging.Processing SimdImaging; do
  dotnet pack "src/$project/$project.csproj" -c Release -o "$out" --no-build
  echo "  packed $project"
done

echo
echo "=== verify the .nuspec contents ==="
python3 - "$out" "$full_version" <<'PY'
import glob, sys, zipfile, re, os

out, expected = sys.argv[1], sys.argv[2]
packages = {
    'SimdImaging.Abstractions': {'Sdcb.SimdCodecs.Abstractions'},
    'SimdImaging.Processing': {'SimdImaging.Abstractions'},
    'SimdImaging': {'SimdImaging.Abstractions', 'SimdImaging.Processing', 'Sdcb.SimdCodecs', 'Sdcb.SimdCodecs.Tiff'},
}
failures = []

for name, must_depend_on in packages.items():
    path = os.path.join(out, f'{name}.{expected}.nupkg')
    if not os.path.exists(path):
        failures.append(f'{name}: no package at {path}')
        continue

    with zipfile.ZipFile(path) as z:
        nuspec_name = next(n for n in z.namelist() if n.endswith('.nuspec'))
        spec = z.read(nuspec_name).decode('utf-8-sig')
        files = z.namelist()

    # Version must be the one being released, not a stale artifact from an earlier run.
    got = re.search(r'<version>([^<]+)</version>', spec)
    if not got or got.group(1) != expected:
        failures.append(f'{name}: version {got.group(1) if got else "?"} != {expected}')

    # The NuGet page is blank without these; the earlier build shipped without a source link at all.
    if '<readme>' not in spec:
        failures.append(f'{name}: no <readme> element')
    if 'README.md' not in files:
        failures.append(f'{name}: README.md declared but not packed')
    if 'url="' not in spec.split('<repository', 1)[-1].split('/>', 1)[0]:
        failures.append(f'{name}: <repository> has no url')

    deps = set(re.findall(r'<dependency id="([^"]+)"', spec))
    missing = must_depend_on - deps
    if missing:
        failures.append(f'{name}: missing dependencies {sorted(missing)}')

    # SimdImaging's own dependencies must be the exact version being released, not a range.
    for dep in deps:
        m = re.search(rf'<dependency id="{re.escape(dep)}" version="([^"]+)"', spec)
        if dep.startswith('SimdImaging.') and m and m.group(1) != expected:
            failures.append(f'{name}: depends on {dep} {m.group(1)}, expected {expected}')

    libs = sorted(os.path.basename(f) for f in files if f.startswith('lib/net10.0/'))
    print(f'  {name:26} lib/net10.0: {" ".join(libs)}')

if failures:
    print('\nFAIL:', file=sys.stderr)
    for f in failures:
        print('  ' + f, file=sys.stderr)
    sys.exit(1)
print('  all three .nuspec files are consistent')
PY

echo
echo "=== consumer install test ==="
consumer="$(mktemp -d)"
trap 'rm -rf "$consumer"' EXIT
dotnet new console -f net10.0 -o "$consumer/app" --no-restore >/dev/null
cat > "$consumer/app/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$out" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF
cat > "$consumer/app/Program.cs" <<'EOF'
using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;

// Compiles only if all three packages arrived, and runs only if the assemblies load.
using var image = Image.Create(32, 24, WorkingFormat.Rgba8);
using var result = image.Pipe().GaussianBlur(1f).Resize(16, 12).ToImage();
using var buffer = FilterOps.BoxBlur(image[0].Pixels.View, 1);
using var rented = WorkingBuffer.Rent(8, 8, WorkingFormat.Rgba8);
Console.WriteLine($"ok {result.Width}x{result.Height} {buffer.Width}x{buffer.Height} {rented.Width}x{rented.Height}");
EOF
(cd "$consumer/app" && dotnet add package SimdImaging --version "$full_version" >/dev/null && dotnet run -c Release)

echo
echo "=== next ==="
echo "packages: $out"
echo
if [ -z "${NUGET_API_KEY:-}" ]; then
  echo "NUGET_API_KEY is not set, so nothing was pushed. To publish, run:"
  echo
  for p in SimdImaging.Abstractions SimdImaging.Processing SimdImaging; do
    echo "  dotnet nuget push \"$out/$p.$full_version.nupkg\" --api-key \$NUGET_API_KEY --source https://api.nuget.org/v3/index.json"
  done
  echo
  echo "then, in the same sitting:"
  echo "  git tag v$full_version && git push origin v$full_version"
else
  # Abstractions and Processing first: if SimdImaging lands while its dependencies are not yet indexed,
  # `dotnet add package SimdImaging` fails for however long that window lasts.
  for p in SimdImaging.Abstractions SimdImaging.Processing SimdImaging; do
    echo "pushing $p"
    dotnet nuget push "$out/$p.$full_version.nupkg" --api-key "$NUGET_API_KEY" \
      --source https://api.nuget.org/v3/index.json --skip-duplicate
  done
  git tag "v$full_version"
  git push origin "v$full_version"
  echo "tagged v$full_version"
fi
