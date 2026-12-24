param(
    [string]$OutputDir = "$PSScriptRoot\publish"
)

$ErrorActionPreference = "Stop"

$running = Get-Process -Name "DesktopRecorder" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Stopping running DesktopRecorder background tray instance before updating exe..." -ForegroundColor DarkYellow
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 500
}

Write-Host "Building standalone self-contained DesktopRecorder.exe (win-x64)..." -ForegroundColor Cyan

dotnet publish "$PSScriptRoot\src\DesktopRecorder\DesktopRecorder.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $OutputDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$exePath = Join-Path $OutputDir "DesktopRecorder.exe"
$sizeMb = [math]::Round((Get-Item $exePath).Length / 1MB, 2)
Write-Host "Success! Standalone executable created at:" -ForegroundColor Green
Write-Host "  $exePath ($sizeMb MB)" -ForegroundColor Yellow
