param(
    [string]$OutputPath = (Join-Path $PSScriptRoot 'BssV2rayTray.exe')
)
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$wpf = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\WPF'
$src = Join-Path $PSScriptRoot 'src'
$outDir = Split-Path -Parent $OutputPath
if ($outDir -and -not (Test-Path $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }

$sources = @(Get-ChildItem -Path $src -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName })

$argsList = @(
    '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/warnaserror+', '/utf8output',
    "/out:$OutputPath",
    "/win32icon:$(Join-Path $src 'tray.ico')",
    "/win32manifest:$(Join-Path $src 'app.manifest')",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll', '/r:System.Web.Extensions.dll', '/r:System.Security.dll',
    "/r:$(Join-Path $wpf 'UIAutomationClient.dll')",
    "/r:$(Join-Path $wpf 'UIAutomationTypes.dll')",
    "/r:$(Join-Path $wpf 'UIAutomationProvider.dll')"
) + $sources

& $csc @argsList
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Get-Item -LiteralPath $OutputPath | Select-Object FullName, Length
