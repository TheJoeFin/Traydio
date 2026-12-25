<#
.SYNOPSIS
    Runs a local radio server whose "stations" misbehave on purpose, to test Traydio's playback
    retry and recovery with the real engines.

.DESCRIPTION
    Compiles ChallengingStationServer.cs in-process with Add-Type (no dotnet build or restore),
    generates a looping test tone with ffmpeg on first run, and serves each scenario on
    http://127.0.0.1:<Port>/<scenario>. Writes stations.m3u next to this script for
    Traydio's playlist import. Every connection is logged to the console and to logs\.

    Press Ctrl+C to stop. Run it in a fresh PowerShell each time: a type compiled by Add-Type
    cannot be replaced within the same session.

.PARAMETER Port
    Port to listen on (loopback only). Default 8517.

.PARAMETER RegenerateAudio
    Rebuild the test tone files even if they already exist.

.EXAMPLE
    pwsh -NoProfile -File tools\ChallengingStations\Start-ChallengingStations.ps1
#>
[CmdletBinding()]
param(
    [int] $Port = 8517,
    [switch] $RegenerateAudio
)

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$mediaDir = Join-Path $root 'media'
$logDir = Join-Path $root 'logs'
New-Item -ItemType Directory -Force -Path $mediaDir, $logDir | Out-Null

$audioSeconds = 32
$mp3Path = Join-Path $mediaDir 'tone-128k.mp3'
$aacPath = Join-Path $mediaDir 'tone-320k.aac'

if ($RegenerateAudio -or -not (Test-Path $mp3Path) -or -not (Test-Path $aacPath)) {
    $ffmpeg = Get-Command ffmpeg -ErrorAction SilentlyContinue
    if (-not $ffmpeg) {
        throw 'ffmpeg is needed once to generate the test tone. Install it (winget install Gyan.FFmpeg) and run again.'
    }

    # A whole-tone scale, one soft note per second, repeating every 8 seconds. Each note fades in
    # and out, so there are no clicks, and a gap, a repeat or a skip in playback is easy to hear.
    # Deliberately a tone and not noise: noise would sound like the app's own radio static.
    $expr = '0.3*sin(PI*mod(t,1))*sin(2*PI*t*262*pow(2,floor(mod(t,8))/6))'
    $source = "aevalsrc=exprs='$expr':s=44100:d=$audioSeconds"

    Write-Host 'Generating test tone (MP3 128k, AAC 320k ADTS)...'
    & $ffmpeg.Source -hide_banner -loglevel error -y -f lavfi -i $source -ac 2 `
        -c:a libmp3lame -b:a 128k -write_xing 0 -id3v2_version 0 $mp3Path
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to write $mp3Path" }

    & $ffmpeg.Source -hide_banner -loglevel error -y -f lavfi -i $source -ac 2 `
        -c:a aac -b:a 320k -f adts $aacPath
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed to write $aacPath" }
}

if (-not ('ChallengingStations.ChallengingStationServer' -as [type])) {
    Add-Type -Path (Join-Path $root 'ChallengingStationServer.cs')
}

$logPath = Join-Path $logDir ("server-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))
$server = [ChallengingStations.ChallengingStationServer]::new($Port, $mp3Path, $aacPath, [double]$audioSeconds, $logPath)

$m3uPath = Join-Path $root 'stations.m3u'
Set-Content -Path $m3uPath -Value $server.BuildM3u() -Encoding utf8NoBOM -NoNewline

$server.Start()

Write-Host ''
Write-Host "Challenging stations on $($server.BaseUrl)  (Ctrl+C to stop)"
Write-Host "Import into Traydio: $m3uPath"
Write-Host "Server log:          $logPath"
Write-Host ''
foreach ($scenario in $server.Scenarios) {
    Write-Host ("  {0,-20} {1}" -f $scenario.Path, $scenario.Description)
}
Write-Host ''

try {
    while ($true) {
        Start-Sleep -Milliseconds 250
    }
}
finally {
    $server.Stop()
}
