using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TaskPlanner.App.Services;
using TaskPlanner.App.ViewModels;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Environments;
using TaskPlanner.Core.Planning;
using TaskPlanner.Core.Services;
using TaskPlanner.Data;

namespace TaskPlanner.App;

public partial class App : Application
{
    /// <summary>Имя мьютекса для запуска в единственном экземпляре (в пределах сеанса пользователя).</summary>
    private const string SingleInstanceMutexName = @"Local\TaskPlanner.SingleInstance";

    private Mutex? _singleInstanceMutex;
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            // TODO (PLAN 1.14): вместо сообщения — передать первому экземпляру команду показать окно.
            MessageBox.Show("Планировщик уже запущен.", "Планировщик", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        UseRussianCulture();
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _host = Host.CreateDefaultBuilder()
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureAppConfiguration(c => c.AddJsonFile("appsettings.Local.json", optional: true))
            .ConfigureServices((context, services) =>
            {
                var connectionString = context.Configuration.GetConnectionString("Default")
                    ?? throw new InvalidOperationException("Не задана строка подключения ConnectionStrings:Default.");

                services.AddTaskPlannerData(connectionString);
                services.AddSingleton<IClock, SystemClock>();
                services.AddSingleton<TaskService>();
                services.AddSingleton<DependencyService>();
                services.AddSingleton(sp => new PlanService(
                    sp.GetRequiredService<ITaskRepository>(),
                    sp.GetRequiredService<IDependencyRepository>(),
                    sp.GetRequiredService<IPlanRepository>(),
                    sp.GetRequiredService<ISettingsStore>(),
                    sp.GetRequiredService<IClock>(),
                    TimeZoneInfo.Local));
                services.AddSingleton<EnvironmentService>();
                services.AddSingleton<IProcessLauncher, WindowsProcessLauncher>();
                services.AddSingleton<WorkSessionService>();
                services.AddSingleton<IDialogService, DialogService>();

                services.AddSingleton<MainViewModel>();
                services.AddSingleton<TodayViewModel>();
                services.AddSingleton<TasksViewModel>();
                services.AddSingleton<GraphViewModel>();
                services.AddSingleton<SettingsViewModel>();
                services.AddSingleton<EnvironmentsViewModel>();
                services.AddSingleton<SessionViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync();

        try
        {
            await _host.Services.GetRequiredService<IDatabaseInitializer>().InitializeAsync();
            // Работа, не завершённая при прошлом запуске (сбой, выключение), показывается в панели сессии.
            await _host.Services.GetRequiredService<WorkSessionService>().RecoverAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Не удалось подключиться к базе данных PostgreSQL.\n\n" +
                "Проверьте, что сервер запущен, и строку подключения в appsettings.json " +
                "(или appsettings.Local.json).\n\n" + ex.GetBaseException().Message,
                "Планировщик", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();
        await _host.Services.GetRequiredService<MainViewModel>().InitializeAsync();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host != null)
        {
            await _host.StopAsync(TimeSpan.FromSeconds(2));
            _host.Dispose();
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void UseRussianCulture()
    {
        var culture = CultureInfo.GetCultureInfo("ru-RU");
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentCulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        // Чтобы DatePicker и форматирование в привязках были на русском.
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage(culture.IetfLanguageTag)));
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show("Непредвиденная ошибка:\n" + e.Exception.GetBaseException().Message,
            "Планировщик", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
