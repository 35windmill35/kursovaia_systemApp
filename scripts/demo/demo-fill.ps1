# Заполняет базу демонстрационными данными для скриншотов.
# 1) сохраняет текущую базу и файлы настроек в %LocalAppData%\TaskPlanner\demo-backup;
# 2) очищает данные (задачи, окружения, календари, историю работы) и отключает подписки на календари;
# 3) загружает demo-data.sql.
# Вернуть всё как было: powershell -ExecutionPolicy Bypass -File scripts\demo\demo-reset.ps1
param([switch]$Yes)
. (Join-Path $PSScriptRoot 'common.ps1')

Assert-AppClosed
if (Test-Path (Join-Path $BackupDir 'db.backup')) {
    throw "Сохранённая копия уже есть ($BackupDir): демо-данные, видимо, уже загружены. Сначала верните базу скриптом demo-reset.ps1."
}

$conn    = Get-ConnectionInfo
$psql    = Find-PgTool 'psql'
$pgDump  = Find-PgTool 'pg_dump'
Write-Host "База: $($conn.Database) на $($conn.Host):$($conn.Port), пользователь $($conn.Username)"

$counts = Get-Counts $psql $conn
Write-Host "Сейчас в базе: $counts"
if (-not $Yes) {
    $answer = Read-Host 'Сохранить это состояние и заменить данные демонстрационными? (y/n)'
    if ($answer -notin @('y', 'Y', 'д', 'Д')) { Write-Host 'Отменено.'; exit 1 }
}

# 1. Копия базы и файлов настроек
New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null
$dbBackup = Join-Path $BackupDir 'db.backup'
try {
    Invoke-Pg $pgDump @('--format=custom', '--no-password', '-f', $dbBackup, $conn.Database) $conn | Out-Null
} catch {
    Remove-Item $dbBackup -ErrorAction SilentlyContinue
    throw "Не удалось сохранить базу, данные не изменены: $_"
}
$saved = @()
foreach ($f in $UserFiles) {
    $src = Join-Path $UserDir $f
    if (Test-Path $src) { Copy-Item $src (Join-Path $BackupDir $f) -Force; $saved += $f }
}
Set-Content -Path (Join-Path $BackupDir 'files.txt') -Value ($saved -join "`n") -Encoding UTF8
Write-Host "Копия сохранена: $BackupDir ($([math]::Round((Get-Item $dbBackup).Length / 1KB, 1)) КБ)"

# 2. Очистка данных и подписок на календари (своё расписание не попадёт на скриншоты)
Invoke-Pg $psql @('-d', $conn.Database, '-X', '-q', '-v', 'ON_ERROR_STOP=1', '-c',
    'TRUNCATE activity_interval, focus_period, work_session, plan_slot, calendar_event, dependency, resource, task, environment, category CASCADE;') $conn | Out-Null
$calendars = Join-Path $UserDir 'calendars.json'
if (Test-Path $calendars) { [IO.File]::WriteAllText($calendars, '[]', (New-Object Text.UTF8Encoding($false))) }

# 3. Демо-данные
Invoke-Pg $psql @('-d', $conn.Database, '-X', '-q', '-v', 'ON_ERROR_STOP=1', '-f', (Join-Path $PSScriptRoot 'demo-data.sql')) $conn | Out-Null
$counts = Get-Counts $psql $conn
Write-Host ''
Write-Host "Готово. Загружено: $counts" -ForegroundColor Green
Write-Host ''
Write-Host 'Дальше: запустите планировщик, импортируйте scripts\demo\demo-schedule.ics («Календарь» → «Календари…»)'
Write-Host 'и нажмите «Перепланировать» на экране «Сегодня». Вернуть как было: scripts\demo\demo-reset.ps1'
