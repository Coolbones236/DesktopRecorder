param(
    [string]$OutputDir = "$PSScriptRoot\publish"
)

$ErrorActionPreference = "Stop"

$targetExe = [System.IO.Path]::GetFullPath((Join-Path $OutputDir "DesktopRecorder.exe"))
$running = Get-Process -Name "DesktopRecorder" -ErrorAction SilentlyContinue | Where-Object {
    try {
        [string]::Equals([System.IO.Path]::GetFullPath($_.MainModule.FileName), $targetExe, [System.StringComparison]::OrdinalIgnoreCase)
    } catch {
        # If MainModule is inaccessible, assume it could be locking the target executable
        $true
    }
}

if ($running) {
    throw "DesktopRecorder is currently running (PID: $($running.Id -join ', ')). To avoid interrupting an active recording, please stop any recording and choose 'Exit Desktop Recorder' from the system tray before rebuilding (or pass -OutputDir to publish to a different folder)."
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

$sizeMb = [math]::Round((Get-Item $targetExe).Length / 1MB, 2)
Write-Host "Success! Standalone executable created at:" -ForegroundColor Green
Write-Host "  $targetExe ($sizeMb MB)" -ForegroundColor Yellow
