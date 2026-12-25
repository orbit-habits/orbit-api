using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tags.Commands;

public record CreateTagCommand(
    Guid UserId,
    string Name,
    string Color) : IRequest<Result<Guid>>, IIdempotentCommand;

public class CreateTagCommandHandler(
    IGenericRepository<Tag> tagRepository,
    IUnitOfWork unitOfWork,
    IMemoryCache cache) : IRequestHandler<CreateTagCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreateTagCommand request, CancellationToken cancellationToken)
    {
        var storedName = BulkTagRules.Normalize(request.Name);
        var nameAlreadyExists = await tagRepository.AnyAsync(
            t => t.UserId == request.UserId && t.Name == storedName,
            cancellationToken);

        if (nameAlreadyExists)
            return Result.Failure<Guid>(ErrorMessages.DuplicateTagName);

        var result = Tag.Create(request.UserId, request.Name, request.Color);
        if (result.IsFailure)
            return result.PropagateError<Guid>();

        await tagRepository.AddAsync(result.Value, cancellationToken);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (DbUniqueViolation.IsUniqueViolation(exception))
        {
            tagRepository.Remove(result.Value);
            return Result.Failure<Guid>(ErrorMessages.DuplicateTagName);
        }

        await CacheInvalidationHelper.InvalidateReferenceCacheAsync(cache, request.UserId, ReferenceCacheKeys.Tags(request.UserId));

        return Result.Success(result.Value.Id);
    }
}
