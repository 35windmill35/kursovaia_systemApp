# Возвращает базу и файлы настроек в состояние до demo-fill.ps1.
param([switch]$Yes)
. (Join-Path $PSScriptRoot 'common.ps1')

Assert-AppClosed
$dbBackup = Join-Path $BackupDir 'db.backup'
if (-not (Test-Path $dbBackup)) { throw "Нет сохранённой копии ($dbBackup). Возвращать нечего." }

$conn      = Get-ConnectionInfo
$psql      = Find-PgTool 'psql'
$pgRestore = Find-PgTool 'pg_restore'
Write-Host "База: $($conn.Database) на $($conn.Host):$($conn.Port)"
Write-Host "Будет восстановлено состояние из копии от $((Get-Item $dbBackup).LastWriteTime). Демо-данные и всё, что изменено после заполнения, удалятся."
if (-not $Yes) {
    $answer = Read-Host 'Продолжить? (y/n)'
    if ($answer -notin @('y', 'Y', 'д', 'Д')) { Write-Host 'Отменено.'; exit 1 }
}

# База: удалить таблицы и создать заново из копии одной транзакцией (при ошибке база не меняется)
Invoke-Pg $pgRestore @('--clean', '--if-exists', '--no-owner', '--single-transaction', '--no-password',
    '-d', $conn.Database, $dbBackup) $conn | Out-Null

# Файлы настроек: вернуть сохранённые, удалить появившиеся после заполнения
$saved = @()
$list = Join-Path $BackupDir 'files.txt'
if (Test-Path $list) { $saved = @(Get-Content $list -Encoding UTF8 | Where-Object { $_ }) }
foreach ($f in $UserFiles) {
    $target = Join-Path $UserDir $f
    if ($saved -contains $f) { Copy-Item (Join-Path $BackupDir $f) $target -Force }
    elseif (Test-Path $target) { Remove-Item $target }
}

$counts = Get-Counts $psql $conn
$done = "$BackupDir-restored-$(Get-Date -Format 'yyyy-MM-dd_HH-mm-ss')"
Rename-Item $BackupDir $done
Write-Host ''
Write-Host "Готово. В базе: $counts" -ForegroundColor Green
Write-Host "Копия оставлена в $done — её можно удалить."
