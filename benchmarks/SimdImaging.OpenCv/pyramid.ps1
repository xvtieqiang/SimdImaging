param(
    [Parameter(Mandatory = $true)][string]$Before,
    [Parameter(Mandatory = $true)][string]$After,
    [Parameter(Mandatory = $true)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
Set-Location -LiteralPath $projectRoot
$beforeDirectory = (Resolve-Path -LiteralPath $Before).Path
$afterDirectory = (Resolve-Path -LiteralPath $After).Path
$hostDll = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'bin/Release/net10.0/SimdImaging.Comparison.dll')).Path
$timingDirectory = Join-Path ([System.IO.Path]::GetFullPath($OutputDirectory)) 'timings'
New-Item -ItemType Directory -Path $timingDirectory -Force | Out-Null
# Each configuration runs in its own process; timing inside that process alternates the two real variants.
$env:DOTNET_EnableAVX512F = '0'
$env:DOTNET_TieredCompilation = '0'
$cases = @(@(640, 360, 'll'), @(640, 360, 'fusion'), @(1280, 720, 'll'), @(1280, 720, 'fusion'),
    @(1920, 1080, 'll'), @(1920, 1080, 'fusion'))
for ($repeat = 0; $repeat -lt 2; $repeat++) {
    $order = if ($repeat -eq 0) { 0..5 } else { 5..0 }
    foreach ($index in $order) {
        $entry = $cases[$index]
        $file = Join-Path $timingDirectory "$($entry[0])x$($entry[1])-$($entry[2])-r$repeat.json"
        if (Test-Path -LiteralPath $file) { throw "Refusing to overwrite $file" }
        & dotnet $hostDll --pyramid-pair $entry[0] $entry[1] $entry[2] $beforeDirectory $afterDirectory |
            Set-Content -LiteralPath $file -Encoding UTF8
        if ($LASTEXITCODE -ne 0) { throw "Comparison failed: $file" }
        Write-Output "Completed $file"
    }
}
& python (Join-Path $PSScriptRoot 'summarize-pyramid.py') $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw 'The paired matrix is incomplete or inconsistent.' }
