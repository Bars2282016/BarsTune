param(
    [switch]$Run,
    [string]$SignPfx = $env:BARSTUNE_SIGN_PFX,
    [string]$SignPfxPassword = $env:BARSTUNE_SIGN_PFX_PASSWORD,
    [string]$SignThumbprint = $env:BARSTUNE_SIGN_THUMBPRINT,
    [string]$TimestampServer = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if ($env:BARSTUNE_TIMESTAMP_URL) {
    $TimestampServer = $env:BARSTUNE_TIMESTAMP_URL
}
if ($null -eq $SignPfxPassword) {
    $SignPfxPassword = ''
}

$dist = Join-Path $PSScriptRoot 'dist'
$tmp = Join-Path $PSScriptRoot 'dist.tmp'
$fxTmp = Join-Path $PSScriptRoot 'dist-fx.tmp'
$exe = Join-Path $dist 'BarsTune.exe'
$fxExe = Join-Path $dist 'BarsTune-fx.exe'

function Get-CodeSigningCertificate {
    if ($SignPfx -and $SignThumbprint) {
        throw 'Задайте что-то одно: BARSTUNE_SIGN_PFX или BARSTUNE_SIGN_THUMBPRINT.'
    }

    if ($SignPfx) {
        if (-not (Test-Path -LiteralPath $SignPfx)) {
            throw "Файл сертификата не найден: $SignPfx"
        }

        try {
            $flags = [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet
            $certificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
                $SignPfx, $SignPfxPassword, $flags)
        }
        catch {
            throw "Не удалось открыть PFX. Проверьте BARSTUNE_SIGN_PFX_PASSWORD. $($_.Exception.Message)"
        }

        if (-not $certificate.HasPrivateKey) {
            throw 'В PFX нет закрытого ключа — подписать им нельзя.'
        }

        return $certificate
    }

    if ($SignThumbprint) {
        $normalized = ($SignThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
        $certificate = @(
            Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -ErrorAction SilentlyContinue |
                Where-Object { $_.Thumbprint -eq $normalized -and $_.HasPrivateKey }
        ) | Select-Object -First 1

        if (-not $certificate) {
            throw "Сертификат с отпечатком $normalized не найден в хранилище или не содержит закрытого ключа."
        }

        return $certificate
    }

    return $null
}

function Test-CodeSigningCertificate($Certificate) {
    if ($null -eq $Certificate) {
        return
    }

    $usage = @($Certificate.EnhancedKeyUsageList | ForEach-Object { $_.ObjectId.Value })
    if ($usage.Count -gt 0 -and $usage -notcontains '1.3.6.1.5.5.7.3.3') {
        throw 'Сертификат не предназначен для подписи кода (нет EKU Code Signing).'
    }
}

function Invoke-CodeSigning([string]$Path) {
    if ($null -eq $script:signingCertificate) {
        return
    }

    Write-Host "Подписываю $(Split-Path $Path -Leaf)..." -ForegroundColor Cyan
    $signature = Set-AuthenticodeSignature -FilePath $Path `
        -Certificate $script:signingCertificate `
        -TimestampServer $TimestampServer `
        -HashAlgorithm SHA256 `
        -Force

    if ($signature.Status -ne 'Valid') {
        throw "Подпись не прошла проверку: $($signature.Status) — $($signature.StatusMessage)"
    }

    if (-not $signature.TimeStamperCertificate) {
        Write-Warning 'Подпись добавлена без метки времени — после истечения сертификата она станет недействительной.'
    }
    else {
        Write-Host '  подпись действительна, метка времени есть.' -ForegroundColor Green
    }
}

$signingCertificate = Get-CodeSigningCertificate
Test-CodeSigningCertificate $signingCertificate
if ($null -eq $signingCertificate) {
    Write-Host 'Подпись не настроена: задайте BARSTUNE_SIGN_PFX или BARSTUNE_SIGN_THUMBPRINT.' -ForegroundColor DarkGray
}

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

# Подписываем до копирования в dist: если подпись не удалась,
# прошлая релизная сборка останется нетронутой.
Invoke-CodeSigning (Join-Path $tmp 'BarsTune.exe')
Invoke-CodeSigning (Join-Path $fxTmp 'BarsTune.exe')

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
