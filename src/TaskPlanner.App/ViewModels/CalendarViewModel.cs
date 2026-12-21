using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Calendar;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;
using TaskPlanner.Data.Calendar;

namespace TaskPlanner.App.ViewModels;

/// <summary>Заголовок дня недели в сетке.</summary>
public sealed record CalendarDay(DateOnly Date, string Header, double X, bool IsToday, bool IsWorkday);

/// <summary>Подпись часа слева и горизонтальная линия.</summary>
public sealed record CalendarHour(string Text, double Y);

/// <summary>Блок в недельной сетке: слот плана (задача) или занятое время (событие календаря).</summary>
public sealed record CalendarBlock(
    AgendaEntry Entry, double X, double Y, double Width, double Height, string TimeText, string ToolTipText)
{
    public string Title => Entry.Title;
    public bool IsBusy => Entry.Kind == AgendaKind.Busy;
    public bool IsFixed => Entry.IsFixed;
    public bool IsDone => Entry.IsDone;
    public bool CanDrag => !IsBusy && Entry.SlotId != null && !IsDone;
}

/// <summary>Строка списка подписок на календари.</summary>
public sealed record SubscriptionRow(CalendarSubscription Subscription)
{
    public string Name => Subscription.Name;
    public string Source => Subscription.Source;
    public string ModeText => Subscription.Mode == CalendarImportMode.Busy ? "как занятое время" : "как задачи";
    public string LastText => Subscription.LastImportAt is { } at
        ? $"обновлён {at.ToLocalTime():dd.MM HH:mm}: {Subscription.LastResult}"
        : Subscription.LastResult ?? "ещё не импортирован";
}

/// <summary>
/// Раздел «Календарь» (ФТ-6): недельная сетка с планом и событиями, перенос задач мышью,
/// подписки на календари (.ics — файл или адрес), импорт/экспорт iCalendar и CSV.
/// </summary>
public partial class CalendarViewModel(
    PlanService planner,
    CalendarSyncService calendars,
    TaskCsvService csv,
    IDialogService dialogs,
    IClock clock,
    Services.Google.GoogleSignIn google) : PageViewModel
{
    // ------------------------------------------------------------------ Google Календарь (PLAN 2.14)

    [ObservableProperty] private bool _isGoogleSignedIn;
    [ObservableProperty] private string _googleStatus = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GoogleSignInCommand))]
    private bool _isGoogleBusy;

    private void RefreshGoogle()
    {
        IsGoogleSignedIn = google.IsSignedIn;
        GoogleStatus = !google.IsConfigured
            ? "Не настроен OAuth-клиент: Google:ClientId и Google:ClientSecret в appsettings.Local.json."
            : IsGoogleSignedIn ? "Вход выполнен, основной календарь подключён." : "Вход не выполнен.";
    }

    /// <summary>Вход через браузер; затем основной календарь подключается и сразу импортируется.</summary>
    [RelayCommand(CanExecute = nameof(CanGoogleSignIn))]
    private async Task GoogleSignInAsync()
    {
        IsGoogleBusy = true;
        SubscriptionError = null;
        GoogleStatus = "Откройте браузер и разрешите доступ к календарю…";
        try
        {
            await google.SignInAsync();
            var existing = (await calendars.ListAsync()).FirstOrDefault(s => s.Source == GoogleOAuth.PrimarySource);
            var sub = existing ?? await calendars.AddAsync("Google Календарь", GoogleOAuth.PrimarySource,
                CalendarImportMode.Busy, includeAllDay: false);
            var result = await calendars.SyncAsync(sub.Id);
            await planner.ReplanAsync();
            Status = $"Google Календарь подключён: {result}.";
        }
        catch (Exception ex)
        {
            SubscriptionError = ex.GetBaseException().Message;
        }
        finally
        {
            IsGoogleBusy = false;
            RefreshGoogle();
        }
        await LoadSubscriptionsAsync();
        await LoadWeekAsync();
    }

    private bool CanGoogleSignIn() => !IsGoogleBusy;

    [RelayCommand]
    private void GoogleSignOut()
    {
        if (!dialogs.Confirm("Выйти из Google? Импортированные события останутся до следующего обновления; " +
                             "чтобы убрать их из плана, отключите календарь «Google Календарь»."))
            return;
        google.SignOut();
        RefreshGoogle();
    }

    public const double TimeColumnWidth = 52;
    public const double DayWidth = 150;
    public const double HourHeight = 52;
    private const int SnapMinutes = 15;

    public override string Title => "Календарь";
    public override string Icon => "\uE787";

    public ObservableCollection<CalendarDay> Days { get; } = [];
    public ObservableCollection<CalendarHour> Hours { get; } = [];
    public ObservableCollection<CalendarBlock> Blocks { get; } = [];
    public ObservableCollection<SubscriptionRow> Subscriptions { get; } = [];

    public IReadOnlyList<Option<CalendarImportMode>> ImportModes { get; } =
    [
        new(CalendarImportMode.Busy, "Как занятое время"),
        new(CalendarImportMode.Tasks, "Как задачи (срок — конец события)")
    ];

    [ObservableProperty] private DateOnly _weekStart;
    [ObservableProperty] private string _weekTitle = string.Empty;
    [ObservableProperty] private double _gridWidth;
    [ObservableProperty] private double _gridHeight;
    [ObservableProperty] private double _nowY = -10000;
    [ObservableProperty] private double _nowX = -10000;
    [ObservableProperty] private bool _isCalendarsOpen;
    [ObservableProperty] private string? _status;

    [ObservableProperty] private string _newName = string.Empty;
    [ObservableProperty] private string _newSource = string.Empty;
    [ObservableProperty] private Option<CalendarImportMode>? _newMode;
    [ObservableProperty] private bool _newIncludeAllDay;
    [ObservableProperty] private string? _subscriptionError;

    private int _startHour = 8;
    private bool _initialized;

    public override async Task ActivateAsync()
    {
        if (!_initialized)
        {
            WeekStart = Monday(DateOnly.FromDateTime(clock.Now.Date));
            NewMode = ImportModes[0];
            _initialized = true;
        }
        await LoadWeekAsync();
        await LoadSubscriptionsAsync();
        RefreshGoogle();
    }

    // ------------------------------------------------------------------ неделя

    [RelayCommand]
    private Task PreviousWeekAsync() { WeekStart = WeekStart.AddDays(-7); return LoadWeekAsync(); }

    [RelayCommand]
    private Task NextWeekAsync() { WeekStart = WeekStart.AddDays(7); return LoadWeekAsync(); }

    [RelayCommand]
    private Task ThisWeekAsync() { WeekStart = Monday(DateOnly.FromDateTime(clock.Now.Date)); return LoadWeekAsync(); }

    [RelayCommand]
    private async Task ReplanAsync()
    {
        await RunAsync(async () =>
        {
            var r = await planner.ReplanAsync();
            Status = r.Warnings.Count == 0 ? "План перестроен." : $"План перестроен, предупреждений: {r.Warnings.Count} (см. «Сегодня»).";
        });
        await LoadWeekAsync();
    }

    /// <summary>
    /// Перенос блока мышью: смещение в пикселях переводится в дни и минуты (шаг 15 минут).
    /// Слот получает новое время и закрепляется — планировщик его больше не двигает.
    /// </summary>
    public async Task MoveBlockAsync(CalendarBlock block, double dx, double dy)
    {
        if (!block.CanDrag || block.Entry.SlotId is not { } slotId)
            return;
        var days = (int)Math.Round(dx / DayWidth);
        var minutes = (int)Math.Round(dy / HourHeight * 60 / SnapMinutes) * SnapMinutes;
        if (days == 0 && minutes == 0)
            return;

        var newStart = block.Entry.Start.AddDays(days).AddMinutes(minutes);
        await RunAsync(async () =>
        {
            await planner.MoveSlotAsync(slotId, newStart);
            await planner.ReplanAsync();
            Status = $"«{block.Title}» перенесено на {newStart.ToLocalTime():ddd dd.MM HH:mm} и закреплено.";
        });
        await LoadWeekAsync();
    }

    private async Task LoadWeekAsync()
    {
        var zone = planner.TimeZone;
        var today = DateOnly.FromDateTime(clock.Now.Date);
        var end = WeekStart.AddDays(6);
        WeekTitle = WeekStart.Month == end.Month
            ? $"{WeekStart.Day}–{end:d MMMM yyyy}"
            : $"{WeekStart:d MMMM} – {end:d MMMM yyyy}";

        try
        {
            var settings = await planner.GetSettingsAsync();
            var entries = await planner.GetEntriesAsync(planner.At(WeekStart), planner.At(WeekStart.AddDays(7)));

            // Видимые часы: рабочий день с запасом, но так, чтобы были видны все блоки недели.
            var workDays = settings.Schedule.Days.Values.ToList();
            var startHour = workDays.Count > 0 ? workDays.Min(w => w.Start.Hour) - 1 : 8;
            var endHour = workDays.Count > 0 ? workDays.Max(w => w.End.Hour + (w.End.Minute > 0 ? 1 : 0)) + 1 : 20;
            foreach (var e in entries)
            {
                var s = TimeZoneInfo.ConvertTime(e.Start, zone);
                var f = TimeZoneInfo.ConvertTime(e.End, zone);
                startHour = Math.Min(startHour, s.Hour);
                endHour = Math.Max(endHour, f.Date > s.Date ? 24 : f.Hour + (f.Minute > 0 ? 1 : 0));
            }
            _startHour = Math.Clamp(startHour, 0, 23);
            endHour = Math.Clamp(endHour, _startHour + 1, 24);

            Days.Clear();
            for (var i = 0; i < 7; i++)
            {
                var d = WeekStart.AddDays(i);
                Days.Add(new CalendarDay(d, $"{d:ddd, d MMM}", TimeColumnWidth + i * DayWidth, d == today,
                    settings.Schedule.Days.ContainsKey(d.DayOfWeek)));
            }
            Hours.Clear();
            for (var h = _startHour; h <= endHour; h++)
                Hours.Add(new CalendarHour($"{h:00}:00", (h - _startHour) * HourHeight));

            GridWidth = TimeColumnWidth + 7 * DayWidth;
            GridHeight = (endHour - _startHour) * HourHeight;

            Blocks.Clear();
            foreach (var block in Layout(entries, zone))
                Blocks.Add(block);

            var now = TimeZoneInfo.ConvertTime(clock.Now, zone);
            var nowDay = DateOnly.FromDateTime(now.Date);
            if (nowDay >= WeekStart && nowDay <= end)
            {
                NowX = TimeColumnWidth + (nowDay.DayNumber - WeekStart.DayNumber) * DayWidth;
                NowY = ((now.Hour - _startHour) * 60 + now.Minute) / 60.0 * HourHeight;
            }
            else
            {
                NowX = -10000;   // линия «сейчас» вне видимой недели
                NowY = -10000;
            }
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось загрузить неделю: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Раскладка блоков: по дню — столбец, по времени — высота. Пересекающиеся блоки одного дня
    /// делят ширину столбца (жадно, как в календарях Outlook/Google). События через полночь режутся по дням.
    /// </summary>
    private IEnumerable<CalendarBlock> Layout(IReadOnlyList<AgendaEntry> entries, TimeZoneInfo zone)
    {
        var pieces = new List<(int Day, double StartMin, double EndMin, AgendaEntry Entry)>();
        foreach (var e in entries)
        {
            var s = TimeZoneInfo.ConvertTime(e.Start, zone);
            var f = TimeZoneInfo.ConvertTime(e.End, zone);
            for (var d = DateOnly.FromDateTime(s.Date); d <= DateOnly.FromDateTime(f.Date); d = d.AddDays(1))
            {
                var dayIndex = d.DayNumber - WeekStart.DayNumber;
                if (dayIndex is < 0 or > 6) continue;
                var dayStart = d.ToDateTime(TimeOnly.MinValue);
                var from = Math.Max(0, (s.DateTime - dayStart).TotalMinutes);
                var to = Math.Min(24 * 60, (f.DateTime - dayStart).TotalMinutes);
                if (to > from)
                    pieces.Add((dayIndex, from, to, e));
            }
        }

        foreach (var day in pieces.GroupBy(p => p.Day))
        {
            var sorted = day.OrderBy(p => p.StartMin).ThenByDescending(p => p.EndMin).ToList();
            var cluster = new List<(int Day, double StartMin, double EndMin, AgendaEntry Entry, int Col)>();
            var clusterEnd = double.MinValue;

            IEnumerable<CalendarBlock> Flush()
            {
                var cols = cluster.Count == 0 ? 1 : cluster.Max(c => c.Col) + 1;
                foreach (var c in cluster)
                    yield return Block(c.Day, c.StartMin, c.EndMin, c.Entry, c.Col, cols, zone);
                cluster.Clear();
            }

            foreach (var p in sorted)
            {
                if (p.StartMin >= clusterEnd && cluster.Count > 0)
                    foreach (var b in Flush()) yield return b;
                var used = cluster.Where(c => c.EndMin > p.StartMin).Select(c => c.Col).ToHashSet();
                var col = 0;
                while (used.Contains(col)) col++;
                cluster.Add((p.Day, p.StartMin, p.EndMin, p.Entry, col));
                clusterEnd = Math.Max(clusterEnd, p.EndMin);
            }
            foreach (var b in Flush()) yield return b;
        }
    }

    private CalendarBlock Block(int day, double startMin, double endMin, AgendaEntry e, int col, int cols, TimeZoneInfo zone)
    {
        var width = (DayWidth - 6) / cols;
        var x = TimeColumnWidth + day * DayWidth + 3 + col * width;
        var y = (startMin - _startHour * 60) / 60 * HourHeight;
        var height = Math.Max(18, (endMin - startMin) / 60 * HourHeight - 2);
        var s = TimeZoneInfo.ConvertTime(e.Start, zone);
        var f = TimeZoneInfo.ConvertTime(e.End, zone);
        var time = $"{s:HH:mm}–{f:HH:mm}";
        var kind = e.Kind == AgendaKind.Busy ? "Занято (календарь)" : e.IsFixed ? "Закреплено" : "Запланировано — можно перетащить";
        return new CalendarBlock(e, x, y, width - 2, height, time, $"{e.Title}\n{time}\n{kind}");
    }

    private static DateOnly Monday(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    // ------------------------------------------------------------------ подписки

    [RelayCommand]
    private void ToggleCalendars() => IsCalendarsOpen = !IsCalendarsOpen;

    [RelayCommand]
    private void BrowseIcs()
    {
        if (dialogs.PickFile("Файл календаря", "Календарь iCalendar (*.ics)|*.ics|Все файлы|*.*") is { } path)
            NewSource = path;
    }

    [RelayCommand]
    private async Task AddSubscriptionAsync()
    {
        SubscriptionError = null;
        try
        {
            var sub = await calendars.AddAsync(NewName, NewSource, NewMode?.Value ?? CalendarImportMode.Busy, NewIncludeAllDay);
            NewName = string.Empty;
            NewSource = string.Empty;
            var result = await calendars.SyncAsync(sub.Id);
            Status = $"Календарь «{sub.Name}» подключён: {result}.";
            await planner.ReplanAsync();
        }
        catch (ValidationException ex)
        {
            SubscriptionError = ex.Message;
        }
        catch (Exception ex)
        {
            SubscriptionError = "Календарь добавлен, но импорт не удался: " + ex.GetBaseException().Message;
        }
        await LoadSubscriptionsAsync();
        await LoadWeekAsync();
    }

    [RelayCommand]
    private async Task SyncSubscriptionAsync(SubscriptionRow? row)
    {
        if (row == null) return;
        await RunAsync(async () =>
        {
            var result = await calendars.SyncAsync(row.Subscription.Id);
            await planner.ReplanAsync();
            Status = $"«{row.Name}»: {result}.";
        });
        await LoadSubscriptionsAsync();
        await LoadWeekAsync();
    }

    [RelayCommand]
    private async Task SyncAllAsync()
    {
        await RunAsync(async () =>
        {
            var report = await calendars.SyncAllAsync();
            await planner.ReplanAsync();
            Status = report.Count == 0 ? "Календари не подключены." : string.Join("; ", report.Select(r => $"«{r.Subscription.Name}»: {r.Result}"));
        });
        await LoadSubscriptionsAsync();
        await LoadWeekAsync();
    }

    [RelayCommand]
    private async Task RemoveSubscriptionAsync(SubscriptionRow? row)
    {
        if (row == null) return;
        if (!dialogs.Confirm($"Отключить календарь «{row.Name}»? Его события пропадут из плана. " +
                             "Задачи, созданные из событий, останутся."))
            return;
        await RunAsync(async () =>
        {
            await calendars.RemoveAsync(row.Subscription.Id);
            await planner.ReplanAsync();
        });
        await LoadSubscriptionsAsync();
        await LoadWeekAsync();
    }

    private async Task LoadSubscriptionsAsync()
    {
        try
        {
            Subscriptions.Clear();
            foreach (var s in await calendars.ListAsync())
                Subscriptions.Add(new SubscriptionRow(s));
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось прочитать список календарей: " + ex.GetBaseException().Message);
        }
    }

    // ------------------------------------------------------------------ импорт/экспорт

    [RelayCommand]
    private async Task ExportPlanAsync()
    {
        var path = dialogs.PickSaveFile("Экспорт плана", "Календарь iCalendar (*.ics)|*.ics", $"План {clock.Now:yyyy-MM-dd}.ics");
        if (path == null) return;
        await RunAsync(async () =>
        {
            var settings = await planner.GetSettingsAsync();
            var entries = await planner.GetEntriesAsync(clock.Now, clock.Now.AddDays(settings.HorizonDays));
            await File.WriteAllTextAsync(path, IcsFormat.ExportPlan(entries), new UTF8Encoding(false));
            Status = $"План сохранён: {path}. Файл можно импортировать в Google Календарь, Outlook или телефон.";
        });
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        var path = dialogs.PickSaveFile("Экспорт задач", "CSV для Excel (*.csv)|*.csv", $"Задачи {clock.Now:yyyy-MM-dd}.csv");
        if (path == null) return;
        await RunAsync(async () =>
        {
            var text = await csv.ExportAsync(includeArchived: false, planner.TimeZone);
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(true));   // BOM — чтобы Excel понял кириллицу
            Status = $"Задачи сохранены: {path}.";
        });
    }

    [RelayCommand]
    private async Task ImportCsvAsync()
    {
        var path = dialogs.PickFile("Импорт задач из CSV", "CSV (*.csv)|*.csv|Все файлы|*.*");
        if (path == null) return;
        await RunAsync(async () =>
        {
            var result = await csv.ImportAsync(await File.ReadAllTextAsync(path), planner.TimeZone);
            await planner.ReplanAsync();
            var message = $"Импортировано задач: {result.Imported}.";
            if (result.Errors.Count > 0)
                message += "\n\nПропущены строки:\n" + string.Join("\n", result.Errors.Take(15)) +
                           (result.Errors.Count > 15 ? $"\n…и ещё {result.Errors.Count - 15}" : string.Empty);
            dialogs.ShowInfo(message, "Импорт задач");
            Status = $"Импортировано задач: {result.Imported}.";
        });
        await LoadWeekAsync();
    }

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (ValidationException ex)
        {
            dialogs.ShowInfo(ex.Message);
        }
        catch (Exception ex)
        {
            dialogs.ShowError(ex.GetBaseException().Message);
        }
    }
}
