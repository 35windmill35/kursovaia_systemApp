namespace TaskPlanner.Core.Services;

/// <summary>Положение в раскладке: столбец (слой) и строка внутри столбца.</summary>
public readonly record struct LayoutPosition(int Layer, int Row);

/// <summary>
/// Результат раскладки.
/// <see cref="Positions"/> — места задач; <see cref="Routes"/> — для каждой связи промежуточные точки
/// (по одной в каждом пропущенном столбце), через которые нужно провести стрелку, чтобы она не шла под карточками.
/// </summary>
public sealed record GraphLayoutResult(
    IReadOnlyDictionary<Guid, LayoutPosition> Positions,
    IReadOnlyDictionary<(Guid Predecessor, Guid Successor), IReadOnlyList<LayoutPosition>> Routes)
{
    public int LayerCount => Positions.Count == 0 ? 0 : Positions.Values.Max(p => p.Layer) + 1;

    /// <summary>Сколько строк занято в столбце с учётом промежуточных точек стрелок.</summary>
    public int RowCount =>
        Positions.Values.Concat(Routes.Values.SelectMany(r => r)).Select(p => p.Row + 1).DefaultIfEmpty(0).Max();
}

/// <summary>
/// Послойная раскладка графа зависимостей для отрисовки (метод Сугиямы):
/// 1) слой задачи — длина самой длинной цепочки её предшественников, поэтому все стрелки идут слева направо;
/// 2) связь, перескакивающая через столбцы, разбивается фиктивными узлами — по одному в каждом пропущенном столбце;
/// 3) порядок внутри столбца подбирается барицентрическим методом (узел ближе к средней позиции соседей),
///    что уменьшает число пересечений стрелок.
/// Алгоритм не зависит от WPF и проверяется модульными тестами.
/// </summary>
public static class GraphLayout
{
    /// <summary>Число проходов «вперёд-назад» при упорядочивании столбцов.</summary>
    public const int Sweeps = 6;

    public static GraphLayoutResult Compute(DependencyGraph graph, IEnumerable<Guid> nodes)
    {
        var order = graph.TopologicalOrder(nodes);
        var inSet = order.ToHashSet();

        // 1. Слои.
        var layerOf = new Dictionary<Guid, int>();
        foreach (var id in order)
        {
            var layer = 0;
            foreach (var p in graph.PredecessorsOf(id))
                if (layerOf.TryGetValue(p, out var pl))
                    layer = Math.Max(layer, pl + 1);
            layerOf[id] = layer;
        }

        // 2. Расширенный граф: реальные рёбра соседних слоёв + цепочки через фиктивные узлы.
        var preds = order.ToDictionary(id => id, _ => new List<Guid>());
        var succs = order.ToDictionary(id => id, _ => new List<Guid>());
        var chains = new Dictionary<(Guid, Guid), List<Guid>>();
        void Link(Guid a, Guid b)
        {
            succs[a].Add(b);
            preds[b].Add(a);
        }

        foreach (var p in order)
        foreach (var s in graph.SuccessorsOf(p))
        {
            if (!inSet.Contains(s))
                continue;
            var chain = new List<Guid>();
            var prev = p;
            for (var l = layerOf[p] + 1; l < layerOf[s]; l++)
            {
                var dummy = Guid.NewGuid();
                layerOf[dummy] = l;
                preds[dummy] = new List<Guid>();
                succs[dummy] = new List<Guid>();
                Link(prev, dummy);
                chain.Add(dummy);
                prev = dummy;
            }
            Link(prev, s);
            chains[(p, s)] = chain;
        }

        // Начальный порядок: реальные узлы в топологическом порядке, фиктивные — следом за своими предшественниками.
        var layers = new List<List<Guid>>();
        foreach (var id in order.Concat(chains.Values.SelectMany(c => c)))
        {
            var l = layerOf[id];
            while (layers.Count <= l)
                layers.Add(new List<Guid>());
            layers[l].Add(id);
        }

        var rowOf = new Dictionary<Guid, int>();
        void Renumber(List<Guid> layer)
        {
            for (var i = 0; i < layer.Count; i++)
                rowOf[layer[i]] = i;
        }
        layers.ForEach(Renumber);

        // 3. Барицентрическое упорядочивание.
        void Reorder(List<Guid> layer, Dictionary<Guid, List<Guid>> neighbours)
        {
            var sorted = layer
                .Select(id => (id, key: neighbours[id].Count > 0 ? neighbours[id].Average(n => rowOf[n]) : rowOf[id]))
                .OrderBy(x => x.key)
                .Select(x => x.id)
                .ToList();
            layer.Clear();
            layer.AddRange(sorted);
            Renumber(layer);
        }

        for (var sweep = 0; sweep < Sweeps; sweep++)
        {
            for (var l = 1; l < layers.Count; l++)
                Reorder(layers[l], preds);
            for (var l = layers.Count - 2; l >= 0; l--)
                Reorder(layers[l], succs);
        }

        var positions = order.ToDictionary(id => id, id => new LayoutPosition(layerOf[id], rowOf[id]));
        var routes = chains.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<LayoutPosition>)kv.Value.Select(d => new LayoutPosition(layerOf[d], rowOf[d])).ToList());
        return new GraphLayoutResult(positions, routes);
    }

    /// <summary>
    /// Число пересечений отрезков стрелок между соседними столбцами (с учётом промежуточных точек) —
    /// мера качества раскладки для тестов.
    /// </summary>
    public static int CountCrossings(GraphLayoutResult layout)
    {
        var segments = new List<(LayoutPosition A, LayoutPosition B)>();
        foreach (var ((p, s), route) in layout.Routes)
        {
            var points = new List<LayoutPosition> { layout.Positions[p] };
            points.AddRange(route);
            points.Add(layout.Positions[s]);
            for (var i = 0; i + 1 < points.Count; i++)
                segments.Add((points[i], points[i + 1]));
        }

        var crossings = 0;
        for (var i = 0; i < segments.Count; i++)
        for (var j = i + 1; j < segments.Count; j++)
        {
            var (a1, b1) = segments[i];
            var (a2, b2) = segments[j];
            if (a1.Layer != a2.Layer)
                continue;
            if (a1.Row.CompareTo(a2.Row) * b1.Row.CompareTo(b2.Row) < 0)
                crossings++;
        }
        return crossings;
    }
}
