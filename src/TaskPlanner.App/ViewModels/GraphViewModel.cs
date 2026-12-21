using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TaskPlanner.App.Services;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.App.ViewModels;

/// <summary>Карточка задачи на холсте графа.</summary>
public sealed record GraphNode(
    Guid Id, string Title, string Subtitle, string ToolTipText,
    double X, double Y, bool IsCritical, bool IsDone, bool IsBlocked);

/// <summary>Стрелка «предшественник → последователь»: кривая и наконечник в координатах холста.</summary>
public sealed record GraphEdge(Geometry Curve, Geometry Arrow, bool IsCritical, bool IsSatisfied);

/// <summary>
/// Раздел «Граф зависимостей» (ФТ-5): задачи раскладываются по слоям слева направо,
/// критический путь подсвечивается, нажатие на карточку открывает задачу в разделе «Задачи».
/// </summary>
public partial class GraphViewModel(
    TaskService tasks, DependencyService dependencies, IDialogService dialogs) : PageViewModel
{
    public const double NodeWidth = 200;
    public const double NodeHeight = 64;
    private const double GapX = 90;
    private const double GapY = 26;
    private const double Padding = 24;
    private const double ArrowLength = 9;

    public override string Title => "Граф зависимостей";
    public override string Icon => "\uE71B";

    public ObservableCollection<GraphNode> Nodes { get; } = [];
    public ObservableCollection<GraphEdge> Edges { get; } = [];

    [ObservableProperty] private double _canvasWidth;
    [ObservableProperty] private double _canvasHeight;
    [ObservableProperty] private bool _showDone;
    [ObservableProperty] private bool _showIsolated;
    [ObservableProperty] private string _criticalSummary = string.Empty;
    [ObservableProperty] private string _criticalChain = string.Empty;
    [ObservableProperty] private string _emptyText = string.Empty;

    /// <summary>Запрос открыть задачу в разделе «Задачи» (обрабатывает MainViewModel).</summary>
    public event Action<Guid>? OpenTaskRequested;

    public override Task ActivateAsync() => ReloadAsync();

    partial void OnShowDoneChanged(bool value) => _ = ReloadAsync();
    partial void OnShowIsolatedChanged(bool value) => _ = ReloadAsync();

    [RelayCommand]
    private void OpenTask(Guid? id)
    {
        if (id is { } taskId)
            OpenTaskRequested?.Invoke(taskId);
    }

    [RelayCommand]
    private Task RefreshAsync() => ReloadAsync();

    private async Task ReloadAsync()
    {
        try
        {
            var all = await tasks.SearchAsync(TaskFilter.All);          // без архива
            var graph = await dependencies.GetGraphAsync();
            var blockers = await dependencies.GetBlockersAsync();
            var (criticalPath, criticalLength) = await dependencies.GetCriticalPathAsync();

            var shown = all.Where(t => ShowDone || !t.IsClosed).ToDictionary(t => t.Id);
            var linked = shown.Keys
                .Where(id => graph.PredecessorsOf(id).Concat(graph.SuccessorsOf(id)).Any(shown.ContainsKey))
                .ToHashSet();
            var visible = shown.Values
                .Where(t => ShowIsolated || linked.Contains(t.Id))
                .OrderBy(t => t.DueAt ?? DateTimeOffset.MaxValue)
                .ThenBy(t => t.Title)
                .ToList();

            var layout = GraphLayout.Compute(graph, visible.Select(t => t.Id));

            var criticalIds = criticalPath.Count > 1 ? criticalPath.Select(t => t.Id).ToHashSet() : [];
            var criticalEdges = criticalPath.Zip(criticalPath.Skip(1), (a, b) => (a.Id, b.Id)).ToHashSet();

            Nodes.Clear();
            var positions = new Dictionary<Guid, (double X, double Y)>();
            foreach (var t in visible)
            {
                var (x, y) = ToCanvas(layout.Positions[t.Id]);
                positions[t.Id] = (x, y);
                Nodes.Add(new GraphNode(
                    t.Id, t.Title, Subtitle(t), ToolTip(t, graph, shown),
                    x, y, criticalIds.Contains(t.Id), t.IsClosed, blockers.ContainsKey(t.Id)));
            }

            Edges.Clear();
            foreach (var t in visible)
            foreach (var s in graph.SuccessorsOf(t.Id))
            {
                if (!positions.TryGetValue(s, out var to))
                    continue;
                var from = positions[t.Id];
                var waypoints = layout.Routes[(t.Id, s)].Select(ToCanvas).ToList();
                Edges.Add(BuildEdge(from, waypoints, to, criticalEdges.Contains((t.Id, s)), t.IsClosed));
            }

            CanvasWidth = layout.LayerCount == 0 ? 0 : 2 * Padding + layout.LayerCount * (NodeWidth + GapX) - GapX;
            CanvasHeight = layout.RowCount == 0 ? 0 : 2 * Padding + layout.RowCount * (NodeHeight + GapY) - GapY;

            if (criticalPath.Count > 1)
            {
                CriticalSummary = $"Критический путь: {criticalPath.Count} {Plural(criticalPath.Count, "задача", "задачи", "задач")}, " +
                                  $"{FormatDuration(criticalLength)} работы";
                CriticalChain = string.Join("  →  ", criticalPath.Select(t => t.Title));
            }
            else
            {
                CriticalSummary = "Критического пути нет: незавершённые задачи не связаны зависимостями.";
                CriticalChain = string.Empty;
            }

            EmptyText = Nodes.Count == 0
                ? "Связей между задачами пока нет. Добавьте их в разделе «Задачи», в блоке «Зависимости» редактора."
                : string.Empty;
        }
        catch (Exception ex)
        {
            dialogs.ShowError("Не удалось построить граф: " + ex.GetBaseException().Message);
        }
    }

    private static (double X, double Y) ToCanvas(LayoutPosition p) =>
        (Padding + p.Layer * (NodeWidth + GapX), Padding + p.Row * (NodeHeight + GapY));

    /// <summary>
    /// Стрелка от правого края карточки-предшественника к левому краю последователя.
    /// Длинная связь проходит через промежуточные точки раскладки — свободные места в пропущенных столбцах,
    /// поэтому не прячется под карточками. Участки между столбцами — кривые Безье с горизонтальными касательными.
    /// </summary>
    private static GraphEdge BuildEdge((double X, double Y) from, IReadOnlyList<(double X, double Y)> waypoints,
        (double X, double Y) to, bool critical, bool satisfied)
    {
        var ci = CultureInfo.InvariantCulture;
        var x = from.X + NodeWidth;
        var y = from.Y + NodeHeight / 2;
        var path = new System.Text.StringBuilder(string.Create(ci, $"M {x},{y}"));

        void CurveTo(double tx, double ty)
        {
            var bend = Math.Max(30, (tx - x) / 2);
            path.Append(string.Create(ci, $" C {x + bend},{y} {tx - bend},{ty} {tx},{ty}"));
            x = tx;
            y = ty;
        }

        foreach (var w in waypoints)
        {
            CurveTo(w.X, w.Y + NodeHeight / 2);
            path.Append(string.Create(ci, $" L {w.X + NodeWidth},{y}"));   // прямой участок через пустую ячейку
            x = w.X + NodeWidth;
        }

        var endX = to.X - 1;
        var endY = to.Y + NodeHeight / 2;
        CurveTo(endX - ArrowLength, endY);

        var curve = Geometry.Parse(path.ToString());
        var arrow = Geometry.Parse(string.Create(ci,
            $"M {endX},{endY} L {endX - ArrowLength},{endY - 5} L {endX - ArrowLength},{endY + 5} Z"));
        curve.Freeze();
        arrow.Freeze();
        return new GraphEdge(curve, arrow, critical, satisfied);
    }

    private static string Subtitle(TaskItem t)
    {
        var parts = new List<string>
        {
            t.EstimateMin is { } m ? FormatDuration(m) : "без оценки"
        };
        if (t.DueAt is { } due)
            parts.Add("до " + due.ToLocalTime().ToString("dd.MM HH:mm"));
        if (t.IsClosed)
            parts.Add("выполнена");
        return string.Join(" · ", parts);
    }

    private static string ToolTip(TaskItem t, DependencyGraph graph, IReadOnlyDictionary<Guid, TaskItem> shown)
    {
        var lines = new List<string> { t.Title };
        if (!string.IsNullOrWhiteSpace(t.Description))
            lines.Add(t.Description!);
        var preds = graph.PredecessorsOf(t.Id).Where(shown.ContainsKey).Select(id => shown[id].Title).ToList();
        if (preds.Count > 0)
            lines.Add("После: " + string.Join(", ", preds));
        lines.Add("Нажмите, чтобы открыть задачу");
        return string.Join(Environment.NewLine, lines);
    }

    internal static string FormatDuration(int minutes)
    {
        var h = minutes / 60;
        var m = minutes % 60;
        return h == 0 ? $"{m} мин" : m == 0 ? $"{h} ч" : $"{h} ч {m} мин";
    }

    private static string Plural(int n, string one, string few, string many)
    {
        var n100 = n % 100;
        var n10 = n % 10;
        if (n100 is >= 11 and <= 14) return many;
        return n10 switch { 1 => one, >= 2 and <= 4 => few, _ => many };
    }
}
