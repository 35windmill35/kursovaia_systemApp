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
└─ tests/
   └─ TaskPlanner.Core.Tests — xUnit-тесты ядра
```

Зависимости направлены внутрь: `App → Data → Core`, `App → Core`. Ядро не знает ни про WPF, ни про EF Core,
поэтому планировщик и службы тестируются без базы данных и интерфейса.

## Требования

- Windows 10/11, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), Visual Studio 2022 (или `dotnet` CLI)
- PostgreSQL 16, запущенный локально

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
   При первом запуске таблицы создаются автоматически.

Тесты: `dotnet test`.

## Соглашения

- Время в БД хранится в UTC (`timestamptz`), в интерфейсе показывается в местном времени.
- Имена таблиц и столбцов — `snake_case`, как на ER-диаграмме отчёта.
- Сообщения для пользователя — на русском; ошибки проверки данных бросаются как `ValidationException`.
- Новая логика — в `TaskPlanner.Core` с тестами, интерфейс только вызывает службы.
