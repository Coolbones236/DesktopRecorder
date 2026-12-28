[CmdletBinding()]
param(
    [string]$OutputDir = "$PSScriptRoot\publish",
    [switch]$RunTests,
    [switch]$CloseRunning,
    [switch]$Launch
)

$ErrorActionPreference = "Stop"

Write-Host ""
Write-Host "  OBINYX LABS // LITECAPTURE STANDALONE BUILDER" -ForegroundColor Magenta
Write-Host "  ---------------------------------------------" -ForegroundColor DarkGray

$projectPath = Join-Path $PSScriptRoot "src\DesktopRecorder\DesktopRecorder.csproj"
$resolvedOutputDir = [System.IO.Path]::GetFullPath($OutputDir)
$targetExe = Join-Path $resolvedOutputDir "DesktopRecorder.exe"

if ($RunTests) {
    Write-Host "  [1/2] Running headless verification tests..." -ForegroundColor Cyan
    dotnet test "$PSScriptRoot\DesktopRecorder.slnx" -c Release --filter "Category!=HardwareRequired" --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        throw "Test suite failed with exit code $LASTEXITCODE"
    }
}

$running = @(Get-Process -Name "DesktopRecorder" -ErrorAction SilentlyContinue | Where-Object {
    try {
        [string]::Equals([System.IO.Path]::GetFullPath($_.MainModule.FileName), $targetExe, [System.StringComparison]::OrdinalIgnoreCase)
    } catch {
        $true
    }
})

if ($running.Count -gt 0) {
    $pids = ($running | Select-Object -ExpandProperty Id) -join ", "
    $shouldClose = [bool]$CloseRunning

    if (-not $shouldClose -and [Environment]::UserInteractive -and -not [Console]::IsInputRedirected) {
        Write-Host ""
        Write-Host "  [!] Obinyx LiteCapture is currently running (PID: $pids)." -ForegroundColor Yellow
        Write-Host "      Closing it while actively recording will interrupt your capture." -ForegroundColor DarkYellow
        $reply = Read-Host "      Close the running instance and overwrite '$targetExe'? [y/N]"
        if ($reply -match '^(y|yes)$') {
            $shouldClose = $true
        }
    }

    if ($shouldClose) {
        Write-Host "  [*] Closing running Obinyx LiteCapture instance (PID: $pids)..." -ForegroundColor Yellow
        foreach ($proc in $running) {
            try {
                if ($proc.MainWindowHandle -ne 0) {
                    $null = $proc.CloseMainWindow()
                    if (-not $proc.WaitForExit(1500)) {
                        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
                    }
                } else {
                    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
                }
            } catch {
                Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
            }
        }
        Start-Sleep -Milliseconds 500
    } else {
        throw "Obinyx LiteCapture is currently running (PID: $pids). To avoid interrupting an active recording, stop any recording and choose 'Exit Obinyx LiteCapture' from the system tray, re-run with -CloseRunning, or pass -OutputDir <folder>."
    }
}

$stepLabel = if ($RunTests) { "[2/2]" } else { "[1/1]" }
Write-Host "  $stepLabel Publishing self-contained win-x64 single-file executable..." -ForegroundColor Cyan

dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $resolvedOutputDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$sizeMb = [math]::Round((Get-Item $targetExe).Length / 1MB, 2)
Write-Host ""
Write-Host "  [OK] Obinyx LiteCapture standalone executable ready:" -ForegroundColor Green
Write-Host "       $targetExe ($sizeMb MB)" -ForegroundColor White
Write-Host ""

if ($Launch) {
    Write-Host "  [*] Launching Obinyx LiteCapture..." -ForegroundColor Magenta
    Start-Process -FilePath $targetExe
}
