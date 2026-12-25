using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tags.Commands;

public record UpdateTagCommand(
    Guid UserId,
    Guid TagId,
    string Name,
    string Color) : IRequest<Result>;

public class UpdateTagCommandHandler(
    IGenericRepository<Tag> tagRepository,
    IUnitOfWork unitOfWork,
    IMemoryCache cache) : IRequestHandler<UpdateTagCommand, Result>
{
    public async Task<Result> Handle(UpdateTagCommand request, CancellationToken cancellationToken)
    {
        var tag = await tagRepository.FindOneTrackedAsync(
            t => t.Id == request.TagId && t.UserId == request.UserId,
            cancellationToken: cancellationToken);

        if (tag is null)
            return Result.Failure(ErrorMessages.TagNotFound);

        var storedName = BulkTagRules.Normalize(request.Name);
        var existing = await tagRepository.FindAsync(
            t => t.UserId == request.UserId && t.Name == storedName && t.Id != request.TagId,
            cancellationToken);

        if (existing.Count > 0)
            return Result.Failure(ErrorMessages.DuplicateTagName);

        var (previousName, previousColor) = (tag.Name, tag.Color);
        var result = tag.Update(request.Name, request.Color);
        if (result.IsFailure)
            return result;

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (DbUniqueViolation.IsUniqueViolation(exception))
        {
            tag.Update(previousName, previousColor);
            return Result.Failure(ErrorMessages.DuplicateTagName);
        }

        await CacheInvalidationHelper.InvalidateReferenceCacheAsync(cache, request.UserId, ReferenceCacheKeys.Tags(request.UserId));

        return Result.Success();
    }
}
