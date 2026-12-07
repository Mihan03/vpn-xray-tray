param(
    [string]$Version = '2.0.0',
    [switch]$SkipTest,
    [switch]$AlsoZip
)
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$stage = Join-Path $dist 'stage'
$stageBin = Join-Path $stage 'bin'
$xraySrc = Join-Path $root 'bin\xray.exe'
$issPath = Join-Path $root 'installer\setup.iss'

if (-not (Test-Path -LiteralPath $xraySrc)) {
    throw "Не найден $xraySrc — поместите xray.exe в папку bin\."
}

if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stageBin | Out-Null

$exePath = Join-Path $stage 'VpnXray.exe'
Write-Host "1. Сборка VpnXray.exe..."
& (Join-Path $root 'build.ps1') -OutputPath $exePath | Out-Null
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "2. Копирование bin\xray.exe..."
Copy-Item -LiteralPath $xraySrc -Destination (Join-Path $stageBin 'xray.exe') -Force

if (-not $SkipTest) {
    Write-Host "3. Проверка --self-test..."
    $testLog = Join-Path $env:TEMP 'vpnxray-pack-selftest.txt'
    if (Test-Path -LiteralPath $testLog) { Remove-Item -LiteralPath $testLog -Force }
    $p = Start-Process -FilePath $exePath -ArgumentList '--self-test', ('"' + $testLog + '"') -WindowStyle Hidden -Wait -PassThru
    if ($p.ExitCode -ne 0) {
        if (Test-Path -LiteralPath $testLog) { Get-Content -LiteralPath $testLog -Encoding UTF8 }
        throw "Self-test завершился с кодом $($p.ExitCode)"
    }
    $passCount = @(Get-Content -LiteralPath $testLog -Encoding UTF8 | Where-Object { $_ -like 'PASS *' }).Count
    Write-Host "   Self-test пройден: $passCount PASS"
}

$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    throw "Не найден компилятор Inno Setup (ISCC.exe). Установите его: winget install JRSoftware.InnoSetup --scope user"
}

Write-Host "4. Сборка установщика Inno Setup..."
& $iscc "/DAppVersion=$Version" "/DStageDir=$stage" "/DOutDir=$dist" "/DIconFile=$(Join-Path $root 'src\tray.ico')" $issPath
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$setupFile = Join-Path $dist "VpnXray-Setup-$Version.exe"
Get-Item -LiteralPath $setupFile | Select-Object FullName, @{N='SizeMB';E={[Math]::Round($_.Length / 1MB, 2)}}

if ($AlsoZip) {
    $zipFile = Join-Path $dist "VpnXray-Portable-$Version.zip"
    if (Test-Path -LiteralPath $zipFile) { Remove-Item -LiteralPath $zipFile -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipFile -CompressionLevel Optimal
    Get-Item -LiteralPath $zipFile | Select-Object FullName, @{N='SizeMB';E={[Math]::Round($_.Length / 1MB, 2)}}
}
