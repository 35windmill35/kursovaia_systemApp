using TaskPlanner.Core.Abstractions;
using TaskPlanner.Core.Entities;
using TaskPlanner.Core.Services;

namespace TaskPlanner.Core.Environments;

/// <summary>Хранилище шаблонов окружений и ресурсов.</summary>
public interface IEnvironmentRepository
{
    /// <summary>Все шаблоны вместе с ресурсами (ресурсы упорядочены по LaunchOrder).</summary>
    Task<IReadOnlyList<TaskEnvironment>> ListAsync(CancellationToken ct = default);
    Task<TaskEnvironment?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>Создаёт или полностью заменяет шаблон вместе с его ресурсами.</summary>
    Task SaveAsync(TaskEnvironment environment, CancellationToken ct = default);

    /// <summary>Удаляет шаблон; у задач ссылка на него обнуляется.</summary>
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<Resource>> ListTaskResourcesAsync(Guid taskId, CancellationToken ct = default);
    Task ReplaceTaskResourcesAsync(Guid taskId, IReadOnlyList<Resource> resources, CancellationToken ct = default);
}

/// <summary>Черновик ресурса из формы.</summary>
public sealed record ResourceDraft(ResourceType Type, string Target, string? Args = null);

/// <summary>Шаблоны окружений и ресурсы задач (ФТ-7).</summary>
public sealed class EnvironmentService(IEnvironmentRepository repository, ITaskRepository tasks)
{
    public const int MaxNameLength = 100;

    public Task<IReadOnlyList<TaskEnvironment>> ListAsync(CancellationToken ct = default) => repository.ListAsync(ct);

    public Task<TaskEnvironment?> GetAsync(Guid id, CancellationToken ct = default) => repository.GetAsync(id, ct);

    /// <summary>Создаёт (id = null) или обновляет шаблон. Порядок ресурсов в списке — порядок запуска.</summary>
    public async Task<TaskEnvironment> SaveAsync(Guid? id, string name, IReadOnlyList<ResourceDraft> resources,
        CancellationToken ct = default)
    {
        name = name?.Trim() ?? string.Empty;
        if (name.Length == 0)
            throw new ValidationException("Введите название окружения.");
        if (name.Length > MaxNameLength)
            throw new ValidationException($"Название длиннее {MaxNameLength} символов.");

        var existing = await repository.ListAsync(ct);
        if (existing.Any(e => e.Id != id && string.Equals(e.Name, name, StringComparison.CurrentCultureIgnoreCase)))
            throw new ValidationException($"Окружение «{name}» уже есть.");

        var envId = id ?? Guid.NewGuid();
        if (id is { } && existing.All(e => e.Id != id))
            throw new ValidationException("Окружение не найдено — возможно, его уже удалили.");

        var environment = new TaskEnvironment
        {
            Id = envId,
            Name = name,
            Resources = Build(resources, r => r.EnvironmentId = envId)
        };
        await repository.SaveAsync(environment, ct);
        return environment;
    }

    public Task DeleteAsync(Guid id, CancellationToken ct = default) => repository.DeleteAsync(id, ct);

    public Task<IReadOnlyList<Resource>> GetTaskResourcesAsync(Guid taskId, CancellationToken ct = default) =>
        repository.ListTaskResourcesAsync(taskId, ct);

    public async Task SetTaskResourcesAsync(Guid taskId, IReadOnlyList<ResourceDraft> resources, CancellationToken ct = default)
    {
        _ = await tasks.GetAsync(taskId, ct) ?? throw new ValidationException("Задача не найдена.");
        await repository.ReplaceTaskResourcesAsync(taskId, Build(resources, r => r.TaskId = taskId), ct);
    }

    /// <summary>
    /// Что открыть при «Начать работу»: сначала ресурсы шаблона окружения задачи, затем собственные ресурсы задачи,
    /// каждый в своём порядке запуска. Одинаковые ресурсы (тип + цель + аргументы) открываются один раз.
    /// </summary>
    public async Task<IReadOnlyList<Resource>> GetLaunchListAsync(TaskItem task, CancellationToken ct = default)
    {
        var list = new List<Resource>();
        if (task.EnvironmentId is { } envId && await repository.GetAsync(envId, ct) is { } env)
            list.AddRange(env.Resources.OrderBy(r => r.LaunchOrder));
        list.AddRange((await repository.ListTaskResourcesAsync(task.Id, ct)).OrderBy(r => r.LaunchOrder));

        var seen = new HashSet<(ResourceType, string, string)>();
        return list.Where(r => seen.Add((r.Type, Normalize(r.Target), (r.Args ?? string.Empty).Trim()))).ToList();
    }

    /// <summary>Проверка списка ресурсов без сохранения (бросает ValidationException).</summary>
    public static void Validate(IReadOnlyList<ResourceDraft> drafts) => Build(drafts, _ => { });

    /// <summary>Проверяет черновики и превращает их в ресурсы с порядком запуска 0, 1, 2…</summary>
    private static List<Resource> Build(IReadOnlyList<ResourceDraft> drafts, Action<Resource> setOwner)
    {
        var result = new List<Resource>();
        for (var i = 0; i < drafts.Count; i++)
        {
            var d = drafts[i];
            var target = d.Target?.Trim() ?? string.Empty;
            var n = i + 1;
            if (target.Length == 0)
                throw new ValidationException($"Ресурс №{n}: укажите путь, адрес или команду.");
            if (target.Length > 1000)
                throw new ValidationException($"Ресурс №{n}: слишком длинный путь.");
            if (d.Type == ResourceType.Url &&
                !(Uri.TryCreate(target, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
                throw new ValidationException($"Ресурс №{n}: адрес должен начинаться с http:// или https://.");

            var resource = new Resource
            {
                Type = d.Type,
                Target = target,
                Args = string.IsNullOrWhiteSpace(d.Args) ? null : d.Args.Trim(),
                LaunchOrder = i
            };
            setOwner(resource);
            result.Add(resource);
        }
        return result;
    }

    private static string Normalize(string target) => target.Trim().TrimEnd('\\', '/').ToLowerInvariant();

    public static string TypeTitle(ResourceType type) => type switch
    {
        ResourceType.Application => "Программа",
        ResourceType.File => "Файл",
        ResourceType.Folder => "Папка",
        ResourceType.Url => "Сайт",
        ResourceType.Command => "Команда",
        _ => type.ToString()
    };
}
