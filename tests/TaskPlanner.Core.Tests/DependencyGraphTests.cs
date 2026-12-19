using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

public class DependencyGraphTests
{
    // Задачи A..F с понятными Guid для читаемых сообщений об ошибках.
    private static readonly Guid A = G(1), B = G(2), C = G(3), D = G(4), E = G(5), F = G(6);

    private static Guid G(int n) => new($"00000000-0000-0000-0000-{n:D12}");

    [Fact]
    public void WouldCreateCycle_DirectAndTransitive()
    {
        // A → B → C
        var g = new DependencyGraph([(A, B), (B, C)]);

        Assert.True(g.WouldCreateCycle(C, A));   // C → A замкнёт A → B → C → A
        Assert.True(g.WouldCreateCycle(B, A));
        Assert.True(g.WouldCreateCycle(A, A));   // петля
        Assert.False(g.WouldCreateCycle(A, C));  // избыточная, но не цикл
        Assert.False(g.WouldCreateCycle(D, A));  // новая задача
    }

    [Fact]
    public void FindPath_ReturnsChainInOrder()
    {
        var g = new DependencyGraph([(A, B), (B, C), (C, D), (A, D)]);

        Assert.Equal(new[] { A, D }, g.FindPath(A, D)!.ToArray());   // кратчайший
        Assert.Equal(new[] { B, C, D }, g.FindPath(B, D)!.ToArray());
        Assert.Null(g.FindPath(D, A));
    }

    [Fact]
    public void DuplicateEdges_AreIgnored()
    {
        var g = new DependencyGraph([(A, B), (A, B)]);

        Assert.Equal(1, g.EdgeCount);
        Assert.Single(g.PredecessorsOf(B));
    }

    [Fact]
    public void TopologicalOrder_RespectsDependencies_AndKeepsInputOrderForTies()
    {
        //   A → C → E
        //   B ↗
        var g = new DependencyGraph([(A, C), (B, C), (C, E)]);

        var order = g.TopologicalOrder([E, D, C, B, A]);

        Assert.Equal(new[] { D, B, A, C, E }, order.ToArray());
    }

    [Fact]
    public void TopologicalOrder_IgnoresEdgesOutsideSubset()
    {
        // B зависит от A, но A в набор не входит (например, уже выполнена).
        var g = new DependencyGraph([(A, B), (B, C)]);

        Assert.Equal(new[] { B, C }, g.TopologicalOrder([C, B]).ToArray());
    }

    [Fact]
    public void TopologicalOrder_Cycle_Throws()
    {
        var g = new DependencyGraph([(A, B), (B, C), (C, A)]);

        Assert.Throws<InvalidOperationException>(() => g.TopologicalOrder([A, B, C]));
    }

    [Fact]
    public void CriticalPath_PicksLongestWeightedChain()
    {
        // A(60) → B(30) → D(10)
        // A(60) → C(90) → D(10)      ← критический: 60 + 90 + 10 = 160
        // E(100) — отдельно
        var g = new DependencyGraph([(A, B), (A, C), (B, D), (C, D)]);
        var durations = new Dictionary<Guid, int> { [A] = 60, [B] = 30, [C] = 90, [D] = 10, [E] = 100 };

        var result = g.CriticalPath(durations);

        Assert.Equal(new[] { A, C, D }, result.Path.ToArray());
        Assert.Equal(160, result.Length);
    }

    [Fact]
    public void CriticalPath_SingleLongTaskBeatsShortChain()
    {
        var g = new DependencyGraph([(A, B)]);
        var durations = new Dictionary<Guid, int> { [A] = 10, [B] = 10, [F] = 45 };

        var result = g.CriticalPath(durations);

        Assert.Equal(new[] { F }, result.Path.ToArray());
        Assert.Equal(45, result.Length);
    }

    [Fact]
    public void CriticalPath_Empty()
    {
        var result = new DependencyGraph([]).CriticalPath(new Dictionary<Guid, int>());

        Assert.Empty(result.Path);
        Assert.Equal(0, result.Length);
    }
}
