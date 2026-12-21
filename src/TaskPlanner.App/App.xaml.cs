using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TaskPlanner.App.Services;
using TaskPlanner.App.Services.Shell;
using TaskPlanner.App.Services.Monitoring;
using TaskPlanner.Core.Monitoring;
using TaskPlanner.Core.Backup;
using TaskPlanner.App.Services.Google;
using TaskPlanner.Data.Backup;
using TaskPlanner.App.ViewModels;
using System.IO;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using SkiaSharp;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Analytics;
using TaskPlanner.Data.Analytics;
using TaskPlanner.Core.Calendar;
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
    private SystemIntegration? _system;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            // Программа уже работает (возможно, свёрнута в трей) — просим её показать окно и выходим.
            ShellHost.SignalRunningInstance();
            Shutdown();
            return;
        }

        UseRussianCulture();
        // Графики LiveCharts2 рисуются через SkiaSharp: явно берём шрифт с кириллицей, иначе подписи — «квадратики».
        LiveCharts.Configure(c => c.HasTextSettings(new TextSettings
        {
            DefaultTypeface = SKTypeface.FromFamilyName("Segoe UI") ?? SKFontManager.Default.MatchCharacter('Ж')
        }));
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _host = Host.CreateDefaultBuilder()
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureAppConfiguration(c => c.AddJsonFile("appsettings.Local.json", optional: true))
            .ConfigureServices((context, services) =>
            {
                var connectionString = context.Configuration.GetConnectionString("Default")
                    ?? throw new InvalidOperationException("Не задана строка подключения ConnectionStrings:Default.");

                services.AddSingleton(new PythonAnalyticsOptions
                {
                    PythonPath = context.Configuration["Analytics:PythonPath"],
                    ModuleDirectory = Path.Combine(AppContext.BaseDirectory, "analytics")
                });
                services.AddTaskPlannerData(connectionString);
                // Google Календарь (PLAN 2.14): OAuth-клиент из appsettings.Local.json, токены — DPAPI
                services.AddSingleton(new GoogleClientOptions(
                    context.Configuration["Google:ClientId"], context.Configuration["Google:ClientSecret"]));
                services.AddSingleton<IGoogleTokenStore>(new DpapiGoogleTokenStore(DpapiGoogleTokenStore.DefaultPath));
                services.AddSingleton<GoogleSignIn>();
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
                services.AddSingleton<IDistractionBlocker, WindowsDistractionBlocker>();
                services.AddSingleton<WorkSessionService>();
                services.AddSingleton<CalendarImportService>();
                services.AddSingleton<CalendarSyncService>();
                services.AddSingleton<TaskCsvService>();
                services.AddSingleton<CalendarAutoSync>();
                services.AddSingleton(sp => new AnalyticsService(
                    sp.GetRequiredService<ITaskRepository>(),
                    sp.GetRequiredService<IWorkSessionRepository>(),
                    sp.GetRequiredService<IPlanRepository>(),
                    sp.GetRequiredService<IDependencyRepository>(),
                    sp.GetRequiredService<IFactorCalculator>(),
                    sp.GetRequiredService<IClock>(),
                    TimeZoneInfo.Local,
                    sp.GetRequiredService<IFocusRepository>()));
                services.AddSingleton<IDialogService, DialogService>();
                services.AddSingleton(new AppPreferencesStore(AppPreferencesStore.DefaultPath));
                services.AddTransient<QuickAddViewModel>();
                services.AddSingleton(sp => new SystemIntegration(
                    sp.GetRequiredService<AppPreferencesStore>(),
                    sp.GetRequiredService<TaskService>(),
                    sp.GetRequiredService<IClock>(),
                    () => sp.GetRequiredService<QuickAddViewModel>()));
                services.AddSingleton<MonitoringHost>();
                services.AddSingleton<IBackupRunner>(new PgDumpRunner(connectionString, context.Configuration["Backup:PgDumpPath"]));
                services.AddSingleton<BackupService>();
                services.AddSingleton<BackupScheduler>();

                services.AddSingleton<MainViewModel>();
                services.AddSingleton<TodayViewModel>();
                services.AddSingleton<TasksViewModel>();
                services.AddSingleton<GraphViewModel>();
                services.AddSingleton<SettingsViewModel>();
                services.AddSingleton<EnvironmentsViewModel>();
                services.AddSingleton<SessionViewModel>();
                services.AddSingleton<CalendarViewModel>();
                services.AddSingleton<AnalyticsViewModel>();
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

        // Тема до создания окон; тёмный заголовок — каждому окну при загрузке (PLAN 1.21)
        ThemeManager.Apply(_host.Services.GetRequiredService<SystemIntegration>().Preferences.Theme);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((s, _) => ThemeManager.ApplyTitleBar((Window)s)));

        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        var main = _host.Services.GetRequiredService<MainViewModel>();

        // Трей, глобальное сочетание, уведомления о сроках (ФТ-3). При автозапуске окно не показывается.
        _system = _host.Services.GetRequiredService<SystemIntegration>();
        _system.OpenTaskRequested += main.OpenTask;
        _system.TasksChanged += main.RefreshCurrentPage;
        main.QuickAddRequested = _system.ShowQuickAdd;
        _system.Start(window, startHidden: e.Args.Contains(Autostart.MinimizedArgument));
        // Учёт активных программ и режим фокуса во время работы (ФТ-10, ФТ-11)
        _host.Services.GetRequiredService<MonitoringHost>().Start();
        _host.Services.GetRequiredService<BackupScheduler>().Start();

        await main.InitializeAsync();
        _host.Services.GetRequiredService<CalendarAutoSync>().Start();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _system?.Dispose(); // сразу убрать значок из трея и освободить сочетание клавиш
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
