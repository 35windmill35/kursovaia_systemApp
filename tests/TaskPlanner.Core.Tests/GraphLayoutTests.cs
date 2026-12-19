using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class GraphLayoutTests
{
    private static Guid G(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    [Fact]
    public void Layers_FollowLongestChain()
    {
        // 1 → 2 → 3, и короткая связь 1 → 3: задача 3 всё равно в слое 2.
        var g = new DependencyGraph([(G(1), G(2)), (G(2), G(3)), (G(1), G(3))]);

        var layout = GraphLayout.Compute(g, [G(1), G(2), G(3)]).Positions;

        Assert.Equal(0, layout[G(1)].Layer);
        Assert.Equal(1, layout[G(2)].Layer);
        Assert.Equal(2, layout[G(3)].Layer);
    }

    [Fact]
    public void EveryEdge_PointsRight()
    {
        var g = new DependencyGraph([(G(1), G(3)), (G(2), G(3)), (G(3), G(4)), (G(2), G(5)), (G(5), G(4))]);

        var layout = GraphLayout.Compute(g, Enumerable.Range(1, 5).Select(G)).Positions;

        foreach (var p in layout.Keys)
            foreach (var s in g.SuccessorsOf(p))
                Assert.True(layout[s].Layer > layout[p].Layer);
    }

    [Fact]
    public void Rows_AreUniqueWithinLayer()
    {
        var g = new DependencyGraph([(G(1), G(4)), (G(2), G(4)), (G(3), G(5))]);

        var layout = GraphLayout.Compute(g, Enumerable.Range(1, 6).Select(G)).Positions;

        foreach (var layer in layout.Values.GroupBy(p => p.Layer))
            Assert.Equal(layer.Count(), layer.Select(p => p.Row).Distinct().Count());
        Assert.Equal(0, layout[G(6)].Layer); // одиночная задача
    }

    [Fact]
    public void Barycenter_RemovesAvoidableCrossings()
    {
        // Входной порядок специально «перекрещён»: 1→4, 2→3.
        // Без переупорядочивания стрелки пересекаются; барицентр ставит 4 над 3.
        var g = new DependencyGraph([(G(1), G(4)), (G(2), G(3))]);

        var layout = GraphLayout.Compute(g, [G(1), G(2), G(3), G(4)]);

        Assert.Equal(0, GraphLayout.CountCrossings(layout));
        Assert.True(layout.Positions[G(4)].Row < layout.Positions[G(3)].Row);
    }

    [Fact]
    public void LargerGraph_HasFewCrossings()
    {
        // Два независимых «ромба», перемешанные во входном порядке.
        var g = new DependencyGraph([
            (G(1), G(3)), (G(1), G(4)), (G(3), G(7)), (G(4), G(7)),
            (G(2), G(5)), (G(2), G(6)), (G(5), G(8)), (G(6), G(8))]);
        var nodes = new[] { 1, 2, 5, 3, 6, 4, 8, 7 }.Select(G);

        var layout = GraphLayout.Compute(g, nodes);

        Assert.Equal(0, GraphLayout.CountCrossings(layout));
    }

    [Fact]
    public void LongEdge_GetsWaypointInEverySkippedLayer_OnFreeRows()
    {
        // 1 → 2 → 3 → 4 и длинная связь 1 → 4 через два столбца.
        var g = new DependencyGraph([(G(1), G(2)), (G(2), G(3)), (G(3), G(4)), (G(1), G(4))]);

        var layout = GraphLayout.Compute(g, [G(1), G(2), G(3), G(4)]);

        var route = layout.Routes[(G(1), G(4))];
        Assert.Equal(new[] { 1, 2 }, route.Select(p => p.Layer).ToArray());
        // Промежуточные точки не совпадают с карточками задач.
        foreach (var point in route)
            Assert.DoesNotContain(point, layout.Positions.Values);
        Assert.Empty(layout.Routes[(G(1), G(2))]); // соседние столбцы — без точек
        Assert.Equal(2, layout.RowCount);
    }

    [Fact]
    public void Empty()
    {
        var layout = GraphLayout.Compute(new DependencyGraph([]), []);
        Assert.Empty(layout.Positions);
        Assert.Equal(0, layout.RowCount);
    }
}
