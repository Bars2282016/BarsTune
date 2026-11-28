param(
    [switch]$Run
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$dist = Join-Path $PSScriptRoot 'dist'
$tmp = Join-Path $PSScriptRoot 'dist.tmp'
$exe = Join-Path $dist 'BarsTune.exe'

if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
New-Item -ItemType Directory -Path $dist -Force | Out-Null

dotnet publish -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $tmp

try {
    Copy-Item (Join-Path $tmp 'BarsTune.exe') $exe -Force -ErrorAction Stop
}
catch {
    Write-Host ""
    Write-Warning "Не удалось заменить $exe — приложение запущено."
    Write-Host "Новая сборка: $(Join-Path $tmp 'BarsTune.exe')" -ForegroundColor Yellow
    Write-Host "Закройте BarsTune и запустите build.ps1 ещё раз." -ForegroundColor Yellow
    exit 1
}

Remove-Item $tmp -Recurse -Force

Write-Host ""
Write-Host "Готово: $exe" -ForegroundColor Green

if ($Run -and (Test-Path $exe)) {
    Start-Process $exe
}
