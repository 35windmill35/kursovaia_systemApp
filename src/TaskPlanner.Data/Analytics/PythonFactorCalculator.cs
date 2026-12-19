using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaskPlanner.Core.Analytics;

namespace TaskPlanner.Data.Analytics;

/// <summary>Где искать Python и модуль аналитики.</summary>
public sealed record PythonAnalyticsOptions
{
    /// <summary>Путь к python.exe; пусто — автоматически (py -3, затем python, затем python3).</summary>
    public string? PythonPath { get; init; }

    /// <summary>Папка, в которой лежит пакет taskplanner_analytics.</summary>
    public string ModuleDirectory { get; init; } = Path.Combine(AppContext.BaseDirectory, "analytics");

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Поправочные коэффициенты через модуль на Python (ФТ-9, PLAN 2.26): отдельный процесс
/// <c>python -m taskplanner_analytics</c>, запрос JSON — в stdin, ответ JSON — из stdout (UTF-8).
/// Любая проблема (нет Python, нет pandas, ошибка расчёта, тайм-аут) возвращается текстом в <see cref="FactorResult.Error"/>,
/// а не исключением — экран аналитики показывает сообщение, остальное продолжает работать.
/// </summary>
public sealed class PythonFactorCalculator(PythonAnalyticsOptions options) : IFactorCalculator
{
    public const int SchemaVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public async Task<FactorResult> ComputeAsync(IReadOnlyList<FactorObservation> observations, CancellationToken ct = default)
    {
        if (!Directory.Exists(Path.Combine(options.ModuleDirectory, "taskplanner_analytics")))
            return FactorResult.Fail($"Не найден модуль аналитики в папке {options.ModuleDirectory}.");

        var request = JsonSerializer.SerializeToUtf8Bytes(new Request(SchemaVersion,
            observations.Select(o => new RequestObservation(o.TaskId.ToString(), o.Category, o.EstimateMin, o.ActualMin)).ToList()), Json);

        foreach (var (exe, prefix) in Candidates())
        {
            var run = await RunAsync(exe, prefix, request, ct);
            if (run.NotFound)
                continue;   // этого интерпретатора нет — пробуем следующий
            if (run.TimedOut)
                return FactorResult.Fail($"Модуль аналитики не ответил за {options.Timeout.TotalSeconds:0} с.");
            return Parse(run);
        }
        return FactorResult.Fail(
            "Python не найден. Установите Python 3.12 (python.org, отметьте «Add to PATH») и выполните " +
            "«pip install -r analytics\\requirements.txt», либо укажите путь в appsettings.Local.json → Analytics:PythonPath.");
    }

    private IEnumerable<(string Exe, string[] Prefix)> Candidates()
    {
        if (!string.IsNullOrWhiteSpace(options.PythonPath))
        {
            yield return (options.PythonPath!, []);
            yield break;
        }
        if (OperatingSystem.IsWindows())
            yield return ("py", ["-3"]);   // стандартный запускатель Python для Windows
        yield return ("python", []);
        yield return ("python3", []);
    }

    private sealed record RunResult(bool NotFound, bool TimedOut, int ExitCode, string Stdout, string Stderr);

    private async Task<RunResult> RunAsync(string exe, string[] prefix, byte[] request, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = options.ModuleDirectory
        };
        foreach (var a in prefix)
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("taskplanner_analytics");
        psi.Environment["PYTHONPATH"] = options.ModuleDirectory;
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUTF8"] = "1";

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new Win32Exception();
        }
        catch (Win32Exception)
        {
            return new RunResult(true, false, -1, "", "");
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.Timeout);
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.StandardInput.BaseStream.WriteAsync(request, timeout.Token);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                return new RunResult(false, false, process.ExitCode, await stdout, await stderr);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new RunResult(false, true, -1, "", "");
            }
        }
    }

    private static FactorResult Parse(RunResult run)
    {
        Response? response = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(run.Stdout))
                response = JsonSerializer.Deserialize<Response>(run.Stdout, Json);
        }
        catch (JsonException)
        {
        }

        if (response?.Error is { } error)
            return FactorResult.Fail("Модуль аналитики: " + error);
        if (run.ExitCode != 0 || response == null)
        {
            if (run.Stderr.Contains("ModuleNotFoundError") || run.Stderr.Contains("No module named"))
                return FactorResult.Fail("Для аналитики не хватает библиотек Python. Выполните в папке проекта: " +
                                         "pip install -r analytics\\requirements.txt");
            var details = string.IsNullOrWhiteSpace(run.Stderr) ? run.Stdout : run.Stderr;
            return FactorResult.Fail($"Модуль аналитики завершился с ошибкой (код {run.ExitCode}): " + Tail(details));
        }
        if (response.SchemaVersion != SchemaVersion)
            return FactorResult.Fail($"Модуль аналитики вернул схему версии {response.SchemaVersion}, ожидается {SchemaVersion}.");

        return new FactorResult(response.Groups?.Select(Map).ToList() ?? [], response.Overall is { } o ? Map(o) : null, null);
    }

    private static FactorGroup Map(ResponseGroup g) =>
        new(g.Category ?? "", g.Observations, g.EstimateTotalMin, g.ActualTotalMin, g.Factor, g.MedianRatio, g.RatioStd);

    private static string Tail(string text)
    {
        var lines = text.Trim().Split('\n');
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 3))).Trim();
    }

    // DTO контракта (имена полей — snake_case, как в Python).
    private sealed record Request(int SchemaVersion, IReadOnlyList<RequestObservation> Observations);
    private sealed record RequestObservation(string TaskId, string? Category, int? EstimateMin, double ActualMin);

    private sealed record Response(int SchemaVersion, List<ResponseGroup>? Groups, ResponseGroup? Overall, string? Error);

    private sealed record ResponseGroup(
        string? Category, int Observations, double EstimateTotalMin, double ActualTotalMin,
        double? Factor, double? MedianRatio, double? RatioStd);
}
