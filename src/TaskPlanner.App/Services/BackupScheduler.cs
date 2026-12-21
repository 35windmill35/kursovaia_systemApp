using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using TaskPlanner.App.Services.Shell;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Backup;

namespace TaskPlanner.App.Services;

/// <summary>
/// Резервные копии базы (PLAN 1.11): по кнопке в «Настройках» и автоматически раз в сутки,
/// пока программа запущена (в том числе свёрнутой в трей).
/// </summary>
public sealed class BackupScheduler : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private readonly BackupService _backups;
    private readonly SystemIntegration _system;
    private readonly IClock _clock;
    private readonly DispatcherTimer _timer;
    private bool _running;

    public BackupScheduler(BackupService backups, SystemIntegration system, IClock clock)
    {
        _backups = backups;
        _system = system;
        _clock = clock;
        // Первая проверка через минуту после запуска, затем каждые 10 минут
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = TimeSpan.FromMinutes(10);
            await RunIfDueAsync();
        };
    }

    public bool IsRunning => _running;

    /// <summary>Результат последней попытки в этом запуске программы (для строки состояния в настройках).</summary>
    public BackupResult? LastResult { get; private set; }

    public event Action? StatusChanged;

    public void Start() => _timer.Start();

    public async Task RunIfDueAsync()
    {
        var p = _system.Preferences;
        if (p.BackupAuto && BackupPolicy.IsDue(p.BackupLastAt, _clock.Now, Interval))
        {
            var result = await RunNowAsync();
            if (!result.Success)
                _system.ShowNotification("Резервная копия не создана", result.Error ?? "Неизвестная ошибка", null);
        }
    }

    public async Task<BackupResult> RunNowAsync()
    {
        if (_running)
            return BackupResult.Fail("Копия уже создаётся.");
        _running = true;
        StatusChanged?.Invoke();
        try
        {
            var p = _system.Preferences;
            var now = _clock.Now;
            var result = await Task.Run(() => _backups.CreateAsync(p.BackupFolder, p.BackupKeep, now.ToLocalTime()));
            LastResult = result;
            if (result.Success)
                _system.UpdatePreferences(_system.Preferences with { BackupLastAt = now });
            return result;
        }
        finally
        {
            _running = false;
            StatusChanged?.Invoke();
        }
    }

    public void OpenFolder()
    {
        var folder = _system.Preferences.BackupFolder;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    public void Dispose() => _timer.Stop();
}
