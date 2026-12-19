namespace TaskPlanner.Core.Services;

/// <summary>Результат расчёта критического пути.</summary>
/// <param name="Path">Задачи критического пути в порядке выполнения.</param>
/// <param name="Length">Суммарная длительность пути, мин.</param>
public sealed record CriticalPathResult(IReadOnlyList<Guid> Path, int Length);

/// <summary>
/// Граф зависимостей «successor начинается после predecessor» (ФТ-5).
/// Неизменяемый снимок: строится из списка рёбер, все алгоритмы работают за O(V + E).
/// </summary>
public sealed class DependencyGraph
{
    private readonly Dictionary<Guid, List<Guid>> _successors = new();
    private readonly Dictionary<Guid, List<Guid>> _predecessors = new();
    private readonly HashSet<Guid> _nodes = new();

    public DependencyGraph(IEnumerable<(Guid Predecessor, Guid Successor)> edges)
    {
        foreach (var (pred, succ) in edges)
        {
            if (Contains(pred, succ))
                continue;
            Get(_successors, pred).Add(succ);
            Get(_predecessors, succ).Add(pred);
            _nodes.Add(pred);
            _nodes.Add(succ);
        }
    }

    /// <summary>Узлы, у которых есть хотя бы одна связь.</summary>
    public IReadOnlyCollection<Guid> Nodes => _nodes;

    public int EdgeCount => _successors.Values.Sum(l => l.Count);

    public IReadOnlyList<Guid> PredecessorsOf(Guid id) =>
        _predecessors.TryGetValue(id, out var l) ? l : Array.Empty<Guid>();

    public IReadOnlyList<Guid> SuccessorsOf(Guid id) =>
        _successors.TryGetValue(id, out var l) ? l : Array.Empty<Guid>();

    public bool Contains(Guid predecessor, Guid successor) =>
        _successors.TryGetValue(predecessor, out var l) && l.Contains(successor);

    /// <summary>
    /// Создаст ли ребро predecessor → successor цикл. Цикл появится, если predecessor
    /// уже достижим из successor (или это одна и та же задача).
    /// </summary>
    public bool WouldCreateCycle(Guid predecessor, Guid successor) =>
        predecessor == successor || FindPath(successor, predecessor) != null;

    /// <summary>
    /// Путь from → … → to по направлению рёбер (обход в ширину) или null, если его нет.
    /// Нужен, чтобы показать пользователю, через какие задачи замкнулся бы цикл.
    /// </summary>
    public IReadOnlyList<Guid>? FindPath(Guid from, Guid to)
    {
        if (from == to)
            return new[] { from };

        var cameFrom = new Dictionary<Guid, Guid>();
        var queue = new Queue<Guid>();
        queue.Enqueue(from);
        var visited = new HashSet<Guid> { from };

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            foreach (var next in SuccessorsOf(node))
            {
                if (!visited.Add(next))
                    continue;
                cameFrom[next] = node;
                if (next == to)
                {
                    var path = new List<Guid> { to };
                    while (path[^1] != from)
                        path.Add(cameFrom[path[^1]]);
                    path.Reverse();
                    return path;
                }
                queue.Enqueue(next);
            }
        }
        return null;
    }

    /// <summary>
    /// Топологическая сортировка (алгоритм Кана) для указанного набора задач:
    /// каждая задача идёт после всех своих предшественников из этого набора.
    /// Рёбра к задачам вне набора не учитываются. При равенстве сохраняется исходный порядок <paramref name="nodes"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">В графе есть цикл.</exception>
    public IReadOnlyList<Guid> TopologicalOrder(IEnumerable<Guid> nodes)
    {
        var order = nodes.Distinct().ToList();
        var position = order.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        var inDegree = order.ToDictionary(id => id, id => PredecessorsOf(id).Count(position.ContainsKey));

        // Очередь с приоритетом по исходной позиции — результат детерминирован.
        var ready = new PriorityQueue<Guid, int>();
        foreach (var id in order.Where(id => inDegree[id] == 0))
            ready.Enqueue(id, position[id]);

        var result = new List<Guid>(order.Count);
        while (ready.TryDequeue(out var id, out _))
        {
            result.Add(id);
            foreach (var succ in SuccessorsOf(id))
            {
                if (!inDegree.ContainsKey(succ))
                    continue;
                if (--inDegree[succ] == 0)
                    ready.Enqueue(succ, position[succ]);
            }
        }

        if (result.Count != order.Count)
            throw new InvalidOperationException("Граф зависимостей содержит цикл.");
        return result;
    }

    /// <summary>
    /// Критический путь — самая длинная по сумме длительностей цепочка зависимых задач
    /// среди переданных (ключи <paramref name="durations"/>). Задачи без связей тоже
    /// рассматриваются: если одиночная задача длиннее любой цепочки, путь состоит из неё одной.
    /// </summary>
    public CriticalPathResult CriticalPath(IReadOnlyDictionary<Guid, int> durations)
    {
        if (durations.Count == 0)
            return new CriticalPathResult(Array.Empty<Guid>(), 0);

        var order = TopologicalOrder(durations.Keys);
        var finish = new Dictionary<Guid, int>(order.Count);   // самое раннее окончание
        var prev = new Dictionary<Guid, Guid>(order.Count);

        foreach (var id in order)
        {
            var start = 0;
            foreach (var p in PredecessorsOf(id))
            {
                if (finish.TryGetValue(p, out var f) && f > start)
                {
                    start = f;
                    prev[id] = p;
                }
            }
            finish[id] = start + Math.Max(0, durations[id]);
        }

        // Конец пути — задача с наибольшим окончанием (первая в топологическом порядке при равенстве).
        var end = order[0];
        foreach (var id in order)
            if (finish[id] > finish[end])
                end = id;

        var path = new List<Guid> { end };
        while (prev.TryGetValue(path[^1], out var p))
            path.Add(p);
        path.Reverse();
        return new CriticalPathResult(path, finish[end]);
    }

    private static List<Guid> Get(Dictionary<Guid, List<Guid>> map, Guid key)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = new List<Guid>();
        return list;
    }
}
