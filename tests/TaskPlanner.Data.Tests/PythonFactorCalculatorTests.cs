using TaskPlanner.Core.Analytics;
using TaskPlanner.Data.Analytics;
using Xunit;

namespace TaskPlanner.Data.Tests;

/// <summary>
/// Запуск настоящего модуля на Python. Если на машине нет Python или pandas, тест проверяет,
/// что приложение получает понятное сообщение, а не падает.
/// </summary>
public class PythonFactorCalculatorTests
{
    private static string ModuleDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "analytics", "taskplanner_analytics")))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("analytics не найден"), "analytics");
    }

    private static bool EnvironmentMissing(FactorResult r) =>
        r.Error is { } e && (e.StartsWith("Python не найден") || e.Contains("не хватает библиотек"));

    [Fact]
    public async Task ComputesFactorsByCategory_WithCyrillic()
    {
        var calc = new PythonFactorCalculator(new PythonAnalyticsOptions { ModuleDirectory = ModuleDir() });

        var r = await calc.ComputeAsync([
            new FactorObservation(Guid.NewGuid(), "Учёба", 60, 75),
            new FactorObservation(Guid.NewGuid(), "Учёба", 30, 30),
            new FactorObservation(Guid.NewGuid(), null, null, 20)
        ]);

        if (EnvironmentMissing(r)) return;
        Assert.True(r.IsSuccess, r.Error);
        var study = r.Groups.Single(g => g.Category == "Учёба");
        Assert.Equal(2, study.Observations);
        Assert.Equal(1.167, study.Factor);                   // 105 / 90
        Assert.Null(r.Groups.Single(g => g.Category == "Без категории").Factor);   // сумма оценок 0
        Assert.Equal(3, r.Overall!.Observations);
    }

    [Fact]
    public async Task EmptyInput_IsFine()
    {
        var r = await new PythonFactorCalculator(new PythonAnalyticsOptions { ModuleDirectory = ModuleDir() }).ComputeAsync([]);
        if (EnvironmentMissing(r)) return;
        Assert.True(r.IsSuccess, r.Error);
        Assert.Empty(r.Groups);
    }

    [Fact]
    public async Task MissingPython_GivesReadableError()
    {
        var r = await new PythonFactorCalculator(new PythonAnalyticsOptions
        {
            ModuleDirectory = ModuleDir(), PythonPath = "/нет/такого/python"
        }).ComputeAsync([]);

        Assert.StartsWith("Python не найден", r.Error);
    }

    [Fact]
    public async Task MissingModule_GivesReadableError()
    {
        var r = await new PythonFactorCalculator(new PythonAnalyticsOptions { ModuleDirectory = Path.GetTempPath() })
            .ComputeAsync([]);

        Assert.Contains("Не найден модуль аналитики", r.Error);
    }
}
