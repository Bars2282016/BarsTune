param(
    [switch]$Run
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$dist = Join-Path $PSScriptRoot 'dist'
$tmp = Join-Path $PSScriptRoot 'dist.tmp'
$fxTmp = Join-Path $PSScriptRoot 'dist-fx.tmp'
$exe = Join-Path $dist 'BarsTune.exe'
$fxExe = Join-Path $dist 'BarsTune-fx.exe'

if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
if (Test-Path $fxTmp) { Remove-Item $fxTmp -Recurse -Force }
New-Item -ItemType Directory -Path $dist -Force | Out-Null

# Самодостаточная сборка: работает без установленного .NET.
dotnet publish -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $tmp

# Framework-dependent: компактный exe, требует .NET 10 Desktop Runtime.
dotnet publish -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -o $fxTmp

try {
    Copy-Item (Join-Path $tmp 'BarsTune.exe') $exe -Force -ErrorAction Stop
    Copy-Item (Join-Path $fxTmp 'BarsTune.exe') $fxExe -Force -ErrorAction Stop
}
catch {
    Write-Host ""
    Write-Warning "Не удалось заменить $exe — приложение запущено."
    Write-Host "Новая сборка: $(Join-Path $tmp 'BarsTune.exe')" -ForegroundColor Yellow
    Write-Host "Закройте BarsTune и запустите build.ps1 ещё раз." -ForegroundColor Yellow
    exit 1
}

Remove-Item $tmp -Recurse -Force
Remove-Item $fxTmp -Recurse -Force

Write-Host ""
Write-Host "Готово: $exe" -ForegroundColor Green
Write-Host "Компактная версия: $fxExe (нужен .NET 10 Desktop Runtime)" -ForegroundColor Green

if ($Run -and (Test-Path $exe)) {
    Start-Process $exe
}
