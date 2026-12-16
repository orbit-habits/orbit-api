using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tags.Commands;

public record BulkDeleteTagsCommand(
    Guid UserId,
    IReadOnlyList<Guid> TagIds) : IRequest<Result<BulkTagResult>>;

public record BulkRestoreTagsCommand(
    Guid UserId,
    IReadOnlyList<Guid> TagIds) : IRequest<Result<BulkTagResult>>, IConcurrencyRetryable;

public class BulkDeleteTagsCommandHandler(
    IGenericRepository<Tag> tagRepository,
    IGenericRepository<Habit> habitRepository,
    IUnitOfWork unitOfWork,
    IMemoryCache cache) : IRequestHandler<BulkDeleteTagsCommand, Result<BulkTagResult>>
{
    public async Task<Result<BulkTagResult>> Handle(BulkDeleteTagsCommand request, CancellationToken cancellationToken)
    {
        var ids = request.TagIds.Distinct().ToList();
        var tags = (await tagRepository.FindTrackedAsync(
                t => ids.Contains(t.Id) && t.UserId == request.UserId, cancellationToken))
            .ToDictionary(t => t.Id);

        if (tags.Count > 0)
        {
            var habits = await habitRepository.FindTrackedAsync(
                h => h.UserId == request.UserId && h.Tags.Any(t => ids.Contains(t.Id)),
                query => query.Include(h => h.Tags),
                cancellationToken);
            foreach (var habit in habits)
                foreach (var tag in habit.Tags.Where(t => tags.ContainsKey(t.Id)).ToList())
                    habit.RemoveTag(tag);
        }

        var results = new List<BulkTagItemResult>();
        for (var i = 0; i < request.TagIds.Count; i++)
        {
            var id = request.TagIds[i];
            if (!tags.TryGetValue(id, out var tag))
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.NotFound, id, ErrorMessages.TagNotFound.Code));
                continue;
            }

            tag.SoftDelete();
            results.Add(new BulkTagItemResult(i, BulkTagStatus.Success, id));
        }

        if (tags.Count > 0)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            await CacheInvalidationHelper.InvalidateReferenceCacheAsync(cache, request.UserId, ReferenceCacheKeys.Tags(request.UserId));
        }

        return Result.Success(new BulkTagResult(results));
    }
}

public class BulkRestoreTagsCommandHandler(
    IGenericRepository<Tag> tagRepository,
    IUnitOfWork unitOfWork,
    IMemoryCache cache) : IRequestHandler<BulkRestoreTagsCommand, Result<BulkTagResult>>
{
    public async Task<Result<BulkTagResult>> Handle(BulkRestoreTagsCommand request, CancellationToken cancellationToken)
    {
        var ids = request.TagIds.Distinct().ToList();
        var tags = (await tagRepository.FindTrackedIgnoringFiltersAsync(
                t => ids.Contains(t.Id) && t.UserId == request.UserId, cancellationToken))
            .Where(t => t.IsDeleted)
            .ToDictionary(t => t.Id);

        var results = new List<BulkTagItemResult>();
        for (var i = 0; i < request.TagIds.Count; i++)
        {
            var id = request.TagIds[i];
            if (!tags.TryGetValue(id, out var tag))
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.NotFound, id, ErrorMessages.TagNotFound.Code));
                continue;
            }

            tag.Restore();
            results.Add(new BulkTagItemResult(i, BulkTagStatus.Success, id));
        }

        if (tags.Count > 0)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            await CacheInvalidationHelper.InvalidateReferenceCacheAsync(cache, request.UserId, ReferenceCacheKeys.Tags(request.UserId));
        }

        return Result.Success(new BulkTagResult(results));
    }
}
