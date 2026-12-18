using System.Text.RegularExpressions;
using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tags.Commands;

public static class BulkTagStatus
{
    public const string Success = "success";
    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
}

public record BulkTagItemResult(int Index, string Status, Guid? TagId = null, string? Error = null);

public record BulkTagResult(IReadOnlyList<BulkTagItemResult> Results)
{
    public int SucceededCount => Results.Count(r => r.Status == BulkTagStatus.Success);
}

public record BulkCreateTagItem(string Name, string Color);

public record BulkUpdateTagItem(Guid TagId, string Name, string Color);

public record BulkCreateTagsCommand(
    Guid UserId,
    IReadOnlyList<BulkCreateTagItem> Items) : IRequest<Result<BulkTagResult>>, IIdempotentCommand, IIdempotencyFingerprint
{
    public string IdempotencyFingerprint => BulkItemsFingerprint.Of(Items);
}

public record BulkUpdateTagsCommand(
    Guid UserId,
    IReadOnlyList<BulkUpdateTagItem> Items) : IRequest<Result<BulkTagResult>>;

internal static partial class BulkTagRules
{
    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    /// <summary>Checks the same name and color rules as the single tag validators.</summary>
    public static string? Validate(string? name, string? color)
    {
        if (string.IsNullOrWhiteSpace(name))
            return DomainErrors.TagNameRequired.Code;
        if (name.Trim().Length > AppConstants.MaxTagNameLength)
            return DomainErrors.TagNameTooLong.Code;
        if (string.IsNullOrWhiteSpace(color) || !HexColor().IsMatch(color))
            return ValidationErrorCodes.TagColorFormat;
        return null;
    }

    public static string Normalize(string name)
    {
        var trimmed = name.Trim();
        return char.ToUpper(trimmed[0]) + trimmed[1..].ToLower();
    }
}

public class BulkCreateTagsCommandHandler(
    IGenericRepository<Tag> tagRepository,
    IUnitOfWork unitOfWork,
    IMemoryCache cache) : IRequestHandler<BulkCreateTagsCommand, Result<BulkTagResult>>
{
    public async Task<Result<BulkTagResult>> Handle(BulkCreateTagsCommand request, CancellationToken cancellationToken)
    {
        var taken = (await tagRepository.FindAsync(t => t.UserId == request.UserId, cancellationToken))
            .Select(t => t.Name)
            .ToHashSet(StringComparer.Ordinal);
        var results = new List<BulkTagItemResult>();
        var created = new List<Tag>();

        for (var i = 0; i < request.Items.Count; i++)
        {
            var item = request.Items[i];
            if (BulkTagRules.Validate(item.Name, item.Color) is { } invalid)
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.Invalid, Error: invalid));
                continue;
            }

            if (!taken.Add(BulkTagRules.Normalize(item.Name)))
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.Invalid, Error: ErrorMessages.DuplicateTagName.Code));
                continue;
            }

            var tag = Tag.Create(request.UserId, item.Name, item.Color);
            if (tag.IsFailure)
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.Invalid, Error: tag.ErrorCode));
                continue;
            }

            await tagRepository.AddAsync(tag.Value, cancellationToken);
            created.Add(tag.Value);
            results.Add(new BulkTagItemResult(i, BulkTagStatus.Success, tag.Value.Id));
        }

        if (created.Count > 0)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            await CacheInvalidationHelper.InvalidateReferenceCacheAsync(cache, request.UserId, ReferenceCacheKeys.Tags(request.UserId));
        }

        return Result.Success(new BulkTagResult(results));
    }
}

public class BulkUpdateTagsCommandHandler(
    IGenericRepository<Tag> tagRepository,
    IUnitOfWork unitOfWork,
    IMemoryCache cache) : IRequestHandler<BulkUpdateTagsCommand, Result<BulkTagResult>>
{
    public async Task<Result<BulkTagResult>> Handle(BulkUpdateTagsCommand request, CancellationToken cancellationToken)
    {
        var tags = (await tagRepository.FindTrackedAsync(t => t.UserId == request.UserId, cancellationToken))
            .ToDictionary(t => t.Id);
        var owners = tags.Values.ToDictionary(t => t.Name, t => t.Id, StringComparer.Ordinal);
        var results = new List<BulkTagItemResult>();
        var changed = 0;

        for (var i = 0; i < request.Items.Count; i++)
        {
            var item = request.Items[i];
            if (!tags.TryGetValue(item.TagId, out var tag))
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.NotFound, item.TagId, ErrorMessages.TagNotFound.Code));
                continue;
            }

            if (BulkTagRules.Validate(item.Name, item.Color) is { } invalid)
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.Invalid, item.TagId, invalid));
                continue;
            }

            var name = BulkTagRules.Normalize(item.Name);
            if (owners.TryGetValue(name, out var owner) && owner != tag.Id)
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.Invalid, item.TagId, ErrorMessages.DuplicateTagName.Code));
                continue;
            }

            var previousName = tag.Name;
            var update = tag.Update(item.Name, item.Color);
            if (update.IsFailure)
            {
                results.Add(new BulkTagItemResult(i, BulkTagStatus.Invalid, item.TagId, update.ErrorCode));
                continue;
            }

            if (owners.TryGetValue(previousName, out var previousOwner) && previousOwner == tag.Id)
                owners.Remove(previousName);
            owners[name] = tag.Id;
            changed++;
            results.Add(new BulkTagItemResult(i, BulkTagStatus.Success, item.TagId));
        }

        if (changed > 0)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            await CacheInvalidationHelper.InvalidateReferenceCacheAsync(cache, request.UserId, ReferenceCacheKeys.Tags(request.UserId));
        }

        return Result.Success(new BulkTagResult(results));
    }
}
