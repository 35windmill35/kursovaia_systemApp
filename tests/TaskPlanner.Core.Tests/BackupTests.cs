using TaskPlanner.Core.Backup;
using Xunit;

namespace TaskPlanner.Core.Tests;

/// <summary>Подделка pg_dump: пишет файл заданного размера или сообщает об ошибке.</summary>
public sealed class FakeBackupRunner : IBackupRunner
{
    public string? Error { get; set; }
    public List<string> Dumped { get; } = new();

    public Task<BackupResult> DumpAsync(string filePath, CancellationToken ct = default)
    {
        Dumped.Add(filePath);
        if (Error != null)
        {
            File.WriteAllText(filePath, "обрыв"); // как недописанный файл
            return Task.FromResult(BackupResult.Fail(Error));
        }
        File.WriteAllBytes(filePath, new byte[2048]);
        return Task.FromResult(new BackupResult(true, filePath, 2048, null));
    }
}

public class BackupTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 16, 30, 5, TimeSpan.FromHours(3));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tp-backup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void FileName_RoundTrips_AndForeignFilesIgnored()
    {
        var name = BackupPolicy.FileName(Now);
        Assert.Equal("taskplanner-2026-12-21_16-30-05.backup", name);
        Assert.Equal(new DateTime(2026, 12, 21, 16, 30, 5), BackupPolicy.ParseTime(name));
        Assert.Null(BackupPolicy.ParseTime("diploma.backup"));
        Assert.Null(BackupPolicy.ParseTime("taskplanner-2026-13-40_99-99-99.backup"));
    }

    [Fact]
    public void IsDue()
    {
        var day = TimeSpan.FromDays(1);
        Assert.True(BackupPolicy.IsDue(null, Now, day));
        Assert.False(BackupPolicy.IsDue(Now.AddHours(-5), Now, day));
        Assert.True(BackupPolicy.IsDue(Now.AddDays(-1), Now, day));
        Assert.True(BackupPolicy.IsDue(Now.AddHours(2), Now, day)); // часы перевели назад
    }

    [Fact]
    public void ToDelete_KeepsNewest_AndNeverForeignFiles()
    {
        var files = Enumerable.Range(0, 5).Select(i => BackupPolicy.FileName(Now.AddDays(-i)))
            .Append("my-thesis.backup").ToList();
        var delete = BackupPolicy.ToDelete(files, keep: 3);
        Assert.Equal(new[] { BackupPolicy.FileName(Now.AddDays(-3)), BackupPolicy.FileName(Now.AddDays(-4)) }, delete);
        Assert.DoesNotContain("my-thesis.backup", delete);
    }

    [Fact]
    public async Task Create_WritesFile_AndRemovesOldCopies()
    {
        var runner = new FakeBackupRunner();
        var service = new BackupService(runner);
        for (var i = 3; i >= 1; i--)
            await service.CreateAsync(_dir, keep: 2, Now.AddDays(-i));
        File.WriteAllText(Path.Combine(_dir, "чужой.backup"), "x");

        var result = await service.CreateAsync(_dir, keep: 2, Now);

        Assert.True(result.Success);
        var left = Directory.GetFiles(_dir).Select(Path.GetFileName).OrderBy(n => n).ToList();
        Assert.Equal(new[] { BackupPolicy.FileName(Now.AddDays(-1)), BackupPolicy.FileName(Now), "чужой.backup" }, left);
    }

    [Fact]
    public async Task FailedDump_LeavesNoPartialFile()
    {
        var runner = new FakeBackupRunner { Error = "pg_dump: ошибка подключения" };
        var result = await new BackupService(runner).CreateAsync(_dir, 5, Now);

        Assert.False(result.Success);
        Assert.Equal("pg_dump: ошибка подключения", result.Error);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task NoFolder_IsError()
    {
        var result = await new BackupService(new FakeBackupRunner()).CreateAsync("  ", 5, Now);
        Assert.False(result.Success);
    }

    [Fact]
    public void FormatSize()
    {
        Assert.Equal("512 Б", BackupPolicy.FormatSize(512));
        Assert.Equal("2 КБ", BackupPolicy.FormatSize(2048));
        Assert.Equal("2,1 МБ", BackupPolicy.FormatSize((long)(2.1 * 1024 * 1024)).Replace('.', ','));
    }
}
