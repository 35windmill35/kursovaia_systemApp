using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Monitoring;

/// <summary>Что делать с отвлекающей программой в режиме фокуса.</summary>
public enum FocusAction
{
    /// <summary>Свернуть окно — ничего не теряется.</summary>
    Minimize,
    /// <summary>Попросить закрыться (WM_CLOSE) — программа может спросить о сохранении.</summary>
    Close
}

/// <summary>Параметры учёта времени и режима фокуса (ФТ-10, ФТ-11).</summary>
public sealed record MonitoringSettings
{
    /// <summary>Нельзя считать отвлекающими: оболочка Windows и сам планировщик.</summary>
    public static readonly IReadOnlySet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "taskplanner", "explorer", "dwm", "csrss", "winlogon", "system", "idle", "searchhost",
        "shellexperiencehost", "startmenuexperiencehost", "lockapp", "applicationframehost"
    };

    /// <summary>Учитывать активные программы во время работы.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Без ввода с клавиатуры и мыши дольше этого — бездействие, не входит в фактическое время.</summary>
    public TimeSpan IdleThreshold { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Имена процессов без «.exe», например «telegram».</summary>
    public IReadOnlyCollection<string> DistractingProcesses { get; init; } = [];

    public FocusAction FocusAction { get; init; } = FocusAction.Minimize;

    public bool IsDistracting(string? processName)
    {
        var name = NormalizeProcess(processName);
        return name.Length > 0 && !Protected.Contains(name)
               && DistractingProcesses.Any(p => string.Equals(NormalizeProcess(p), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>«Telegram.exe » → «telegram».</summary>
    public static string NormalizeProcess(string? name)
    {
        var s = (name ?? string.Empty).Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s.ToLowerInvariant();
    }
}

/// <summary>Один замер: какая программа на переднем плане и сколько длится бездействие.</summary>
public sealed record ActivitySample(DateTimeOffset At, string ProcessName, TimeSpan Idle);

/// <summary>Хранилище интервалов активности (таблица activity_interval).</summary>
public interface IActivityRepository
{
    Task AddAsync(ActivityInterval interval, CancellationToken ct = default);
    Task EndAsync(Guid intervalId, DateTimeOffset endAt, CancellationToken ct = default);

    /// <summary>Закрывает «висящие» интервалы сессии (остались после аварийного выхода).</summary>
    Task CloseOpenAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default);
}

/// <summary>Время по видам активности и самые отвлекающие программы.</summary>
public sealed record ActivityStats(
    TimeSpan Work,
    TimeSpan Distraction,
    TimeSpan Idle,
    IReadOnlyList<(string Process, TimeSpan Time)> TopDistractions)
{
    public static ActivityStats Empty { get; } = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, []);

    /// <summary>Фактическое время работы — без бездействия.</summary>
    public TimeSpan Active => Work + Distraction;

    /// <summary>Доля времени в посторонних программах от активного времени, 0…1.</summary>
    public double DistractionShare => Active > TimeSpan.Zero ? Distraction / Active : 0;

    /// <summary>Сводка по интервалам; незавершённые считаются до <paramref name="now"/>.</summary>
    public static ActivityStats Compute(IEnumerable<ActivityInterval> intervals, DateTimeOffset now)
    {
        var work = TimeSpan.Zero;
        var distraction = TimeSpan.Zero;
        var idle = TimeSpan.Zero;
        var byProcess = new Dictionary<string, TimeSpan>();
        foreach (var i in intervals)
        {
            var length = (i.EndAt ?? now) - i.StartAt;
            if (length <= TimeSpan.Zero)
                continue;
            switch (i.Kind)
            {
                case ActivityKind.Work:
                    work += length;
                    break;
                case ActivityKind.Idle:
                    idle += length;
                    break;
                case ActivityKind.Distraction:
                    distraction += length;
                    byProcess[i.ProcessName] = byProcess.GetValueOrDefault(i.ProcessName) + length;
                    break;
            }
        }
        var top = byProcess.OrderByDescending(p => p.Value).Take(5).Select(p => (p.Key, p.Value)).ToList();
        return new ActivityStats(work, distraction, idle, top);
    }
}

/// <summary>
/// Учёт активности внутри одной сессии работы (ФТ-11). Получает замеры раз в несколько секунд и ведёт
/// интервалы activity_interval: подряд идущие замеры одной программы и одного вида склеиваются в один интервал.
/// <list type="bullet">
/// <item>Бездействие (нет ввода дольше порога) начинается с момента последнего ввода, а не с момента замера.</item>
/// <item>Большой промежуток между замерами (сон компьютера, зависание) считается бездействием.</item>
/// </list>
/// Сам последний интервал закрывается вместе с сессией в одной транзакции (IWorkSessionRepository.EndAsync).
/// </summary>
public sealed class ActivityTracker(Guid sessionId, DateTimeOffset sessionStart, IActivityRepository repository,
    TimeSpan? sleepGap = null)
{
    /// <summary>Промежуток без замеров длиннее этого — компьютер спал: считаем бездействием.</summary>
    public static readonly TimeSpan DefaultSleepGap = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _sleepGap = sleepGap ?? DefaultSleepGap;

    /// <summary>Конец интервала всегда позже начала (ограничение в БД).</summary>
    private static readonly TimeSpan MinLength = TimeSpan.FromSeconds(1);

    private readonly List<ActivityInterval> _intervals = [];
    private DateTimeOffset? _lastAt;
    private DateTimeOffset _lastInputAt = DateTimeOffset.MinValue;
    private bool _finished;

    public ActivityInterval? Current { get; private set; }

    /// <summary>Все интервалы сессии (для живой статистики в панели сессии).</summary>
    public IReadOnlyList<ActivityInterval> Intervals => _intervals;

    public ActivityStats Stats(DateTimeOffset now) => ActivityStats.Compute(_intervals, now);

    public async Task SampleAsync(ActivitySample sample, MonitoringSettings settings, CancellationToken ct = default)
    {
        if (_finished || sample.At <= sessionStart)
            return;
        var at = sample.At;
        var process = MonitoringSettings.NormalizeProcess(sample.ProcessName);

        if (_lastAt is { } last && at - last > _sleepGap)
            await SwitchAsync(ActivityKind.Idle, process, last, at, ct);
        _lastAt = at;

        if (sample.Idle >= settings.IdleThreshold)
        {
            // Бездействие не может начаться раньше ввода, замеченного прошлыми замерами
            var idleSince = at - sample.Idle;
            await SwitchAsync(ActivityKind.Idle, process, idleSince > _lastInputAt ? idleSince : _lastInputAt, at, ct);
            return;
        }
        if (at - sample.Idle > _lastInputAt)
            _lastInputAt = at - sample.Idle;

        var kind = settings.IsDistracting(process) ? ActivityKind.Distraction : ActivityKind.Work;
        // после бездействия работа возобновилась в момент последнего ввода
        var since = Current is { Kind: ActivityKind.Idle } ? at - sample.Idle : at;
        await SwitchAsync(kind, process, since, at, ct);
    }

    /// <summary>Сессия завершается: дальше замеры не принимаются. Возвращает время окончания для открытого интервала.</summary>
    public void Finish(DateTimeOffset endedAt)
    {
        _finished = true;
        if (Current != null)
            Current.EndAt = endedAt > Current.StartAt ? endedAt : null;
        Current = null;
    }

    private async Task SwitchAsync(ActivityKind kind, string process, DateTimeOffset since, DateTimeOffset at,
        CancellationToken ct)
    {
        var name = process.Length > 0 ? process : "—";
        if (Current is { } cur && cur.Kind == kind && (kind == ActivityKind.Idle || cur.ProcessName == name))
            return; // то же занятие продолжается

        var boundary = since < sessionStart ? sessionStart : since;
        if (Current == null && kind != ActivityKind.Idle)
            boundary = _intervals.Count == 0 ? sessionStart : boundary; // первая работа — с начала сессии
        if (Current is { } open)
        {
            var min = open.StartAt + MinLength;
            if (boundary < min)
                boundary = min;
            if (boundary > at)
                boundary = at;
            if (boundary <= open.StartAt)
                return; // слишком короткое переключение — подождём следующего замера
            open.EndAt = boundary;
            await repository.EndAsync(open.Id, boundary, ct);
        }

        var next = new ActivityInterval
        {
            SessionId = sessionId,
            Kind = kind,
            ProcessName = name,
            StartAt = boundary
        };
        await repository.AddAsync(next, ct);
        _intervals.Add(next);
        Current = next;
    }
}
