# Downloads the newest FFmpeg 9.x (LGPL, shared libraries and ffmpeg.exe) for Windows x64 and ARM64 into native\ffmpeg\<runtime>, where the build
# picks the DLLs up. Builds from BtbN/FFmpeg-Builds; run once per checkout (and in CI).
param([string[]]$Runtimes = @('win-x64', 'win-arm64'))
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Join-Path $PSScriptRoot '..\native\ffmpeg'
$names = @{ 'win-x64' = 'win64'; 'win-arm64' = 'winarm64' }
# BtbN keeps only the newest minor version of each major one (9.0 went away when 9.1 came): the newest 9.x is looked up,
# with 9.1 when the lookup fails. Minor versions keep the libraries' names (avcodec-63.dll), so the bindings still match.
$minor = '9.1'
try {
    $headers = if ($env:GITHUB_TOKEN) { @{ Authorization = "Bearer $env:GITHUB_TOKEN" } } else { @{} }
    $assets = (Invoke-RestMethod 'https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/tags/latest' -Headers $headers).assets.name
    $found = $assets | ForEach-Object { if ($_ -match '^ffmpeg-n(9\.\d+)-latest-win64-lgpl-shared-') { [version]$Matches[1] } } | Sort-Object -Descending | Select-Object -First 1
    if ($found) { $minor = "$found" }
} catch { Write-Host "Could not list the FFmpeg builds ($($_.Exception.Message)); trying $minor." }
foreach ($runtime in $Runtimes) {
    $target = Join-Path $root $runtime
    if ((Test-Path (Join-Path $target 'avcodec-*.dll')) -and (Test-Path (Join-Path $target 'ffmpeg.exe'))) { Write-Host "FFmpeg for $runtime is already there."; continue }
    $zip = Join-Path ([IO.Path]::GetTempPath()) "ffmpeg-$runtime.zip"
    $url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n$minor-latest-$($names[$runtime])-lgpl-shared-$minor.zip"
    Write-Host "Downloading $url"
    Invoke-WebRequest $url -OutFile $zip
    $staging = Join-Path ([IO.Path]::GetTempPath()) "ffmpeg-$runtime"
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
    Expand-Archive $zip $staging
    New-Item -ItemType Directory -Force $target | Out-Null
    Get-ChildItem $staging -Recurse -Filter *.dll | Where-Object { $_.Directory.Name -eq 'bin' } | Copy-Item -Destination $target
    # The command-line tool too: devices get songs converted (FLAC, Opus, AAC, MP3) through it.
    Get-ChildItem $staging -Recurse -Filter ffmpeg.exe | Where-Object { $_.Directory.Name -eq 'bin' } | Copy-Item -Destination $target
    Get-ChildItem $staging -Recurse -Filter LICENSE.txt | Select-Object -First 1 | Copy-Item -Destination (Join-Path $target 'LICENSE.txt')
    Remove-Item $zip, $staging -Recurse -Force
    Write-Host "FFmpeg for $runtime is in $target."
}
