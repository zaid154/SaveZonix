# SaveZonix - FFmpeg & FFprobe Standalone Installer
$ErrorActionPreference = "Stop"

Write-Host "==========================================" -ForegroundColor Cyan
Write-Host "  SaveZonix FFmpeg & FFprobe Auto-Setup" -ForegroundColor Cyan
Write-Host "==========================================" -ForegroundColor Cyan

$projectRoot = Split-Path $PSScriptRoot -Parent
$ffmpegTarget = Join-Path $projectRoot "ffmpeg.exe"
$ffprobeTarget = Join-Path $projectRoot "ffprobe.exe"

if ((Test-Path $ffmpegTarget) -and (Test-Path $ffprobeTarget)) {
    Write-Host "[OK] ffmpeg.exe and ffprobe.exe are already present in project directory." -ForegroundColor Green
    exit 0
}

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$downloads = @(
    @{ Name = "ffmpeg.exe"; Url = "https://github.com/ffbinaries/ffbinaries-prebuilt/releases/download/v6.1/ffmpeg-6.1-win-64.zip"; Path = $ffmpegTarget },
    @{ Name = "ffprobe.exe"; Url = "https://github.com/ffbinaries/ffbinaries-prebuilt/releases/download/v6.1/ffprobe-6.1-win-64.zip"; Path = $ffprobeTarget }
)

foreach ($item in $downloads) {
    if (Test-Path $item.Path) {
        Write-Host "[OK] $($item.Name) already present." -ForegroundColor Green
        continue
    }

    $zipPath = Join-Path $projectRoot ($item.Name + "_temp.zip")
    try {
        Write-Host "Downloading $($item.Name)..." -ForegroundColor Yellow
        Invoke-WebRequest -Uri $item.Url -OutFile $zipPath -UseBasicParsing
        Write-Host "Extracting $($item.Name)..." -ForegroundColor Yellow
        Expand-Archive -Path $zipPath -DestinationPath $projectRoot -Force
    } catch {
        Write-Error "[ERROR] Failed installing $($item.Name): $($_.Exception.Message)"
        exit 1
    } finally {
        if (Test-Path $zipPath) {
            Remove-Item $zipPath -Force -ErrorAction SilentlyContinue
        }
    }

    if (-not (Test-Path $item.Path)) {
        Write-Error "[ERROR] $($item.Name) missing after extraction at $($item.Path)"
        exit 1
    }
    Write-Host "[SUCCESS] $($item.Name) installed to: $($item.Path)" -ForegroundColor Green
}

exit 0
