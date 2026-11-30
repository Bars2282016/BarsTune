# Что именно выполняет BarsTune

Все операции выполняются локально на компьютере. Приложению нужны права
администратора: без них не работают твики HKLM, службы, DISM, SFC, winget
и удаление пакетов.

## Диагностика

Только чтение, ничего не меняется:

- версия Windows — ключ `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion`;
- процессор, видеокарты — реестр;
- память — `GlobalMemoryStatusEx`;
- диски и схема разделов — PowerShell `Get-Disk`, `Get-PhysicalDisk`,
  `Get-Partition`;
- прошивка и Secure Boot — `GetFirmwareType` и ключ
  `HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State`;
- батарея — `GetSystemPowerStatus`;
- топ процессов — `Process.GetProcesses`.

## Восстановление

| Кнопка | Команда |
| --- | --- |
| Сбросить DNS | `ipconfig /flushdns` |
| Сбросить Winsock | `netsh winsock reset` |
| Сбросить TCP/IP | `netsh int ip reset` |
| Сбросить прокси | `netsh winhttp reset proxy` |
| Проверить SFC | `sfc /scannow` |
| Восстановить образ (DISM) | `DISM /Online /Cleanup-Image /RestoreHealth` |
| Создать точку восстановления | PowerShell `Checkpoint-Computer` |

`DISM /RestoreHealth` может скачивать компоненты из Windows Update.
Перед созданием точки восстановления BarsTune временно снимает ограничение
«не чаще раза в сутки» (`SystemRestorePointCreationFrequency`) и возвращает
прежнее значение после операции.

## Очистка

Удаляются только файлы, папки не трогаются, кроме пустых каталогов внутри
области очистки. Точки повторного разбора (junction/symlink) не обходятся.

| Область | Что удаляется |
| --- | --- |
| Временные файлы | `%TEMP%` |
| Temp Windows | `C:\Windows\Temp` |
| Кэш обновлений | `C:\Windows\SoftwareDistribution\Download` |
| Кэш миниатюр | `thumbcache_*`, `iconcache_*` в `%LOCALAPPDATA%\Microsoft\Windows\Explorer` |
| Кэш браузеров | `Cache`, `Code Cache`, `GPUCache` профилей Chrome и Edge |
| Кэш Store | `%LOCALAPPDATA%\Packages\Microsoft.WindowsStore_8wekyb3d8bbwe\LocalCache` |
| Отчёты об ошибках | `ReportArchive` и `ReportQueue` Windows Error Reporting |
| Старые компоненты | `DISM /Online /Cleanup-Image /StartComponentCleanup` |
| Корзина | `SHEmptyRecycleBin` |

## Твики

Полный каталог с точными значениями — [`Data/tweaks.json`](../Data/tweaks.json).
Кратко:

| Твик | Действие |
| --- | --- |
| telemetry | `AllowTelemetry=0`; службы `DiagTrack`, `dmwappushservice` → Disabled |
| ads | 4 значения `ContentDeliveryManager` → 0 |
| activity-history | `PublishUserActivities=0` |
| consumer-features | `DisableWindowsConsumerFeatures=1` |
| delivery-optimization | `DODownloadMode=0` |
| cortana | `AllowCortana=0` |
| cortana-remove | `Remove-AppxPackage` и `Remove-AppxProvisionedPackage` для Cortana (необратимо) |
| bing-search | `DisableSearchBoxSuggestions=1` |
| store-web-search | `DisableWebSearch=1` |
| widgets | `TaskbarDa=0` |
| file-extensions | `HideFileExt=0` |
| notifications | `ToastEnabled=0` |
| background-apps | `GlobalUserDisabled=1` |
| hibernation | `powercfg /hibernate off` (отключает и быстрый запуск) |
| xbox-services | службы `XblAuthManager`, `XblGameSave`, `XboxNetApiSvc` → Disabled |
| remote-registry | служба `RemoteRegistry` → Disabled |
| fax | служба `Fax` → Disabled |
| utc-time | `RealTimeIsUniversal=1` — только для двойной загрузки с Linux |
| game-dvr | `GameDVR_Enabled=0`, `AppCaptureEnabled=0` |
| max-performance | схема питания Ultimate Performance и настройки троттлинга |

Службы меняются через `sc stop` и значение `Start` в
`HKLM\SYSTEM\CurrentControlSet\Services\<имя>`. Перед изменением старое
значение записывается в журнал, поэтому откат возвращает именно его.

## Программы

```
winget install --id <winget-id> -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity
```

Список установленных определяется командой `winget list`; сравнение идёт по
точному идентификатору, поэтому `Telegram` не путается с `Telegram.Beta`.

## Резервные копии

Перед применением твиков в `Документы\BarsTune\backup-<дата>-<время>\`
выгружаются затронутые ключи реестра:

```
reg export <ключ> <файл>.reg /y
```

Восстановление — `reg import <файл>.reg` для каждого `.reg` из выбранной копии.

Для действий типа `service` выгружается ветка
`HKLM\SYSTEM\CurrentControlSet\Services\<имя>` — иначе у служб Xbox, факса и
удалённого реестра в копии не осталось бы ничего для ручного возврата. В
`info.txt` также записывается текущая схема питания
(`powercfg /getactivescheme`).

Журнал отката пишется атомарно (`.tmp` → `File.Replace`, предыдущая версия в
`.bak`). Если `journal.json` не читается, он восстанавливается из `.bak`;
если испорчены оба файла, откат блокируется и перечисляет затронутые твики.
