using System.Windows.Threading;
using TaskPlanner.App.Services.Shell;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Monitoring;

namespace TaskPlanner.App.Services.Monitoring;

/// <summary>
/// Раз в 5 секунд, пока идёт работа над задачей, передаёт в WorkSessionService замер активности
/// (ФТ-11) и показывает уведомления режима фокуса (ФТ-10). Вне сессии ничего не отслеживается.
/// </summary>
public sealed class MonitoringHost : IDisposable
{
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(5);

    /// <summary>Не показывать уведомление о той же программе чаще раза в минуту.</summary>
    private static readonly TimeSpan NotifyCooldown = TimeSpan.FromMinutes(1);

    private readonly WorkSessionService _sessions;
    private readonly SystemIntegration _system;
    private readonly IClock _clock;
    private readonly WindowsActivityProbe _probe = new();
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, DateTime> _lastNotified = new();
    private bool _wasActive;
    private bool _sampling;

    public MonitoringHost(WorkSessionService sessions, SystemIntegration system, IClock clock)
    {
        _sessions = sessions;
        _system = system;
        _clock = clock;
        _timer = new DispatcherTimer { Interval = Period };
        _timer.Tick += async (_, _) => await SampleAsync();
        _sessions.ActiveChanged += OnActiveChanged;
        _sessions.DistractionBlocked += OnDistractionBlocked;
        _sessions.FocusChanged += OnFocusChanged;
    }

    public void Start()
    {
        _timer.Start();
        _wasActive = _sessions.Active != null;
    }

    private async Task SampleAsync()
    {
        if (_sampling || _sessions.Active == null)
            return;
        _sampling = true;
        try
        {
            await _sessions.SampleAsync(_probe.Sample(_clock.Now.ToUniversalTime()), _system.Monitoring);
        }
        catch
        {
            // База временно недоступна — замер пропускается, следующий через 5 секунд
        }
        finally
        {
            _sampling = false;
        }
    }

    /// <summary>«Начать работу»: если включён автофокус — сразу включить режим фокуса.</summary>
    private async void OnActiveChanged()
    {
        var active = _sessions.Active;
        var started = active != null && !_wasActive && !active.IsRecovered;
        _wasActive = active != null;
        if (!started || !_system.Preferences.AutoFocus)
            return;
        try
        {
            var minutes = _system.Preferences.FocusDefaultMin;
            await StartFocusAsync(minutes > 0 ? TimeSpan.FromMinutes(minutes) : null);
        }
        catch
        {
            // Не помешает началу работы: фокус можно включить вручную на панели сессии
        }
    }

    /// <summary>Включить фокус и сообщить, какие программы свёрнуты или закрыты.</summary>
    public async Task StartFocusAsync(TimeSpan? duration)
    {
        var settings = _system.Monitoring;
        var touched = await _sessions.StartFocusAsync(duration, settings);
        var until = duration is { } d ? $"на {d.TotalMinutes:0} мин" : "до конца работы";
        var verb = settings.FocusAction == FocusAction.Close ? "закрыты" : "свёрнуты";
        _system.ShowNotification($"Режим фокуса включён {until}",
            touched.Count > 0
                ? $"Отвлекающие программы {verb}: {string.Join(", ", touched.Select(Display))}."
                : "Отвлекающие программы будут сворачиваться, если их открыть.",
            null);
    }

    private void OnDistractionBlocked(string process)
    {
        var now = DateTime.UtcNow;
        if (_lastNotified.TryGetValue(process, out var last) && now - last < NotifyCooldown)
            return;
        _lastNotified[process] = now;
        var verb = _system.Preferences.FocusAction == FocusAction.Close ? "закрыт" : "свёрнут";
        _system.ShowNotification("Режим фокуса", $"{Display(process)} {verb}. Вернитесь к задаче.", null);
    }

    private void OnFocusChanged(FocusEndReason? reason)
    {
        if (reason == FocusEndReason.TimeUp)
            _system.ShowNotification("Фокус-сессия завершена", "Время режима фокуса вышло. Можно сделать перерыв.", null);
    }

    /// <summary>«telegram» → «Telegram».</summary>
    public static string Display(string process) =>
        process.Length == 0 ? process : char.ToUpperInvariant(process[0]) + process[1..];

    public void Dispose()
    {
        _timer.Stop();
        _sessions.ActiveChanged -= OnActiveChanged;
        _sessions.DistractionBlocked -= OnDistractionBlocked;
        _sessions.FocusChanged -= OnFocusChanged;
    }
}
