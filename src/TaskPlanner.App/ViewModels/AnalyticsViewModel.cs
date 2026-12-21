using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Analytics;
using TaskPlanner.Core.Planning;

namespace TaskPlanner.App.ViewModels;

/// <summary>Строка таблицы поправочных коэффициентов.</summary>
public sealed record FactorRow(string Category, int Observations, string EstimateText, string ActualText,
    string FactorText, string Hint, bool IsTotal);

/// <summary>Полоса диаграммы Ганта (один интервал плана).</summary>
public sealed record GanttBar(double X, double Y, double Width, double Height, bool IsCritical, bool IsLate, string ToolTipText);

/// <summary>Подпись строки диаграммы Ганта (название задачи).</summary>
public sealed record GanttLabel(double Y, string Title, bool IsCritical, bool IsLate);

/// <summary>Вертикальная линия дня с подписью.</summary>
public sealed record GanttDay(double X, string Text, bool IsWeekend);

/// <summary>
/// Раздел «Аналитика» (ФТ-9): оценка и факт, поправочные коэффициенты (модуль на Python),
/// доля задач в срок, время по категориям, тепловая карта нагрузки, диаграмма Ганта с зависимостями.
/// </summary>
public partial class AnalyticsViewModel(
    AnalyticsService analytics, PlanService planner, IDialogService dialogs, IClock clock) : PageViewModel
{
    public const double GanttLabelWidth = 200;
    public const double GanttRowHeight = 28;
    private const double GanttHourWidth = 7;

    // Монохромная палитра графиков берётся из текущей темы (светлой или тёмной) при каждом построении
    private static SKColor Accent => Res("AccentBrush", "#111111");
    private static SKColor AccentSoft => Res("TrackBrush", "#C9C9C9");
    private static SKColor Danger => Res("PriorityNormalBrush", "#8A8A8A");
    private static SKColor Muted => Res("MutedTextBrush", "#7C7C7C");
    private static SKColor Panel => Res("PanelBackgroundBrush", "#FFFFFF");

    /// <summary>Оттенки от акцентного цвета к фону карточки — различимы в обеих темах.</summary>
    private static SKColor[] Palette =>
        new[] { 0.0, 0.35, 0.6, 0.8, 0.15, 0.5, 0.7, 0.9 }.Select(t => Mix(Accent, Panel, t)).ToArray();

    private static SKColor Res(string key, string fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) is System.Windows.Media.SolidColorBrush b
            ? new SKColor(b.Color.R, b.Color.G, b.Color.B, b.Color.A)
            : SKColor.Parse(fallback);

    private static SKColor Mix(SKColor a, SKColor b, double t) => new(
        (byte)(a.Red + (b.Red - a.Red) * t), (byte)(a.Green + (b.Green - a.Green) * t), (byte)(a.Blue + (b.Blue - a.Blue) * t));

    /// <summary>Подписи осей и легенд — цветом текста темы (иначе на тёмном фоне их не видно).</summary>
    private static Axis StyledAxis(Axis axis)
    {
        axis.LabelsPaint = new SolidColorPaint(Muted);
        axis.NamePaint = new SolidColorPaint(Muted);
        axis.SeparatorsPaint = new SolidColorPaint(Res("SoftBorderBrush", "#EAEAEA"));
        return axis;
    }

    [ObservableProperty] private SolidColorPaint _legendPaint = new(SKColor.Parse("#111111"));

    public override string Title => "Аналитика";
    public override string Icon => "\uE9D2";

    public IReadOnlyList<Option<int>> Periods { get; } =
        [new(7, "7 дней"), new(30, "30 дней"), new(90, "90 дней"), new(365, "Год")];

    [ObservableProperty] private Option<int>? _period;
    [ObservableProperty] private bool _isBusy;

    // Сводка
    [ObservableProperty] private string _workedText = "—";
    [ObservableProperty] private string _sessionsText = "—";
    [ObservableProperty] private string _completedText = "—";
    [ObservableProperty] private string _onTimeText = "—";
    [ObservableProperty] private string _onTimeDetails = string.Empty;
    [ObservableProperty] private string _distractionText = "—";
    [ObservableProperty] private string _distractionDetails = string.Empty;
    [ObservableProperty] private string _focusText = "—";
    [ObservableProperty] private string _focusDetails = string.Empty;

    // Оценка vs факт
    [ObservableProperty] private ISeries[] _estimateSeries = [];
    [ObservableProperty] private Axis[] _estimateXAxes = [new Axis()];
    [ObservableProperty] private Axis[] _estimateYAxes = [new Axis()];
    [ObservableProperty] private string? _estimateEmpty;

    // Коэффициенты
    public ObservableCollection<FactorRow> Factors { get; } = [];
    [ObservableProperty] private string? _factorStatus;
    [ObservableProperty] private bool _factorFailed;

    // Категории и «в срок»
    [ObservableProperty] private ISeries[] _categorySeries = [];
    [ObservableProperty] private string? _categoryEmpty;
    [ObservableProperty] private ISeries[] _onTimeSeries = [];
    [ObservableProperty] private string? _onTimeEmpty;

    // Тепловая карта
    [ObservableProperty] private ISeries[] _heatSeries = [];
    [ObservableProperty] private Axis[] _heatXAxes = [new Axis()];
    [ObservableProperty] private Axis[] _heatYAxes = [new Axis()];

    // Гант
    public ObservableCollection<GanttBar> GanttBars { get; } = [];
    public ObservableCollection<GanttLabel> GanttLabels { get; } = [];
    public ObservableCollection<GanttDay> GanttDays { get; } = [];
    public ObservableCollection<Geometry> GanttLinks { get; } = [];
    [ObservableProperty] private double _ganttWidth;
    [ObservableProperty] private double _ganttHeight;
    [ObservableProperty] private double _ganttNowX = -10000;
    [ObservableProperty] private string? _ganttEmpty;

    public override async Task ActivateAsync()
    {
        Period ??= Periods[1];
        await ReloadAsync();
    }

    partial void OnPeriodChanged(Option<int>? value) => _ = ReloadAsync();

    [RelayCommand]
    private Task RefreshAsync() => ReloadAsync();

    private async Task ReloadAsync()
    {
        if (IsBusy || Period == null)
            return;
        IsBusy = true;
        try
        {
            var now = clock.Now;
            var from = now.AddDays(-Period.Value);
            LegendPaint = new SolidColorPaint(Res("TextBrush", "#111111"));
            var report = await analytics.BuildReportAsync(from, now);
            ShowSummary(report);
            ShowEstimates(report);
            ShowCategories(report);
            ShowOnTime(report);
            ShowHeatmap(report);

            var settings = await planner.GetSettingsAsync();
            var today = planner.At(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, planner.TimeZone).Date));
            ShowGantt(await analytics.BuildGanttAsync(today, today.AddDays(settings.HorizonDays + 1)), now);

            // Коэффициенты — отдельным процессом Python; ошибка не мешает остальным графикам.
            FactorStatus = "Расчёт коэффициентов…";
            FactorFailed = false;
            ShowFactors(await analytics.ComputeFactorsAsync(report), report.Observations.Count);
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось построить аналитику: " + ex.GetBaseException().Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ShowSummary(AnalyticsReport r)
    {
        WorkedText = GraphViewModel.FormatDuration((int)Math.Round(r.TotalWorkedMin));
        SessionsText = r.SessionCount.ToString(CultureInfo.CurrentCulture);
        CompletedText = r.CompletedCount.ToString(CultureInfo.CurrentCulture);
        OnTimeText = r.OnTime.Share is { } share ? share.ToString("P0", CultureInfo.CurrentCulture) : "—";
        OnTimeDetails = r.OnTime.WithDeadline == 0
            ? "нет завершённых задач со сроком"
            : $"{r.OnTime.OnTime} из {r.OnTime.WithDeadline} со сроком" +
              (r.OnTime.OpenOverdue > 0 ? $"; просрочено открытых: {r.OnTime.OpenOverdue}" : string.Empty);

        // ФТ-11: доля времени в посторонних программах
        if (r.Activity is { Active.TotalMinutes: >= 1 } a)
        {
            DistractionText = a.DistractionShare.ToString("P0", CultureInfo.CurrentCulture);
            DistractionDetails = a.TopDistractions.Count > 0
                ? "чаще всего: " + string.Join(", ", a.TopDistractions.Take(3).Select(d =>
                    $"{Services.Monitoring.MonitoringHost.Display(d.Process)} {GraphViewModel.FormatDuration((int)Math.Round(d.Time.TotalMinutes))}"))
                : "отвлекающих программ не было";
        }
        else
        {
            DistractionText = "—";
            DistractionDetails = "нет учтённого времени по программам";
        }

        // ФТ-10: режим фокуса и досрочные отключения
        if (r.Focus is { Periods: > 0 } f)
        {
            FocusText = f.Periods.ToString(CultureInfo.CurrentCulture);
            FocusDetails = $"досрочно выключен: {f.EndedEarly} ({f.EarlyShare:P0}); убрано отвлечений: {f.Blocked}";
        }
        else
        {
            FocusText = "0";
            FocusDetails = "режим фокуса не включался";
        }
    }

    private void ShowEstimates(AnalyticsReport r)
    {
        var items = r.EstimateVsActual.Where(e => e.EstimateMin.HasValue).Take(12).Reverse().ToList();
        EstimateEmpty = items.Count == 0
            ? "Нет завершённых задач с оценкой и учтённым временем. Работайте через «Начать работу» — время запишется само."
            : null;
        EstimateSeries =
        [
            new ColumnSeries<double>
            {
                Name = "Оценка, мин", Values = items.Select(i => (double)i.EstimateMin!.Value).ToArray(),
                Fill = new SolidColorPaint(AccentSoft), MaxBarWidth = 22
            },
            new ColumnSeries<double>
            {
                Name = "Факт, мин", Values = items.Select(i => Math.Round(i.ActualMin)).ToArray(),
                Fill = new SolidColorPaint(Accent), MaxBarWidth = 22
            }
        ];
        EstimateXAxes = [StyledAxis(new Axis { Labels = items.Select(i => Short(i.Title, 14)).ToArray(), LabelsRotation = 30, TextSize = 11 })];
        EstimateYAxes = [StyledAxis(new Axis { MinLimit = 0, Name = "минуты", NameTextSize = 11, TextSize = 11 })];
    }

    private void ShowFactors(FactorResult result, int observations)
    {
        Factors.Clear();
        if (!result.IsSuccess)
        {
            FactorFailed = true;
            FactorStatus = result.Error;
            return;
        }
        FactorFailed = false;
        FactorStatus = observations == 0
            ? "Пока нет наблюдений: нужны завершённые задачи с учтённым временем работы."
            : "Коэффициент = Σ факт / Σ оценка. Умножайте на него новые оценки в категории.";
        foreach (var g in result.Groups)
            Factors.Add(Row(g, false));
        if (result.Overall is { Observations: > 0 } overall && result.Groups.Count > 1)
            Factors.Add(Row(overall, true));
    }

    private static FactorRow Row(FactorGroup g, bool total)
    {
        var hint = g.Factor switch
        {
            null => "нет оценок — не вычисляется",
            > 1.05 => $"оценки занижены на {(g.Factor.Value - 1):P0}",
            < 0.95 => $"оценки завышены на {(1 - g.Factor.Value):P0}",
            _ => "оценки точные"
        };
        return new FactorRow(g.Category, g.Observations, $"{g.EstimateTotalMin:0}", $"{g.ActualTotalMin:0}",
            g.Factor is { } f ? f.ToString("0.00", CultureInfo.CurrentCulture) : "—", hint, total);
    }

    private void ShowCategories(AnalyticsReport r)
    {
        CategoryEmpty = r.TimeByCategory.Count == 0 ? "За период нет учтённого времени работы." : null;
        CategorySeries = r.TimeByCategory.Select((c, i) => (ISeries)new PieSeries<double>
        {
            Name = c.Category,
            Values = [Math.Round(c.Minutes)],
            Fill = new SolidColorPaint(Palette[i % Palette.Length]),
            InnerRadius = 50,
            ToolTipLabelFormatter = p => $"{GraphViewModel.FormatDuration((int)p.Model)}"
        }).ToArray();
    }

    private void ShowOnTime(AnalyticsReport r)
    {
        OnTimeEmpty = r.OnTime.WithDeadline == 0 ? "Нет завершённых за период задач со сроком." : null;
        OnTimeSeries = r.OnTime.WithDeadline == 0 ? [] :
        [
            new PieSeries<int> { Name = "В срок", Values = [r.OnTime.OnTime], Fill = new SolidColorPaint(Accent), InnerRadius = 50 },
            new PieSeries<int> { Name = "С опозданием", Values = [r.OnTime.Late], Fill = new SolidColorPaint(Danger), InnerRadius = 50 }
        ];
    }

    private static readonly string[] DayShort = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];

    private void ShowHeatmap(AnalyticsReport r)
    {
        var points = new List<WeightedPoint>();
        for (var d = 0; d < 7; d++)
        for (var h = 0; h < 24; h++)
            points.Add(new WeightedPoint(h, 6 - d, Math.Round(r.Heatmap[d, h])));   // понедельник сверху
        HeatSeries =
        [
            new HeatSeries<WeightedPoint>
            {
                Name = "Минуты работы",
                Values = points,
                HeatMap = [Res("InputBackgroundBrush", "#F3F3F3").AsLvcColor(), AccentSoft.AsLvcColor(), Accent.AsLvcColor()]
            }
        ];
        HeatXAxes = [StyledAxis(new Axis { Labels = Enumerable.Range(0, 24).Select(h => h.ToString("00")).ToArray(), TextSize = 10 })];
        HeatYAxes = [StyledAxis(new Axis { Labels = DayShort.Reverse().ToArray(), TextSize = 11 })];
    }

    private void ShowGantt(GanttChart chart, DateTimeOffset now)
    {
        GanttBars.Clear();
        GanttLabels.Clear();
        GanttDays.Clear();
        GanttLinks.Clear();
        GanttEmpty = chart.Rows.Count == 0 ? "В плане нет задач. Добавьте задачи с оценками — планировщик распределит их." : null;

        var zone = planner.TimeZone;
        var origin = chart.From;
        double X(DateTimeOffset t) => GanttLabelWidth + (t - origin).TotalHours * GanttHourWidth;

        for (var day = origin; day < chart.To; day = day.AddDays(1))
        {
            var local = TimeZoneInfo.ConvertTime(day, zone);
            GanttDays.Add(new GanttDay(X(day), local.ToString("ddd d.MM"),
                local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday));
        }

        var rowY = new Dictionary<Guid, double>();
        var rowEnds = new Dictionary<Guid, (double StartX, double EndX)>();
        for (var i = 0; i < chart.Rows.Count; i++)
        {
            var row = chart.Rows[i];
            var y = i * GanttRowHeight;
            rowY[row.TaskId] = y;
            GanttLabels.Add(new GanttLabel(y, row.Title, row.IsCritical, row.IsLate));
            foreach (var seg in row.Segments)
            {
                var s = TimeZoneInfo.ConvertTime(seg.Start, zone);
                var f = TimeZoneInfo.ConvertTime(seg.End, zone);
                var tip = $"{row.Title}\n{s:dd.MM HH:mm}–{f:HH:mm}" +
                          (row.DueAt is { } due ? $"\nсрок {TimeZoneInfo.ConvertTime(due, zone):dd.MM HH:mm}" : "") +
                          (row.IsLate ? "\nне успевает к сроку" : "") + (row.IsCritical ? "\nкритический путь" : "");
                GanttBars.Add(new GanttBar(X(seg.Start), y + 5, Math.Max(3, seg.Duration.TotalHours * GanttHourWidth),
                    GanttRowHeight - 10, row.IsCritical, row.IsLate, tip));
            }
            rowEnds[row.TaskId] = (X(row.Start), X(row.End));
        }

        // Стрелки зависимостей: от конца предшественника к началу последователя, ломаной с закруглением.
        foreach (var (p, s) in chart.Links)
        {
            var x1 = rowEnds[p].EndX;
            var y1 = rowY[p] + GanttRowHeight / 2;
            var x2 = rowEnds[s].StartX;
            var y2 = rowY[s] + GanttRowHeight / 2;
            var mid = x1 + 8;   // излом сразу после конца предшественника
            var path = string.Create(CultureInfo.InvariantCulture,
                $"M {x1},{y1} L {mid},{y1} L {mid},{y2} L {x2 - 4},{y2} M {x2 - 9},{y2 - 4} L {x2 - 3},{y2} L {x2 - 9},{y2 + 4}");
            var geometry = Geometry.Parse(path);
            geometry.Freeze();
            GanttLinks.Add(geometry);
        }

        GanttWidth = X(chart.To) + 10;
        GanttHeight = Math.Max(GanttRowHeight, chart.Rows.Count * GanttRowHeight);
        GanttNowX = now >= chart.From && now <= chart.To ? X(now) : -10000;
    }

    private static string Short(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}
