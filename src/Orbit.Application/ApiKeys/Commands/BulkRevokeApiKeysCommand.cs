using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.ApiKeys.Services;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.ApiKeys.Commands;

public record BulkRevokeApiKeysCommand(
    Guid UserId,
    IReadOnlyList<Guid> KeyIds) : IRequest<Result<BulkRevokeApiKeysResult>>;

public record BulkRevokeApiKeysResult(IReadOnlyList<BulkRevokeApiKeyItemResult> Results);

public record BulkRevokeApiKeyItemResult(
    int Index,
    string Status,
    Guid KeyId,
    string? Error = null);

public static class BulkRevokeStatuses
{
    public const string Success = "success";
    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
}

/// <summary>
/// Revokes many API keys in one call. The emailed-code grant is read once for the whole call,
/// the keys load with one query by id list, and one save writes every revocation.
/// </summary>
public class BulkRevokeApiKeysCommandHandler(
    IGenericRepository<ApiKey> apiKeyRepository,
    IPayGateService payGate,
    IUnitOfWork unitOfWork,
    IMemoryCache cache,
    ApiKeyManagementAuthorization authorization) : IRequestHandler<BulkRevokeApiKeysCommand, Result<BulkRevokeApiKeysResult>>
{
    private const string DuplicateIdError = "The same API key id appears more than once in this call.";

    public async Task<Result<BulkRevokeApiKeysResult>> Handle(BulkRevokeApiKeysCommand request, CancellationToken cancellationToken)
    {
        var gateCheck = await payGate.CanManageApiKeys(request.UserId, cancellationToken);
        if (gateCheck.IsFailure)
            return gateCheck.PropagateError<BulkRevokeApiKeysResult>();

        var requiresStepUp = await authorization.IsRequiredAsync(cancellationToken);
        if (requiresStepUp && !await authorization.HasGrantAsync(request.UserId))
            return Result.Failure<BulkRevokeApiKeysResult>(ErrorMessages.ApiKeyCreationChallengeRequired);

        var distinctIds = request.KeyIds.Distinct().ToList();
        var keysById = await LoadAndRevokeAsync(request.UserId, distinctIds, cancellationToken);

        var seen = new HashSet<Guid>();
        var results = new List<BulkRevokeApiKeyItemResult>(request.KeyIds.Count);
        for (var index = 0; index < request.KeyIds.Count; index++)
        {
            var keyId = request.KeyIds[index];
            if (!seen.Add(keyId))
                results.Add(new BulkRevokeApiKeyItemResult(index, BulkRevokeStatuses.Invalid, keyId, DuplicateIdError));
            else if (!keysById.ContainsKey(keyId))
                results.Add(new BulkRevokeApiKeyItemResult(index, BulkRevokeStatuses.NotFound, keyId, ErrorMessages.ApiKeyNotFound.Message));
            else
                results.Add(new BulkRevokeApiKeyItemResult(index, BulkRevokeStatuses.Success, keyId));
        }

        await CacheInvalidationHelper.InvalidateReferenceCacheAsync(cache, request.UserId, ReferenceCacheKeys.ApiKeys(request.UserId));

        return Result.Success(new BulkRevokeApiKeysResult(results));
    }

    private async Task<Dictionary<Guid, ApiKey>> LoadAndRevokeAsync(
        Guid userId, IReadOnlyList<Guid> keyIds, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var keys = await apiKeyRepository.FindTrackedAsync(
                key => keyIds.Contains(key.Id) && key.UserId == userId, cancellationToken);
            var pending = keys.Where(key => !key.IsRevoked).ToList();
            foreach (var key in pending)
                key.Revoke();
            if (pending.Count == 0)
                return keys.ToDictionary(key => key.Id);

            try
            {
                await unitOfWork.SaveChangesAsync(cancellationToken);
                return keys.ToDictionary(key => key.Id);
            }
            catch (DbUpdateConcurrencyException) when (attempt == 0)
            {
                unitOfWork.ResetTracking();
            }
        }
    }
}
