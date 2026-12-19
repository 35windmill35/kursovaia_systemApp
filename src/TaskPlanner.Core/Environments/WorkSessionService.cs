using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Environments;

/// <summary>Чем закончилась попытка открыть ресурс.</summary>
public enum LaunchStatus
{
    /// <summary>Запущен новый процесс — он «наш», его можно закрыть при завершении работы.</summary>
    Started,
    /// <summary>Программа уже была запущена — её окно выведено на передний план, закрывать её нельзя.</summary>
    AlreadyRunning,
    /// <summary>Открыто через оболочку (сайт, файл в уже открытой программе) — процесс не отслеживается.</summary>
    Opened,
    /// <summary>Не удалось открыть (нет файла, неверная команда…). Остальные ресурсы всё равно открываются.</summary>
    Failed
}

/// <summary>Результат открытия одного ресурса.</summary>
public sealed record LaunchOutcome(LaunchStatus Status, int? ProcessId = null, DateTime? StartTimeUtc = null, string? Error = null)
{
    public static LaunchOutcome Fail(string error) => new(LaunchStatus.Failed, Error: error);
}

/// <summary>
/// Системная часть: запуск и закрытие процессов. Реализация для Windows — в приложении (Win32 API),
/// в тестах — подделка. Процесс всегда определяется парой (PID, время запуска): PID может быть
/// переиспользован системой, и без времени запуска легко закрыть чужую программу.
/// </summary>
public interface IProcessLauncher
{
    LaunchOutcome Launch(Resource resource);

    /// <summary>Процесс с этим PID жив и запущен именно в это время.</summary>
    bool IsAlive(int processId, DateTime startTimeUtc);

    /// <summary>Вежливо просит закрыться (WM_CLOSE главным окнам). Программа может спросить о сохранении.</summary>
    void RequestClose(int processId, DateTime startTimeUtc);

    /// <summary>Ждёт завершения процесса; true — завершился.</summary>
    Task<bool> WaitForExitAsync(int processId, DateTime startTimeUtc, TimeSpan timeout, CancellationToken ct = default);

    /// <summary>Принудительно завершает процесс (только после подтверждения пользователя).</summary>
    void Kill(int processId, DateTime startTimeUtc);
}

public interface IWorkSessionRepository
{
    Task AddAsync(WorkSession session, CancellationToken ct = default);
    Task EndAsync(Guid sessionId, DateTimeOffset endedAt, CancellationToken ct = default);

    /// <summary>Незавершённая сессия (осталась, например, после аварийного выхода).</summary>
    Task<WorkSession?> GetOpenAsync(CancellationToken ct = default);

    /// <summary>Сессии, пересекающиеся с окном [from, to), вместе с интервалами активности (для аналитики).</summary>
    Task<IReadOnlyList<WorkSession>> ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

/// <summary>Процесс, открытый в рамках сессии.</summary>
public sealed record SessionProcess(Resource Resource, int ProcessId, DateTime StartTimeUtc)
{
    public string DisplayName => Resource.Target;
}

/// <summary>Строка отчёта о запуске окружения.</summary>
public sealed record LaunchReportItem(Resource Resource, LaunchOutcome Outcome);

/// <summary>Активная сессия работы над задачей.</summary>
public sealed class ActiveSession
{
    internal ActiveSession(WorkSession session, TaskItem task, string? environmentName)
    {
        Session = session;
        Task = task;
        EnvironmentName = environmentName;
    }

    public WorkSession Session { get; }
    public TaskItem Task { get; }
    public string? EnvironmentName { get; }
    public DateTimeOffset StartedAt => Session.StartedAt;

    /// <summary>Процессы, которые запустило приложение (реестр сессии: PID + время запуска).</summary>
    public List<SessionProcess> OwnProcesses { get; } = new();

    public List<LaunchReportItem> Report { get; } = new();

    /// <summary>Сессия восстановлена после перезапуска приложения — реестр процессов потерян.</summary>
    public bool IsRecovered { get; internal init; }
}

/// <summary>Итог завершения работы.</summary>
/// <param name="Duration">Длительность сессии.</param>
/// <param name="StillRunning">Наши программы, которые не закрылись сами (кандидаты на принудительное завершение).</param>
public sealed record EndSessionResult(TimeSpan Duration, IReadOnlyList<SessionProcess> StillRunning);

/// <summary>
/// «Начать работу» / «Завершить работу» (ФТ-8): таймер сессии, запуск окружения, закрытие только своих процессов.
/// </summary>
public sealed class WorkSessionService(
    ITaskRepository tasks,
    EnvironmentService environments,
    IWorkSessionRepository sessions,
    IProcessLauncher launcher,
    IClock clock)
{
    /// <summary>Сколько ждать, пока программы закроются сами.</summary>
    public static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    public ActiveSession? Active { get; private set; }

    public event Action? ActiveChanged;

    /// <summary>При запуске приложения подхватывает незавершённую сессию, чтобы её можно было завершить.</summary>
    public async Task RecoverAsync(CancellationToken ct = default)
    {
        if (Active != null || await sessions.GetOpenAsync(ct) is not { } open)
            return;
        var task = await tasks.GetAsync(open.TaskId, ct);
        if (task == null)
        {
            await sessions.EndAsync(open.Id, clock.Now.ToUniversalTime(), ct);
            return;
        }
        Active = new ActiveSession(open, task, null) { IsRecovered = true };
        ActiveChanged?.Invoke();
    }

    /// <summary>
    /// Начинает работу: запускает таймер (запись work_session), переводит задачу в «В работе»
    /// и открывает ресурсы окружения по порядку. Ресурс, который не удалось открыть, не прерывает запуск.
    /// </summary>
    public async Task<ActiveSession> StartAsync(Guid taskId, CancellationToken ct = default)
    {
        if (Active is { } current)
            throw new ValidationException($"Сначала завершите работу над «{current.Task.Title}».");

        var task = await tasks.GetAsync(taskId, ct) ?? throw new ValidationException("Задача не найдена.");
        if (task.IsClosed)
            throw new ValidationException("Задача уже закрыта.");

        var session = new WorkSession { TaskId = task.Id, StartedAt = clock.Now.ToUniversalTime() };
        await sessions.AddAsync(session, ct);

        if (task.Status == TaskItemStatus.New)
        {
            task.Status = TaskItemStatus.InProgress;
            await tasks.UpdateAsync(task, ct);
        }

        string? envName = task.EnvironmentId is { } envId ? (await environments.GetAsync(envId, ct))?.Name : null;
        var active = new ActiveSession(session, task, envName);

        foreach (var resource in await environments.GetLaunchListAsync(task, ct))
        {
            LaunchOutcome outcome;
            try
            {
                outcome = launcher.Launch(resource);
            }
            catch (Exception ex)
            {
                outcome = LaunchOutcome.Fail(ex.Message);
            }

            active.Report.Add(new LaunchReportItem(resource, outcome));
            if (outcome is { Status: LaunchStatus.Started, ProcessId: { } pid, StartTimeUtc: { } start })
                active.OwnProcesses.Add(new SessionProcess(resource, pid, start));
        }

        Active = active;
        ActiveChanged?.Invoke();
        return active;
    }

    public TimeSpan Elapsed => Active is { } a ? clock.Now - a.StartedAt : TimeSpan.Zero;

    /// <summary>
    /// Завершает работу: останавливает таймер и, если <paramref name="closePrograms"/>, просит закрыться
    /// только те программы, которые запустило приложение (и только если это всё ещё тот же процесс).
    /// Программы, уже открытые до начала работы, не трогаются.
    /// </summary>
    public async Task<EndSessionResult> EndAsync(bool closePrograms, CancellationToken ct = default)
    {
        var active = Active ?? throw new ValidationException("Нет активной работы.");
        var endedAt = clock.Now;
        await sessions.EndAsync(active.Session.Id, endedAt.ToUniversalTime(), ct);
        Active = null;
        ActiveChanged?.Invoke();

        var stillRunning = new List<SessionProcess>();
        if (closePrograms)
        {
            var alive = active.OwnProcesses.Where(p => launcher.IsAlive(p.ProcessId, p.StartTimeUtc)).ToList();
            foreach (var p in alive)
                launcher.RequestClose(p.ProcessId, p.StartTimeUtc);
            foreach (var p in alive)
                if (!await launcher.WaitForExitAsync(p.ProcessId, p.StartTimeUtc, CloseTimeout, ct))
                    stillRunning.Add(p);
        }

        return new EndSessionResult(endedAt - active.StartedAt, stillRunning);
    }

    /// <summary>Принудительно завершает программы, которые не закрылись сами (после подтверждения).</summary>
    public void ForceClose(IEnumerable<SessionProcess> processes)
    {
        foreach (var p in processes)
            if (launcher.IsAlive(p.ProcessId, p.StartTimeUtc))
                launcher.Kill(p.ProcessId, p.StartTimeUtc);
    }
}
