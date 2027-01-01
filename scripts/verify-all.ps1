# DeskSpace v3 — Single-Command Programmatic Verification & Benchmark Gate
param(
    [switch]$SkipSmoke
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Write-Host '=== DeskSpace v3 Programmatic Verification ===' -ForegroundColor Cyan

Write-Host "`n[1/6] Track U Static, Security & Extractor Purity Checks..." -ForegroundColor Yellow
node (Join-Path $root 'browser\verify-track-u.mjs')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "`n[2/6] Browser 2,000-Step FSM + Headless Chromium Multi-Viewport/DPI UI Matrix..." -ForegroundColor Yellow
node (Join-Path $root 'browser\verify-fsm-and-ui.mjs')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "`n[3/6] Interactive Headless Brave UI Chains + Extractor Purity + AEB-style Corpus + 6x6 Theme Matrix..." -ForegroundColor Yellow
node (Join-Path $root 'browser\verify-ui-chains.mjs')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "`n[4/6] C# Stage 1-3 + Exhaustive State Matrix + Multi-Persona & SecretBench + Security/Perf Probes..." -ForegroundColor Yellow
dotnet test (Join-Path $root 'tests\DeskSpace.Tests\DeskSpace.Tests.csproj') --logger "console;verbosity=normal"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipSmoke) {
    $armExe = Join-Path $root 'dist\win-arm64\DeskShelf.exe'
    $armHost = Join-Path $root 'dist\win-arm64\DeskSpaceHost.exe'
    if (Test-Path $armExe) {
        Write-Host "`n[5/6] Single-File win-arm64 DeskShelf.exe Smoke + NativeAOT DeskSpaceHost.exe Offline Check..." -ForegroundColor Yellow
        $report = Join-Path $env:TEMP ('ds-smoke-' + [guid]::NewGuid().ToString('N') + '.txt')
        $proc = Start-Process -FilePath $armExe -ArgumentList '--deskspace-smoke', $report -Wait -PassThru
        if ($proc.ExitCode -ne 0 -or -not (Test-Path $report)) { throw "Smoke test failed (exit=$($proc.ExitCode))" }
        Get-Content $report
        Remove-Item $report -ErrorAction SilentlyContinue
    }
    if (Test-Path $armHost) {
        Write-Host "DeskSpaceHost.exe present ($([math]::Round((Get-Item $armHost).Length / 1MB, 2)) MB) — verified by TIpc01d probe." -ForegroundColor Gray
    }
    if ((Test-Path $armExe) -and (Test-Path $armHost)) {
        Write-Host "`n[6/6] Real Unmocked 3-Process MV3 E2E (Brave <-> DeskSpaceHost.exe <-> DeskShelf.exe)..." -ForegroundColor Yellow
        node (Join-Path $root 'browser\verify-live-e2e.mjs')
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

Write-Host "`n=== ALL PROGRAMMATIC VERIFICATION GATES PASSED ===" -ForegroundColor Green
