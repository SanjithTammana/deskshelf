# DeskSpace v3 — Single-Command Programmatic Verification & Benchmark Gate
param(
    [switch]$SkipSmoke
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Write-Host '=== DeskSpace v3 Programmatic Verification ===' -ForegroundColor Cyan

Write-Host "`n[1/4] Track U Static, Security & Extractor Purity Checks..." -ForegroundColor Yellow
node (Join-Path $root 'browser\verify-track-u.mjs')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "`n[2/4] Browser 2,000-Step FSM + Headless Chromium Multi-Viewport/DPI UI Matrix..." -ForegroundColor Yellow
node (Join-Path $root 'browser\verify-fsm-and-ui.mjs')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "`n[3/4] C# Stage 1-3 + 30-Day SG0-SG7 Replay + 1,500-Step FSM + ControlWindow Unload + Security/Perf Probes..." -ForegroundColor Yellow
dotnet test (Join-Path $root 'tests\DeskSpace.Tests\DeskSpace.Tests.csproj') --logger "console;verbosity=normal"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipSmoke) {
    $armExe = Join-Path $root 'dist\win-arm64\DeskShelf.exe'
    if (Test-Path $armExe) {
        Write-Host "`n[4/4] Single-File win-arm64 Extraction Smoke..." -ForegroundColor Yellow
        $report = Join-Path $env:TEMP ('ds-smoke-' + [guid]::NewGuid().ToString('N') + '.txt')
        $proc = Start-Process -FilePath $armExe -ArgumentList '--deskspace-smoke', $report -Wait -PassThru
        if ($proc.ExitCode -ne 0 -or -not (Test-Path $report)) { throw "Smoke test failed (exit=$($proc.ExitCode))" }
        Get-Content $report
        Remove-Item $report -ErrorAction SilentlyContinue
    } else {
        Write-Host "`n[4/4] Skipped single-file smoke (dist\win-arm64\DeskShelf.exe not built)." -ForegroundColor DarkGray
    }
}

Write-Host "`n=== ALL PROGRAMMATIC VERIFICATION GATES PASSED ===" -ForegroundColor Green
