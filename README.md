# Планировщик задач и рабочего окружения

Курсовая работа (СПбГУАП): десктопное приложение для Windows, которое объединяет менеджер задач,
интеллектуальный планировщик и управление рабочим окружением.

Ход работ и распределение пунктов — в [PLAN.md](PLAN.md). **Прежде чем браться за задачу, проверьте её статус там.**

## Структура

```
TaskPlanner.sln
├─ src/
│  ├─ TaskPlanner.Core   — сущности, интерфейсы, бизнес-логика и алгоритмы (без внешних зависимостей)
│  ├─ TaskPlanner.Data   — EF Core + PostgreSQL (Npgsql): AppDbContext, репозитории
│  └─ TaskPlanner.App    — WPF (MVVM, CommunityToolkit.Mvvm), запуск, DI, окна и разделы
├─ analytics/            — модуль аналитики на Python (pandas, NumPy), контракт — analytics/README.md
└─ tests/
   └─ TaskPlanner.Core.Tests — xUnit-тесты ядра
```

Зависимости направлены внутрь: `App → Data → Core`, `App → Core`. Ядро не знает ни про WPF, ни про EF Core,
поэтому планировщик и службы тестируются без базы данных и интерфейса.

## Требования

- Windows 10/11, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), Visual Studio 2022 (или `dotnet` CLI)
- PostgreSQL 16, запущенный локально
- Для раздела «Аналитика»: [Python 3.12](https://www.python.org/downloads/) (при установке отметьте «Add python.exe to PATH»)
  и библиотеки модуля аналитики:
  ```
  pip install -r analytics\requirements.txt
  ```
  Без Python приложение работает, только на экране «Аналитика» вместо коэффициентов будет сообщение.
  Если Python установлен не в PATH, укажите путь в `appsettings.Local.json`: `"Analytics": { "PythonPath": "C:\\…\\python.exe" }`.

## Запуск

1. Создайте базу (или используйте существующего пользователя):
   ```sql
   CREATE DATABASE taskplanner;
   ```
2. Строка подключения по умолчанию — в `src/TaskPlanner.App/appsettings.json`
   (`Host=localhost;Database=taskplanner;Username=postgres;Password=postgres`).
   Если у вас другой пароль, **не меняйте общий файл**, а создайте рядом `appsettings.Local.json`
   (он в `.gitignore`):
   ```json
   { "ConnectionStrings": { "Default": "Host=localhost;Port=5432;Database=taskplanner;Username=postgres;Password=ВАШ_ПАРОЛЬ" } }
   ```
3. Соберите и запустите:
   ```
   dotnet build
   dotnet run --project src/TaskPlanner.App
   ```
   При первом запуске база и таблицы создаются автоматически, при обновлении приложения схема
   доводится миграциями EF Core — данные сохраняются.

Тесты: `dotnet test` (проекты `TaskPlanner.Core.Tests` и `TaskPlanner.Data.Tests`) и `python -m pytest` в папке `analytics`.

## Изменение схемы БД

Схема ведётся миграциями EF Core (`src/TaskPlanner.Data/Migrations`). После изменения сущностей или `AppDbContext`:

```
dotnet tool install --global dotnet-ef --version 8.0.11   # один раз
dotnet ef migrations add ИмяИзменения --project src/TaskPlanner.Data
```

Миграция применится сама при следующем запуске приложения. Базы, созданные до появления миграций,
переводятся на них автоматически (`DatabaseInitializer`).

## Файлы пользователя

Настройки планировщика и подключённые календари хранятся у каждого свои:
`%LocalAppData%\TaskPlanner\settings.json` и `calendars.json`.

## Соглашения

- Время в БД хранится в UTC (`timestamptz`), в интерфейсе показывается в местном времени.
- Имена таблиц и столбцов — `snake_case`, как на ER-диаграмме отчёта.
- Сообщения для пользователя — на русском; ошибки проверки данных бросаются как `ValidationException`.
- Новая логика — в `TaskPlanner.Core` с тестами, интерфейс только вызывает службы.
