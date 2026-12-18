using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.ChecklistTemplates.Commands;

public static class BulkTemplateStatus
{
    public const string Success = "success";
    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
}

public record BulkTemplateItemResult(int Index, string Status, Guid? TemplateId = null, string? Error = null);

public record BulkTemplateResult(IReadOnlyList<BulkTemplateItemResult> Results);

public record BulkTemplateCreateItem(string? Name, IReadOnlyList<string>? Items);

public record BulkTemplateUpdateItem(Guid TemplateId, string? Name = null, IReadOnlyList<string>? Items = null);

public record BulkCreateChecklistTemplatesCommand(
    Guid UserId, IReadOnlyList<BulkTemplateCreateItem> Templates)
    : IRequest<Result<BulkTemplateResult>>, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => BulkItemsFingerprint.Of(Templates);
}

public record BulkUpdateChecklistTemplatesCommand(
    Guid UserId, IReadOnlyList<BulkTemplateUpdateItem> Templates) : IRequest<Result<BulkTemplateResult>>;

public record BulkDeleteChecklistTemplatesCommand(
    Guid UserId, IReadOnlyList<Guid> TemplateIds) : IRequest<Result<BulkTemplateResult>>;

/// <summary>One owner-scoped load of the templates of a call, then the single save and cache reset.</summary>
internal sealed class BulkTemplateSession(
    IGenericRepository<ChecklistTemplate> repository, IUnitOfWork unitOfWork, IMemoryCache cache, Guid userId)
{
    private readonly List<BulkTemplateItemResult> results = [];

    public async Task<Dictionary<Guid, ChecklistTemplate>> LoadAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var wanted = ids.ToHashSet();
        return (await repository.FindTrackedAsync(t => wanted.Contains(t.Id) && t.UserId == userId, ct))
            .ToDictionary(t => t.Id);
    }

    public void Add(string status, Guid? id = null, string? error = null) =>
        results.Add(new BulkTemplateItemResult(results.Count, status, id, error));

    public void NotFound(Guid id) => Add(BulkTemplateStatus.NotFound, id, ErrorMessages.TemplateNotFound.Message);

    public void Apply(Result outcome, Guid? id) =>
        Add(outcome.IsSuccess ? BulkTemplateStatus.Success : BulkTemplateStatus.Invalid, id, outcome.IsSuccess ? null : outcome.Error);

    public async Task<Result<BulkTemplateResult>> CommitAsync(CancellationToken ct)
    {
        if (results.Any(result => result.Status == BulkTemplateStatus.Success))
        {
            await unitOfWork.SaveChangesAsync(ct);
            await CacheInvalidationHelper.InvalidateReferenceCacheAsync(cache, userId, ReferenceCacheKeys.ChecklistTemplates(userId));
        }
        return Result.Success(new BulkTemplateResult(results));
    }
}

public class BulkCreateChecklistTemplatesCommandHandler(
    IGenericRepository<ChecklistTemplate> repository, IUnitOfWork unitOfWork, IMemoryCache cache)
    : IRequestHandler<BulkCreateChecklistTemplatesCommand, Result<BulkTemplateResult>>
{
    public async Task<Result<BulkTemplateResult>> Handle(BulkCreateChecklistTemplatesCommand request, CancellationToken ct)
    {
        var session = new BulkTemplateSession(repository, unitOfWork, cache, request.UserId);
        foreach (var item in request.Templates)
        {
            var created = ChecklistTemplate.Create(request.UserId, item.Name ?? "", item.Items ?? []);
            if (created.IsSuccess)
                await repository.AddAsync(created.Value, ct);
            session.Apply(created, created.IsSuccess ? created.Value.Id : null);
        }
        return await session.CommitAsync(ct);
    }
}

public class BulkUpdateChecklistTemplatesCommandHandler(
    IGenericRepository<ChecklistTemplate> repository, IUnitOfWork unitOfWork, IMemoryCache cache)
    : IRequestHandler<BulkUpdateChecklistTemplatesCommand, Result<BulkTemplateResult>>
{
    public async Task<Result<BulkTemplateResult>> Handle(BulkUpdateChecklistTemplatesCommand request, CancellationToken ct)
    {
        var session = new BulkTemplateSession(repository, unitOfWork, cache, request.UserId);
        var owned = await session.LoadAsync(request.Templates.Select(item => item.TemplateId), ct);
        foreach (var item in request.Templates)
        {
            if (!owned.TryGetValue(item.TemplateId, out var template))
                session.NotFound(item.TemplateId);
            else if (item.Name is null && item.Items is null)
                session.Add(BulkTemplateStatus.Invalid, item.TemplateId, "Provide a template name, items, or both.");
            else
                session.Apply(template.Update(item.Name ?? template.Name, item.Items ?? template.Items), item.TemplateId);
        }
        return await session.CommitAsync(ct);
    }
}

public class BulkDeleteChecklistTemplatesCommandHandler(
    IGenericRepository<ChecklistTemplate> repository, IUnitOfWork unitOfWork, IMemoryCache cache)
    : IRequestHandler<BulkDeleteChecklistTemplatesCommand, Result<BulkTemplateResult>>
{
    public async Task<Result<BulkTemplateResult>> Handle(BulkDeleteChecklistTemplatesCommand request, CancellationToken ct)
    {
        var session = new BulkTemplateSession(repository, unitOfWork, cache, request.UserId);
        var owned = await session.LoadAsync(request.TemplateIds, ct);
        foreach (var id in request.TemplateIds)
        {
            if (!owned.TryGetValue(id, out var template))
                session.NotFound(id);
            else
            {
                template.SoftDelete();
                session.Add(BulkTemplateStatus.Success, id);
            }
        }
        return await session.CommitAsync(ct);
    }
}
