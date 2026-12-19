using System.Globalization;
using System.Text;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Services;

/// <summary>Итог импорта задач из CSV.</summary>
public sealed record CsvImportResult(int Imported, IReadOnlyList<string> Errors);

/// <summary>
/// Экспорт и импорт задач в CSV (ФТ-6). Формат рассчитан на русский Excel:
/// разделитель «;», кодировка UTF-8 с BOM, даты «дд.ММ.гггг ЧЧ:мм» в местном времени.
/// Столбцы: Название; Описание; Категория; Срок; Приоритет; Оценка, мин; Статус.
/// </summary>
public sealed class TaskCsvService(TaskService tasks)
{
    public const char Separator = ';';
    public const string DateFormat = "dd.MM.yyyy HH:mm";
    public static readonly string[] Header = ["Название", "Описание", "Категория", "Срок", "Приоритет", "Оценка, мин", "Статус"];

    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    public async Task<string> ExportAsync(bool includeArchived, TimeZoneInfo zone, CancellationToken ct = default)
    {
        var list = await tasks.SearchAsync(new TaskFilter { IncludeArchived = includeArchived }, ct);
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(Separator, Header));
        foreach (var t in list)
        {
            sb.AppendLine(string.Join(Separator, new[]
            {
                t.Title,
                t.Description ?? string.Empty,
                t.Category?.Name ?? string.Empty,
                t.DueAt is { } due ? TimeZoneInfo.ConvertTime(due, zone).ToString(DateFormat, Ru) : string.Empty,
                PriorityName(t.Priority),
                t.EstimateMin?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                StatusName(t.Status)
            }.Select(Quote)));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Создаёт задачи из CSV. Строка с ошибкой пропускается (с сообщением), остальные импортируются.
    /// Обязателен только столбец «Название»; порядок столбцов берётся из заголовка.
    /// </summary>
    public async Task<CsvImportResult> ImportAsync(string csv, TimeZoneInfo zone, CancellationToken ct = default)
    {
        var rows = Parse(csv);
        if (rows.Count == 0)
            throw new ValidationException("Файл пустой.");

        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Col(string name) => header.IndexOf(name.ToLowerInvariant());
        var cTitle = Col("Название");
        if (cTitle < 0)
            throw new ValidationException("В первой строке нет столбца «Название». Ожидаются столбцы: " + string.Join("; ", Header) + ".");
        int cDesc = Col("Описание"), cCat = Col("Категория"), cDue = Col("Срок"), cPrio = Col("Приоритет"),
            cEst = Col("Оценка, мин"), cStatus = Col("Статус");

        var errors = new List<string>();
        var imported = 0;
        for (var i = 1; i < rows.Count; i++)
        {
            var r = rows[i];
            string Get(int c) => c >= 0 && c < r.Count ? r[c].Trim() : string.Empty;
            var line = i + 1;
            if (r.All(string.IsNullOrWhiteSpace))
                continue;
            try
            {
                DateTimeOffset? due = null;
                if (Get(cDue) is { Length: > 0 } dueText)
                {
                    if (!DateTime.TryParseExact(dueText, [DateFormat, "dd.MM.yyyy", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"], Ru,
                            DateTimeStyles.None, out var local))
                        throw new ValidationException($"срок «{dueText}» не в формате {DateFormat}");
                    if (local.TimeOfDay == TimeSpan.Zero && !dueText.Contains(':'))
                        local = local.AddHours(23).AddMinutes(59);
                    due = new DateTimeOffset(local, zone.GetUtcOffset(local));
                }

                int? estimate = null;
                if (Get(cEst) is { Length: > 0 } estText)
                {
                    if (!int.TryParse(estText, NumberStyles.None, CultureInfo.InvariantCulture, out var est))
                        throw new ValidationException($"оценка «{estText}» должна быть целым числом минут");
                    estimate = est;
                }

                Guid? categoryId = Get(cCat) is { Length: > 0 } cat ? (await tasks.GetOrCreateCategoryAsync(cat, ct)).Id : null;

                var task = await tasks.CreateAsync(new TaskDraft
                {
                    Title = Get(cTitle),
                    Description = Get(cDesc),
                    CategoryId = categoryId,
                    DueAt = due,
                    Priority = ParsePriority(Get(cPrio)),
                    EstimateMin = estimate
                }, ct);

                if (ParseStatus(Get(cStatus)) is { } status and not TaskItemStatus.New)
                    await tasks.SetStatusAsync(task.Id, status, ct);
                imported++;
            }
            catch (ValidationException ex)
            {
                errors.Add($"Строка {line}: {ex.Message.TrimEnd('.')}.");
            }
        }
        return new CsvImportResult(imported, errors);
    }

    /// <summary>Разбор CSV с кавычками (RFC 4180, разделитель «;»), переводы строк внутри кавычек допускаются.</summary>
    public static List<List<string>> Parse(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        text = text.TrimStart('\uFEFF');

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else field.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == Separator) { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                rows.Add(row); row = new List<string>();
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }

    private static string Quote(string value) =>
        value.IndexOfAny([Separator, '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    public static string PriorityName(TaskPriority p) => p switch
    {
        TaskPriority.Low => "Низкий",
        TaskPriority.High => "Высокий",
        TaskPriority.Critical => "Критический",
        _ => "Обычный"
    };

    public static string StatusName(TaskItemStatus s) => s switch
    {
        TaskItemStatus.InProgress => "В работе",
        TaskItemStatus.Done => "Выполнена",
        TaskItemStatus.Archived => "В архиве",
        _ => "Новая"
    };

    private static TaskPriority ParsePriority(string text) => text.ToLowerInvariant() switch
    {
        "" => TaskPriority.Normal,
        "низкий" or "low" or "1" => TaskPriority.Low,
        "обычный" or "normal" or "2" => TaskPriority.Normal,
        "высокий" or "high" or "3" => TaskPriority.High,
        "критический" or "critical" or "4" => TaskPriority.Critical,
        _ => throw new ValidationException($"неизвестный приоритет «{text}»")
    };

    private static TaskItemStatus? ParseStatus(string text) => text.ToLowerInvariant() switch
    {
        "" or "новая" => TaskItemStatus.New,
        "в работе" => TaskItemStatus.InProgress,
        "выполнена" => TaskItemStatus.Done,
        "в архиве" => TaskItemStatus.Archived,
        _ => throw new ValidationException($"неизвестный статус «{text}»")
    };
}
