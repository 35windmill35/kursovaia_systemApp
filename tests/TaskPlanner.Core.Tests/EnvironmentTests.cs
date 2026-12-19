using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public sealed class InMemoryEnvironmentRepository : IEnvironmentRepository
{
    public List<TaskEnvironment> Environments { get; } = new();
    public List<Resource> TaskResources { get; } = new();

    public Task<IReadOnlyList<TaskEnvironment>> ListAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TaskEnvironment>>(Environments.ToList());

    public Task<TaskEnvironment?> GetAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(Environments.FirstOrDefault(e => e.Id == id));

    public Task SaveAsync(TaskEnvironment environment, CancellationToken ct = default)
    {
        Environments.RemoveAll(e => e.Id == environment.Id);
        Environments.Add(environment);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        Environments.RemoveAll(e => e.Id == id);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Resource>> ListTaskResourcesAsync(Guid taskId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Resource>>(TaskResources.Where(r => r.TaskId == taskId).ToList());

    public Task ReplaceTaskResourcesAsync(Guid taskId, IReadOnlyList<Resource> resources, CancellationToken ct = default)
    {
        TaskResources.RemoveAll(r => r.TaskId == taskId);
        TaskResources.AddRange(resources);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryWorkSessionRepository : IWorkSessionRepository
{
    public List<WorkSession> Sessions { get; } = new();

    public Task AddAsync(WorkSession session, CancellationToken ct = default)
    {
        Sessions.Add(session);
        return Task.CompletedTask;
    }

    public Task EndAsync(Guid sessionId, DateTimeOffset endedAt, CancellationToken ct = default)
    {
        Sessions.Single(s => s.Id == sessionId).EndedAt = endedAt;
        return Task.CompletedTask;
    }

    public Task<WorkSession?> GetOpenAsync(CancellationToken ct = default) =>
        Task.FromResult(Sessions.FirstOrDefault(s => s.EndedAt == null));

    public Task<IReadOnlyList<WorkSession>> ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<WorkSession>>(Sessions.Where(s => s.StartedAt < to && (s.EndedAt == null || s.EndedAt > from)).ToList());
}

/// <summary>
/// Поддельная системная часть. По цели ресурса решает, что «произошло»:
/// "missing…" — ошибка, "running…" — уже запущена, "https://…" — открыто оболочкой, остальное — новый процесс.
/// Процессы с целью "stubborn…" не закрываются по WM_CLOSE.
/// </summary>
public sealed class FakeProcessLauncher : IProcessLauncher
{
    private int _nextPid = 1000;
    private static readonly DateTime T0 = new(2026, 12, 21, 6, 0, 0, DateTimeKind.Utc);

    public Dictionary<int, (DateTime Start, string Target)> Alive { get; } = new();
    public List<string> Launched { get; } = new();
    public List<int> CloseRequested { get; } = new();
    public List<int> Killed { get; } = new();

    public LaunchOutcome Launch(Resource resource)
    {
        Launched.Add(resource.Target);
        if (resource.Target.StartsWith("missing"))
            return LaunchOutcome.Fail("Файл не найден");
        if (resource.Target.StartsWith("throws"))
            throw new InvalidOperationException("Сбой системы");
        if (resource.Target.StartsWith("running"))
            return new LaunchOutcome(LaunchStatus.AlreadyRunning, 42, T0);
        if (resource.Type == ResourceType.Url)
            return new LaunchOutcome(LaunchStatus.Opened);

        var pid = _nextPid++;
        var start = T0.AddSeconds(pid);
        Alive[pid] = (start, resource.Target);
        return new LaunchOutcome(LaunchStatus.Started, pid, start);
    }

    public bool IsAlive(int processId, DateTime startTimeUtc) =>
        Alive.TryGetValue(processId, out var p) && p.Start == startTimeUtc;

    public void RequestClose(int processId, DateTime startTimeUtc)
    {
        CloseRequested.Add(processId);
        if (IsAlive(processId, startTimeUtc) && !Alive[processId].Target.StartsWith("stubborn"))
            Alive.Remove(processId);
    }

    public Task<bool> WaitForExitAsync(int processId, DateTime startTimeUtc, TimeSpan timeout, CancellationToken ct = default) =>
        Task.FromResult(!IsAlive(processId, startTimeUtc));

    public void Kill(int processId, DateTime startTimeUtc)
    {
        Killed.Add(processId);
        Alive.Remove(processId);
    }

    /// <summary>Имитирует, что процесс завершился, а его PID достался другой программе.</summary>
    public void ReusePid(int pid) => Alive[pid] = (Alive[pid].Start.AddHours(1), "чужая программа");
}

public class EnvironmentServiceTests
{
    private readonly InMemoryTaskRepository _tasks = new();
    private readonly InMemoryEnvironmentRepository _envs = new();
    private readonly TaskService _taskService;
    private readonly EnvironmentService _service;

    public EnvironmentServiceTests()
    {
        _taskService = new TaskService(_tasks, new FakeClock(DateTimeOffset.Now));
        _service = new EnvironmentService(_envs, _tasks);
    }

    [Fact]
    public async Task Save_SetsLaunchOrderAndOwner()
    {
        var env = await _service.SaveAsync(null, " Учёба ", [
            new ResourceDraft(ResourceType.Application, @"C:\Program Files\App\code.exe"),
            new ResourceDraft(ResourceType.Url, "https://guap.ru", "  ")
        ]);

        Assert.Equal("Учёба", env.Name);
        Assert.Equal(new[] { 0, 1 }, env.Resources.Select(r => r.LaunchOrder).ToArray());
        Assert.All(env.Resources, r => Assert.Equal(env.Id, r.EnvironmentId));
        Assert.Null(env.Resources[1].Args);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Save_EmptyName_Throws(string name)
    {
        await Assert.ThrowsAsync<ValidationException>(() => _service.SaveAsync(null, name, []));
    }

    [Fact]
    public async Task Save_DuplicateName_Throws()
    {
        await _service.SaveAsync(null, "Учёба", []);
        await Assert.ThrowsAsync<ValidationException>(() => _service.SaveAsync(null, "учёба", []));
    }

    [Theory]
    [InlineData(ResourceType.Url, "guap.ru")]
    [InlineData(ResourceType.Url, "ftp://files")]
    [InlineData(ResourceType.File, "  ")]
    public async Task Save_BadResource_Throws(ResourceType type, string target)
    {
        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            _service.SaveAsync(null, "Окружение", [new ResourceDraft(type, target)]));
        Assert.Contains("№1", ex.Message);
    }

    [Fact]
    public async Task LaunchList_TemplateFirst_ThenTask_WithoutDuplicates()
    {
        var env = await _service.SaveAsync(null, "Учёба", [
            new ResourceDraft(ResourceType.Application, @"C:\code.exe"),
            new ResourceDraft(ResourceType.Folder, @"C:\Курсовая\")
        ]);
        var task = await _taskService.CreateAsync(new TaskDraft { Title = "Курсовая", EnvironmentId = env.Id });
        await _service.SetTaskResourcesAsync(task.Id, [
            new ResourceDraft(ResourceType.File, @"C:\Курсовая\ТЗ.docx"),
            new ResourceDraft(ResourceType.Folder, @"c:\курсовая")   // та же папка, что в шаблоне
        ]);

        var list = await _service.GetLaunchListAsync((await _taskService.GetAsync(task.Id))!);

        Assert.Equal(new[] { @"C:\code.exe", @"C:\Курсовая\", @"C:\Курсовая\ТЗ.docx" }, list.Select(r => r.Target).ToArray());
    }

    [Fact]
    public async Task LaunchList_NoEnvironment_OnlyTaskResources()
    {
        var task = await _taskService.CreateAsync(new TaskDraft { Title = "Лаба" });
        await _service.SetTaskResourcesAsync(task.Id, [new ResourceDraft(ResourceType.Url, "https://lms.guap.ru")]);

        var list = await _service.GetLaunchListAsync(task);

        Assert.Equal("https://lms.guap.ru", Assert.Single(list).Target);
    }
}

public class WorkSessionServiceTests
{
    private readonly InMemoryTaskRepository _tasks = new();
    private readonly InMemoryEnvironmentRepository _envs = new();
    private readonly InMemoryWorkSessionRepository _sessions = new();
    private readonly FakeProcessLauncher _launcher = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.FromHours(3)));
    private readonly TaskService _taskService;
    private readonly EnvironmentService _environments;
    private readonly WorkSessionService _service;

    public WorkSessionServiceTests()
    {
        _taskService = new TaskService(_tasks, _clock);
        _environments = new EnvironmentService(_envs, _tasks);
        _service = new WorkSessionService(_tasks, _environments, _sessions, _launcher, _clock);
    }

    private async Task<TaskItem> TaskWithResources(params ResourceDraft[] resources)
    {
        var env = await _environments.SaveAsync(null, "Учёба", resources);
        return await _taskService.CreateAsync(new TaskDraft { Title = "Курсовая", EnvironmentId = env.Id });
    }

    [Fact]
    public async Task Start_LaunchesInOrder_StartsTimer_SetsInProgress()
    {
        var task = await TaskWithResources(
            new ResourceDraft(ResourceType.Application, "code.exe"),
            new ResourceDraft(ResourceType.Url, "https://guap.ru"));

        var active = await _service.StartAsync(task.Id);

        Assert.Equal(new[] { "code.exe", "https://guap.ru" }, _launcher.Launched.ToArray());
        Assert.Equal("Учёба", active.EnvironmentName);
        Assert.Single(active.OwnProcesses);                       // сайт не отслеживается
        Assert.Equal(TaskItemStatus.InProgress, (await _taskService.GetAsync(task.Id))!.Status);
        Assert.Null(Assert.Single(_sessions.Sessions).EndedAt);
        Assert.Same(active, _service.Active);
    }

    [Fact]
    public async Task Start_FailedResource_DoesNotStopOthers()
    {
        var task = await TaskWithResources(
            new ResourceDraft(ResourceType.File, "missing.docx"),
            new ResourceDraft(ResourceType.Application, "throws.exe"),
            new ResourceDraft(ResourceType.Application, "code.exe"));

        var active = await _service.StartAsync(task.Id);

        Assert.Equal(3, _launcher.Launched.Count);
        Assert.Equal(2, active.Report.Count(r => r.Outcome.Status == LaunchStatus.Failed));
        Assert.Contains(active.Report, r => r.Outcome.Error == "Сбой системы");
        Assert.Single(active.OwnProcesses);
    }

    [Fact]
    public async Task Start_Twice_Throws()
    {
        var a = await _taskService.CreateAsync(new TaskDraft { Title = "A" });
        var b = await _taskService.CreateAsync(new TaskDraft { Title = "B" });
        await _service.StartAsync(a.Id);

        var ex = await Assert.ThrowsAsync<ValidationException>(() => _service.StartAsync(b.Id));
        Assert.Contains("«A»", ex.Message);
    }

    [Fact]
    public async Task End_StopsTimer_AndClosesOnlyOwnProcesses()
    {
        var task = await TaskWithResources(
            new ResourceDraft(ResourceType.Application, "running-browser.exe"),   // была открыта раньше
            new ResourceDraft(ResourceType.Application, "code.exe"),
            new ResourceDraft(ResourceType.File, "notes.txt"));
        var active = await _service.StartAsync(task.Id);
        _clock.Now = _clock.Now.AddMinutes(95);

        var result = await _service.EndAsync(closePrograms: true);

        Assert.Equal(TimeSpan.FromMinutes(95), result.Duration);
        Assert.Empty(result.StillRunning);
        Assert.DoesNotContain(42, _launcher.CloseRequested);                     // чужая (уже открытая) программа
        Assert.Equal(active.OwnProcesses.Select(p => p.ProcessId).OrderBy(x => x), _launcher.CloseRequested.OrderBy(x => x));
        Assert.Equal(_clock.Now.ToUniversalTime(), _sessions.Sessions.Single().EndedAt);
        Assert.Null(_service.Active);
    }

    [Fact]
    public async Task End_WithoutClosing_LeavesProgramsRunning()
    {
        var task = await TaskWithResources(new ResourceDraft(ResourceType.Application, "code.exe"));
        await _service.StartAsync(task.Id);

        await _service.EndAsync(closePrograms: false);

        Assert.Empty(_launcher.CloseRequested);
        Assert.Single(_launcher.Alive);
    }

    [Fact]
    public async Task End_ReusedPid_IsNotTouched()
    {
        var task = await TaskWithResources(new ResourceDraft(ResourceType.Application, "code.exe"));
        var active = await _service.StartAsync(task.Id);
        var pid = active.OwnProcesses.Single().ProcessId;
        _launcher.ReusePid(pid);   // наша программа закрылась, PID занял другой процесс

        var result = await _service.EndAsync(closePrograms: true);

        Assert.Empty(_launcher.CloseRequested);
        Assert.Empty(result.StillRunning);
    }

    [Fact]
    public async Task End_StubbornProgram_IsReported_AndKilledOnlyAfterForceClose()
    {
        var task = await TaskWithResources(
            new ResourceDraft(ResourceType.Application, "stubborn-word.exe"),
            new ResourceDraft(ResourceType.Application, "code.exe"));
        await _service.StartAsync(task.Id);

        var result = await _service.EndAsync(closePrograms: true);

        var stubborn = Assert.Single(result.StillRunning);
        Assert.Equal("stubborn-word.exe", stubborn.DisplayName);
        Assert.Empty(_launcher.Killed);                // без подтверждения не убиваем

        _service.ForceClose(result.StillRunning);
        Assert.Equal(new[] { stubborn.ProcessId }, _launcher.Killed.ToArray());
    }

    [Fact]
    public async Task Recover_PicksUpOpenSession()
    {
        var task = await _taskService.CreateAsync(new TaskDraft { Title = "Курсовая" });
        _sessions.Sessions.Add(new WorkSession { TaskId = task.Id, StartedAt = _clock.Now.AddHours(-1).ToUniversalTime() });

        await _service.RecoverAsync();

        Assert.True(_service.Active!.IsRecovered);
        Assert.Equal(TimeSpan.FromHours(1), _service.Elapsed);
        var result = await _service.EndAsync(closePrograms: true);
        Assert.Equal(TimeSpan.FromHours(1), result.Duration);
    }

    [Fact]
    public async Task Start_ClosedTask_Throws()
    {
        var task = await _taskService.CreateAsync(new TaskDraft { Title = "Готово" });
        await _taskService.CompleteAsync(task.Id);

        await Assert.ThrowsAsync<ValidationException>(() => _service.StartAsync(task.Id));
        Assert.Empty(_sessions.Sessions);
    }
}
