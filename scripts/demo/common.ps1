# Общие функции для demo-fill.ps1 и demo-reset.ps1.
$ErrorActionPreference = 'Stop'
$OutputEncoding = [Console]::OutputEncoding = [Text.Encoding]::UTF8

$RepoRoot   = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$AppDir     = Join-Path $RepoRoot 'src\TaskPlanner.App'
$UserDir    = Join-Path $env:LOCALAPPDATA 'TaskPlanner'
$BackupDir  = Join-Path $UserDir 'demo-backup'
$UserFiles  = @('settings.json', 'calendars.json', 'app.json')

function Get-ConnectionInfo {
    $value = $null
    foreach ($name in @('appsettings.Local.json', 'appsettings.json')) {
        $path = Join-Path $AppDir $name
        if (-not (Test-Path $path)) { continue }
        $json = Get-Content $path -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($json.ConnectionStrings -and $json.ConnectionStrings.Default) { $value = $json.ConnectionStrings.Default; break }
    }
    if (-not $value) { throw 'Не найдена строка подключения ConnectionStrings:Default (appsettings.Local.json).' }

    $info = @{ Host = 'localhost'; Port = '5432'; Database = 'taskplanner'; Username = 'postgres'; Password = '' }
    $pattern = '\s*(?<k>[^=;]+?)\s*=\s*(?<v>"(?:[^"]|"")*"|''(?:[^'']|'''')*''|[^;]*)\s*(;|$)'
    foreach ($m in [regex]::Matches($value, $pattern)) {
        $v = $m.Groups['v'].Value
        if ($v.Length -ge 2 -and $v[0] -eq '"') { $v = $v.Substring(1, $v.Length - 2).Replace('""', '"') }
        elseif ($v.Length -ge 2 -and $v[0] -eq "'") { $v = $v.Substring(1, $v.Length - 2).Replace("''", "'") }
        switch -Regex ($m.Groups['k'].Value.Trim().ToLowerInvariant()) {
            '^(host|server)$'                     { $info.Host = $v }
            '^port$'                              { $info.Port = $v }
            '^(database|db)$'                     { $info.Database = $v }
            '^(username|user id|userid|user)$'    { $info.Username = $v }
            '^(password|pwd)$'                    { $info.Password = $v }
        }
    }
    return $info
}

function Find-PgTool([string]$name) {
    $candidates = @()
    foreach ($base in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        if ($base -and (Test-Path (Join-Path $base 'PostgreSQL'))) {
            $candidates += Get-ChildItem (Join-Path $base 'PostgreSQL') -Directory -ErrorAction SilentlyContinue |
                Sort-Object { [int]($_.Name -replace '\D.*$', '0') } -Descending |
                ForEach-Object { Join-Path $_.FullName "bin\$name.exe" } | Where-Object { Test-Path $_ }
        }
    }
    if ($candidates) { return $candidates[0] }
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "Не найден $name. Он ставится вместе с PostgreSQL (C:\Program Files\PostgreSQL\<версия>\bin)."
}

function Invoke-Pg([string]$tool, [string[]]$arguments, $conn) {
    $env:PGPASSWORD = $conn.Password
    $env:PGCLIENTENCODING = 'UTF8'
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'   # в Windows PowerShell 5.1 любая строка в stderr иначе прерывает скрипт
    try {
        $output = & $tool -h $conn.Host -p $conn.Port -U $conn.Username @arguments 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
        Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
    }
    if ($code -ne 0) { throw (($output | Out-String).Trim()) }
    return $output
}

function Assert-AppClosed {
    $running = Get-Process -Name 'TaskPlanner' -ErrorAction SilentlyContinue
    if ($running) {
        throw 'Планировщик запущен. Закройте его (значок в трее → «Выход») и запустите скрипт ещё раз.'
    }
}

# Текст запросов — только латиница: Windows PowerShell передаёт аргументы программам в кодировке Windows-1251.
function Get-Counts([string]$psql, $conn) {
    $row = Invoke-Pg $psql @('-d', $conn.Database, '-X', '-At', '-F', ' ', '-c',
        'SELECT (SELECT count(*) FROM task), (SELECT count(*) FROM calendar_event), (SELECT count(*) FROM environment), (SELECT count(*) FROM work_session), (SELECT count(*) FROM focus_period)') $conn
    $n = ("$row".Trim()) -split '\s+'
    return "задач: $($n[0]), событий календаря: $($n[1]), окружений: $($n[2]), сессий работы: $($n[3]), периодов фокуса: $($n[4])"
}
