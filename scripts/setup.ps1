<#
.SYNOPSIS
    Подготовка компьютера к запуску «Планировщика» (PLAN 1.12).

.DESCRIPTION
    1. Проверяет .NET 8 SDK, PostgreSQL и Python; недостающее предлагает установить через winget.
    2. Спрашивает пароль пользователя postgres (ввод скрыт), проверяет подключение
       и записывает строку подключения в src\TaskPlanner.App\appsettings.Local.json (файл не попадает в git).
    3. Ставит библиотеки модуля аналитики (pandas, NumPy).
    4. Собирает решение.

    База данных и таблицы создаются самим приложением при первом запуске.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\setup.ps1
#>
[CmdletBinding()]
param(
    [string]$DbHost = "localhost",
    [int]$Port = 5432,
    [string]$Database = "taskplanner",
    [string]$User = "postgres"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$localSettings = Join-Path $root "src\TaskPlanner.App\appsettings.Local.json"

function Write-Step([string]$text) { Write-Host ""; Write-Host "==> $text" -ForegroundColor White }
function Write-Ok([string]$text) { Write-Host "    [ok] $text" -ForegroundColor Green }
function Write-Warn([string]$text) { Write-Host "    [!] $text" -ForegroundColor Yellow }

function Test-Command([string]$name) { return [bool](Get-Command $name -ErrorAction SilentlyContinue) }

function Install-WithWinget([string]$id, [string]$what) {
    if (-not (Test-Command "winget")) {
        Write-Warn "winget не найден. Установите $what вручную и запустите скрипт ещё раз."
        return $false
    }
    $answer = Read-Host "    Установить $what через winget? (д/н)"
    if ($answer -notmatch '^(д|y|да|yes)$') { return $false }
    winget install --id $id --exact --accept-source-agreements --accept-package-agreements
    return ($LASTEXITCODE -eq 0)
}

# ---------------------------------------------------------------- 1. .NET 8 SDK
Write-Step ".NET 8 SDK"
$hasSdk = (Test-Command "dotnet") -and ((dotnet --list-sdks) -match '^8\.')
if ($hasSdk) { Write-Ok "найден" }
elseif (Install-WithWinget "Microsoft.DotNet.SDK.8" ".NET 8 SDK") {
    Write-Ok "установлен — откройте новое окно PowerShell и запустите скрипт ещё раз"; exit 0
}
else { Write-Warn "нужен .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0"; exit 1 }

# ---------------------------------------------------------------- 2. PostgreSQL
Write-Step "PostgreSQL"
$service = Get-Service -Name "postgresql*" -ErrorAction SilentlyContinue | Select-Object -First 1
if ($service) {
    if ($service.Status -ne "Running") {
        Write-Warn "служба $($service.Name) остановлена — запускаю (могут понадобиться права администратора)"
        try { Start-Service $service.Name } catch { Write-Warn "не удалось запустить службу: $($_.Exception.Message)" }
    }
    Write-Ok "служба $($service.Name)"
}
elseif (Install-WithWinget "PostgreSQL.PostgreSQL.16" "PostgreSQL 16") {
    Write-Ok "установлен. Пароль, заданный в установщике, понадобится на следующем шаге."
}
else { Write-Warn "PostgreSQL не найден: https://www.postgresql.org/download/windows/"; exit 1 }

# psql для проверки пароля: из PATH или из папки установки
$psql = (Get-Command psql -ErrorAction SilentlyContinue).Source
if (-not $psql) {
    $psql = Get-ChildItem "$env:ProgramFiles\PostgreSQL\*\bin\psql.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}

# ---------------------------------------------------------------- 3. Строка подключения
Write-Step "Подключение к базе ($User@$DbHost`:$Port/$Database)"
$writeSettings = $true
if (Test-Path $localSettings) {
    $answer = Read-Host "    appsettings.Local.json уже есть. Перезаписать строку подключения? (д/н)"
    $writeSettings = $answer -match '^(д|y|да|yes)$'
}

if ($writeSettings) {
    Write-Host "    Пароль пользователя $User (латиницей; ввод скрыт):"
    $secure = Read-Host -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }

    if ($password -match '[^\x20-\x7E]') {
        Write-Warn "в пароле есть не латинские символы — консольные программы PostgreSQL могут его не принять"
    }

    if ($psql) {
        $env:PGPASSWORD = $password
        try {
            & $psql -h $DbHost -p $Port -U $User -d postgres -w -tAc "select 1" 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) { Write-Ok "пароль подходит" }
            else { Write-Warn "не удалось войти с этим паролем — проверьте его; настройки всё равно будут записаны" }
        }
        finally { Remove-Item Env:\PGPASSWORD -ErrorAction SilentlyContinue }
    }

    # Значение в кавычках, если в пароле есть ; или кавычки (правила строки подключения Npgsql)
    $pwValue = $password
    if ($password -match '[;"''=]') { $pwValue = '"' + $password.Replace('"', '""') + '"' }
    $connection = "Host=$DbHost;Port=$Port;Database=$Database;Username=$User;Password=$pwValue"

    $settings = @{}
    if (Test-Path $localSettings) {
        try {
            $existing = Get-Content $localSettings -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($p in $existing.PSObject.Properties) { $settings[$p.Name] = $p.Value }
        } catch { Write-Warn "старый appsettings.Local.json не читается — будет создан заново" }
    }
    $settings["ConnectionStrings"] = @{ Default = $connection }
    $json = $settings | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText($localSettings, $json, (New-Object Text.UTF8Encoding $false))
    $password = $null; $connection = $null
    Write-Ok "записано в src\TaskPlanner.App\appsettings.Local.json"
}

# ---------------------------------------------------------------- 4. Python и аналитика
Write-Step "Python и библиотеки аналитики"
$py = $null
if (Test-Command "py") { $py = @("py", "-3") }
elseif ((Test-Command "python") -and ((python --version 2>&1) -match 'Python 3')) { $py = @("python") }

if (-not $py -and (Install-WithWinget "Python.Python.3.12" "Python 3.12")) {
    Write-Ok "Python установлен — откройте новое окно PowerShell и запустите скрипт ещё раз, чтобы поставить библиотеки"
}
elseif ($py) {
    $exe = $py[0]; $args0 = @(); if ($py.Count -gt 1) { $args0 = $py[1..($py.Count - 1)] }
    & $exe @args0 -m pip install --disable-pip-version-check -q -r (Join-Path $root "analytics\requirements.txt")
    if ($LASTEXITCODE -eq 0) { Write-Ok "pandas и NumPy установлены" }
    else { Write-Warn "pip завершился с ошибкой — «Аналитика» покажет сообщение вместо коэффициентов" }
}
else { Write-Warn "без Python приложение работает, кроме поправочных коэффициентов в «Аналитике»" }

# ---------------------------------------------------------------- 5. Сборка
Write-Step "Сборка"
Push-Location $root
try {
    dotnet build --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Warn "сборка не удалась — см. сообщения выше"; exit 1 }
    Write-Ok "готово"
}
finally { Pop-Location }

Write-Host ""
Write-Host "Запуск:  dotnet run --project src\TaskPlanner.App" -ForegroundColor White
