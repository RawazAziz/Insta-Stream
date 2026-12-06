param(
    [string]$Configuration = "Release",
    [string]$FfmpegPath = "",
    [string]$NdiDllPath = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$stagingApp = Join-Path $PSScriptRoot "staging\app"
$prereqsDir = Join-Path $PSScriptRoot "prereqs"
$vcRedist = Join-Path $prereqsDir "vc_redist.x64.exe"
$prereqFfmpeg = Join-Path $prereqsDir "ffmpeg.exe"
$prereqNdiDll = Join-Path $prereqsDir "Processing.NDI.Lib.x64.dll"

New-Item -ItemType Directory -Force -Path $prereqsDir | Out-Null
if ((Test-Path (Join-Path $stagingApp "ffmpeg.exe")) -and -not (Test-Path $prereqFfmpeg)) {
    Copy-Item (Join-Path $stagingApp "ffmpeg.exe") $prereqFfmpeg -Force
}
if ((Test-Path (Join-Path $stagingApp "Processing.NDI.Lib.x64.dll")) -and -not (Test-Path $prereqNdiDll)) {
    Copy-Item (Join-Path $stagingApp "Processing.NDI.Lib.x64.dll") $prereqNdiDll -Force
}

Write-Host "==> Publishing InstaStream.UI ($Configuration, win-x64, self-contained)..."
if (Test-Path $stagingApp) { Remove-Item -Recurse -Force $stagingApp }
New-Item -ItemType Directory -Force -Path $stagingApp | Out-Null

dotnet publish (Join-Path $root "src\InstaStream.UI\InstaStream.UI.csproj") `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -o $stagingApp

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

# Strip symbol files from installer staging cleanly without MSBuild toolset conflicts
Get-ChildItem -Path $stagingApp -Filter "*.pdb" -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

$ffmpegCandidates = @(
    $FfmpegPath,
    $env:FFMPEG_PATH,
    $prereqFfmpeg,
    ((Get-Command ffmpeg.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue)),
    "C:\Program Files\Insta Stream\ffmpeg.exe",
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

$ndiCandidates = @(
    $NdiDllPath,
    $env:NDI_DLL_PATH,
    $prereqNdiDll,
    ($(if ($env:NDI_SDK_DIR) { Join-Path $env:NDI_SDK_DIR "Bin\x64\Processing.NDI.Lib.x64.dll" })),
    ($(if ($env:NDI_RUNTIME_DIR_V6) { Join-Path $env:NDI_RUNTIME_DIR_V6 "Processing.NDI.Lib.x64.dll" })),
    "C:\Program Files\NDI\NDI 6 SDK\Bin\x64\Processing.NDI.Lib.x64.dll",
    "C:\Program Files\NDI\NDI 5 SDK\Bin\x64\Processing.NDI.Lib.x64.dll",
    "C:\Program Files\NDI\NDI 6 Runtime\v6\Processing.NDI.Lib.x64.dll",
    "C:\Program Files\NDI\NDI 5 Runtime\v5\Processing.NDI.Lib.x64.dll"
) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path $_) }

$resolvedNdi = $ndiCandidates | Select-Object -First 1
if ($resolvedNdi) {
    Copy-Item $resolvedNdi (Join-Path $stagingApp "Processing.NDI.Lib.x64.dll") -Force
    Write-Host "==> Bundling official NDI runtime: $resolvedNdi"
} else {
    Write-Host "==> Official NDI SDK DLL not found in prereqs/NDI SDK; users can install NDI Runtime from https://ndi.video/tools/"
}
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
$outBase = if ($issContent -match 'OutputBaseFilename=([^\r\n]+)') { $matches[1].Trim() } else { "InstaStreamSetup-1.0.4-x64" }
$outExe = Join-Path $PSScriptRoot "output\$outBase.exe"
$sha256 = (Get-FileHash -Path $outExe -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "==> Built installer: $outExe ($(([math]::Round((Get-Item $outExe).Length / 1MB, 1))) MB)"
Write-Host "==> SHA-256: $sha256  $outBase.exe"
