param(
    [string]$Configuration = "Release",
    [string]$FfmpegPath = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$stagingApp = Join-Path $PSScriptRoot "staging\app"
$prereqsDir = Join-Path $PSScriptRoot "prereqs"
$vcRedist = Join-Path $prereqsDir "vc_redist.x64.exe"

Write-Host "==> Publishing InstaStream.UI ($Configuration, win-x64, self-contained)..."
if (Test-Path $stagingApp) { Remove-Item -Recurse -Force $stagingApp }
New-Item -ItemType Directory -Force -Path $stagingApp | Out-Null

dotnet publish (Join-Path $root "src\InstaStream.UI\InstaStream.UI.csproj") `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishReadyToRun=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $stagingApp

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

$ffmpegCandidates = @(
    $FfmpegPath,
    $env:FFMPEG_PATH,
    ((Get-Command ffmpeg.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue)),
    "C:\ffmpeg\bin\ffmpeg.exe",
    "C:\Program Files\ffmpeg\bin\ffmpeg.exe",
    "C:\Program Files\EibolSoft\FFmpeg Batch AV Converter\ffmpeg.exe"
) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path $_) }

$resolvedFfmpeg = $ffmpegCandidates | Select-Object -First 1
if ($resolvedFfmpeg) {
    Copy-Item $resolvedFfmpeg (Join-Path $stagingApp "ffmpeg.exe") -Force
} else {
    Write-Warning "ffmpeg.exe not found locally; installer 'ffmpeg' component requires ffmpeg.exe in staging."
}

New-Item -ItemType Directory -Force -Path $prereqsDir | Out-Null
if (-not (Test-Path $vcRedist)) {
    Write-Host "==> Downloading Microsoft VC++ 2015-2022 x64 Redistributable..."
    Invoke-WebRequest -Uri "https://aka.ms/vs/17/release/vc_redist.x64.exe" -OutFile $vcRedist -UseBasicParsing
}

$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) not found. Install via: winget install -e --id JRSoftware.InnoSetup"
}

$issPath = Join-Path $PSScriptRoot "InstaStream.iss"
Write-Host "==> Compiling Windows Setup Installer via $iscc..."
& $iscc $issPath
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }

$issContent = Get-Content $issPath -Raw
$outBase = if ($issContent -match 'OutputBaseFilename=([^\r\n]+)') { $matches[1].Trim() } else { "InstaStreamSetup-1.0.1-x64" }
$outExe = Join-Path $PSScriptRoot "output\$outBase.exe"
Write-Host "==> Built installer: $outExe ($(([math]::Round((Get-Item $outExe).Length / 1MB, 1))) MB)"
