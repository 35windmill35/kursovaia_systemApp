using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;

namespace TaskPlanner.Core.Services;

/// <summary>Связи одной задачи: от кого она зависит и кого блокирует.</summary>
public sealed record TaskDependencies(IReadOnlyList<TaskItem> Predecessors, IReadOnlyList<TaskItem> Successors);

/// <summary>Служба зависимостей между задачами (ФТ-5).</summary>
public sealed class DependencyService(IDependencyRepository dependencies, ITaskRepository tasks)
{
    /// <summary>Длительность задачи без оценки при расчёте критического пути, мин.</summary>
    public const int DefaultEstimateMin = 30;

    public async Task<DependencyGraph> GetGraphAsync(CancellationToken ct = default)
    {
        var edges = await dependencies.ListAsync(ct);
        return new DependencyGraph(edges.Select(d => (d.PredecessorId, d.SuccessorId)));
    }

    /// <summary>
    /// Добавляет связь «<paramref name="successorId"/> выполняется после <paramref name="predecessorId"/>».
    /// Отклоняет петли, повторы и связи, замыкающие цикл (в сообщении — через какие задачи).
    /// </summary>
    public async Task AddAsync(Guid predecessorId, Guid successorId, CancellationToken ct = default)
    {
        if (predecessorId == successorId)
            throw new ValidationException("Задача не может зависеть от самой себя.");

        var predecessor = await tasks.GetAsync(predecessorId, ct)
                          ?? throw new ValidationException("Предшествующая задача не найдена.");
        var successor = await tasks.GetAsync(successorId, ct)
                        ?? throw new ValidationException("Задача не найдена — возможно, её уже удалили.");

        var graph = await GetGraphAsync(ct);
        if (graph.Contains(predecessorId, successorId))
            throw new ValidationException($"Связь уже есть: «{successor.Title}» выполняется после «{predecessor.Title}».");

        // Цикл замкнётся, если predecessor уже достижим из successor.
        if (graph.FindPath(successorId, predecessorId) is { } path)
        {
            var titles = await TitlesAsync(path, ct);
            throw new ValidationException(
                "Нельзя добавить связь — получится цикл: " +
                string.Join(" → ", titles.Append(titles[0])) + ".");
        }

        await dependencies.AddAsync(new Dependency { PredecessorId = predecessorId, SuccessorId = successorId }, ct);
    }

    public Task RemoveAsync(Guid predecessorId, Guid successorId, CancellationToken ct = default) =>
        dependencies.RemoveAsync(predecessorId, successorId, ct);

    public async Task<TaskDependencies> GetForTaskAsync(Guid taskId, CancellationToken ct = default)
    {
        var graph = await GetGraphAsync(ct);
        return new TaskDependencies(
            await LoadAsync(graph.PredecessorsOf(taskId), ct),
            await LoadAsync(graph.SuccessorsOf(taskId), ct));
    }

    /// <summary>
    /// Для каждой задачи — названия незакрытых предшественников, из-за которых её пока нельзя начинать.
    /// Задачи, которые ничего не ждут, в словарь не попадают.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> GetBlockersAsync(CancellationToken ct = default)
    {
        var graph = await GetGraphAsync(ct);
        var result = new Dictionary<Guid, IReadOnlyList<string>>();
        if (graph.Nodes.Count == 0)
            return result;

        var byId = (await tasks.ListAsync(new TaskFilter { IncludeArchived = true }, ct)).ToDictionary(t => t.Id);
        foreach (var id in graph.Nodes)
        {
            var open = graph.PredecessorsOf(id)
                .Select(p => byId.GetValueOrDefault(p))
                .Where(p => p is { IsClosed: false })
                .Select(p => p!.Title)
                .ToList();
            if (open.Count > 0)
                result[id] = open;
        }
        return result;
    }

    /// <summary>
    /// Критический путь среди незакрытых задач: самая длинная цепочка оставшейся работы.
    /// Для задач без оценки берётся <see cref="DefaultEstimateMin"/>.
    /// </summary>
    public async Task<(IReadOnlyList<TaskItem> Path, int LengthMin)> GetCriticalPathAsync(CancellationToken ct = default)
    {
        var graph = await GetGraphAsync(ct);
        var open = (await tasks.ListAsync(TaskFilter.All, ct)).Where(t => !t.IsClosed).ToList();
        var durations = open.ToDictionary(t => t.Id, t => t.EstimateMin ?? DefaultEstimateMin);

        var result = graph.CriticalPath(durations);
        var byId = open.ToDictionary(t => t.Id);
        return (result.Path.Select(id => byId[id]).ToList(), result.Length);
    }

    private async Task<IReadOnlyList<TaskItem>> LoadAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var list = new List<TaskItem>();
        foreach (var id in ids)
            if (await tasks.GetAsync(id, ct) is { } t)
                list.Add(t);
        return list.OrderBy(t => t.Title).ToList();
    }

    private async Task<List<string>> TitlesAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var titles = new List<string>();
        foreach (var id in ids)
            titles.Add((await tasks.GetAsync(id, ct))?.Title ?? "?");
        return titles.Select(t => $"«{t}»").ToList();
    }
}
