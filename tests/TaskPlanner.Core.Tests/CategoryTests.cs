using TaskPlanner.Core.Services;
using Xunit;

namespace TaskPlanner.Core.Tests;

/// <summary>Управление категориями (PLAN 1.7).</summary>
public class CategoryTests
{
    private readonly InMemoryTaskRepository _repo = new();
    private readonly TaskService _service;

    public CategoryTests() =>
        _service = new TaskService(_repo, new FakeClock(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(3))));

    [Fact]
    public async Task Usage_CountsTasksPerCategory_IncludingArchived()
    {
        var study = await _service.GetOrCreateCategoryAsync("Учёба");
        await _service.GetOrCreateCategoryAsync("Дом");
        await _service.CreateAsync(new TaskDraft { Title = "Лаба", CategoryId = study.Id });
        var old = await _service.CreateAsync(new TaskDraft { Title = "Старое", CategoryId = study.Id });
        await _service.ArchiveAsync(old.Id);

        var usage = await _service.GetCategoryUsageAsync();

        Assert.Equal(2, usage.Single(u => u.Category.Name == "Учёба").TaskCount);
        Assert.Equal(0, usage.Single(u => u.Category.Name == "Дом").TaskCount);
    }

    [Fact]
    public async Task Rename_TrimsAndChecksDuplicates()
    {
        var study = await _service.GetOrCreateCategoryAsync("Учёба");
        await _service.GetOrCreateCategoryAsync("Дом");

        await _service.RenameCategoryAsync(study.Id, "  Университет ");
        Assert.Contains(await _service.GetCategoriesAsync(), c => c.Name == "Университет");

        var dup = await Assert.ThrowsAsync<ValidationException>(() => _service.RenameCategoryAsync(study.Id, "дом"));
        Assert.Contains("уже есть", dup.Message);
        await Assert.ThrowsAsync<ValidationException>(() => _service.RenameCategoryAsync(study.Id, "   "));
        await Assert.ThrowsAsync<ValidationException>(() => _service.RenameCategoryAsync(study.Id, new string('я', 101)));
        await Assert.ThrowsAsync<ValidationException>(() => _service.RenameCategoryAsync(Guid.NewGuid(), "Новое"));

        // смена регистра своего же названия — не дубликат
        await _service.RenameCategoryAsync(study.Id, "университет");
    }

    [Fact]
    public async Task Delete_KeepsTasks_WithoutCategory()
    {
        var study = await _service.GetOrCreateCategoryAsync("Учёба");
        var task = await _service.CreateAsync(new TaskDraft { Title = "Лаба", CategoryId = study.Id });

        await _service.DeleteCategoryAsync(study.Id);

        Assert.Empty(await _service.GetCategoriesAsync());
        var kept = await _service.GetAsync(task.Id);
        Assert.NotNull(kept);
        Assert.Null(kept!.CategoryId);
    }
}
