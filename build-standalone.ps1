param(
    [string]$OutputDir = "$PSScriptRoot\publish"
)

$ErrorActionPreference = "Stop"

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
