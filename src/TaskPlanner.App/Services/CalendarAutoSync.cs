using System.Windows.Threading;
using TaskPlanner.Core.Calendar;
using TaskPlanner.Core.Planning;

namespace TaskPlanner.App.Services;

/// <summary>
/// Импорт подключённых календарей по расписанию (ФТ-6): вскоре после запуска и затем каждые 3 часа.
/// Ошибки не показываются окнами — результат каждого календаря виден в разделе «Календарь».
/// </summary>
public sealed class CalendarAutoSync(CalendarSyncService calendars, PlanService planner)
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(3);
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(10);

    private DispatcherTimer? _timer;
    private bool _running;

    public void Start()
    {
        _timer = new DispatcherTimer { Interval = StartDelay };
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = Interval;
            await SyncAsync();
        };
        _timer.Start();
    }

    private async Task SyncAsync()
    {
        if (_running)
            return;
        _running = true;
        try
        {
            if ((await calendars.ListAsync()).Count == 0)
                return;
            await calendars.SyncAllAsync();
            await planner.ReplanAsync();
        }
        catch (Exception)
        {
            // Нет сети или БД недоступна — попробуем в следующий раз; ошибка по календарю записана в его LastResult.
        }
        finally
        {
            _running = false;
        }
    }
}
