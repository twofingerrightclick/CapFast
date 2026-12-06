param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')]
    [string]$Version,
    [string]$OutputDir = '',
    [string]$ReleaseNotes = ''
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$runtime = 'win-x64'
$publishDir = Join-Path $repo "artifacts/velopack/publish-$runtime"
$releasesDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path $repo "artifacts/velopack/$runtime"
} else {
    $OutputDir
}

if (Test-Path $publishDir) {
    Remove-Item -Recurse -Force $publishDir
}
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
New-Item -ItemType Directory -Force -Path $releasesDir | Out-Null

# Keep AssemblyName fixed to CapFast so Velopack cleanly replaces CapFast.exe across upgrades.
dotnet publish (Join-Path $repo 'src/CapFast/CapFast.csproj') `
    --configuration Release `
    --runtime $runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:PublishTrimmed=false `
    -p:UsedAvaloniaProducts= `
    -p:AssemblyName=CapFast `
    -p:Version=$Version `
    -p:InformationalVersion=$Version `
    --output $publishDir
if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }

foreach ($file in @('CapFast.exe', 'onnxruntime.dll', 'Models/silero_vad.onnx', 'third_party/silero-vad/LICENSE')) {
    if (-not (Test-Path (Join-Path $publishDir $file))) {
        throw "Missing packaged dependency: $file"
    }
}

if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
    throw 'Velopack CLI (vpk) was not found. Install it with: dotnet tool install --global vpk --version 1.2.161 --allow-roll-forward'
}

$vpkArgs = @(
    'pack',
    '--packId', 'CapFastApp',
    '--packVersion', $Version,
    '--packDir', $publishDir,
    '--mainExe', 'CapFast.exe',
    '--packTitle', 'CapFast',
    '--runtime', $runtime,
    '--channel', 'win',
    '--outputDir', $releasesDir
)
if (-not [string]::IsNullOrWhiteSpace($ReleaseNotes)) {
    $vpkArgs += @('--releaseNotes', $ReleaseNotes)
}

& vpk @vpkArgs
if ($LASTEXITCODE -ne 0) { throw 'Velopack packaging (vpk pack) failed.' }

foreach ($expected in @('CapFastApp-win-Setup.exe', "CapFastApp-$Version-full.nupkg", 'releases.win.json', 'RELEASES')) {
    if (-not (Test-Path (Join-Path $releasesDir $expected))) {
        throw "Missing expected Velopack output: $expected"
    }
}

Write-Host "Packaged CapFast $Version ($runtime) into $releasesDir"
Write-Host "Installer: $(Join-Path $releasesDir 'CapFastApp-win-Setup.exe')"
