using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orbit.Application.Common;
using Orbit.Application.Subscriptions.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Subscriptions.Commands;

public record VerifyPlayPurchaseCommand(Guid UserId, string ProductId, string PurchaseToken) : IRequest<Result<PlayVerifyResponse>>;

public partial class VerifyPlayPurchaseCommandHandler(
    IGenericRepository<User> userRepository,
    IUnitOfWork unitOfWork,
    IPlayBillingService playBilling,
    IPlayReferralCouponConsumer referralCouponConsumer,
    IGenericRepository<PendingCouponCancellation> couponCancellationRepository,
    IOptions<GooglePlaySettings> playSettings,
    ILogger<VerifyPlayPurchaseCommandHandler> logger) : IRequestHandler<VerifyPlayPurchaseCommand, Result<PlayVerifyResponse>>
{
    private readonly GooglePlaySettings _settings = playSettings.Value;

    public async Task<Result<PlayVerifyResponse>> Handle(VerifyPlayPurchaseCommand request, CancellationToken cancellationToken)
    {
        var user = await userRepository.FindOneTrackedAsync(u => u.Id == request.UserId, cancellationToken: cancellationToken);
        if (user is null)
            return Result.Failure<PlayVerifyResponse>(ErrorMessages.UserNotFound);

        PlaySubscriptionState? state;
        try
        {
            state = await playBilling.VerifyAsync(request.ProductId, request.PurchaseToken, cancellationToken);
        }
        catch (BillingProviderException ex)
        {
            LogVerifyError(logger, ex, request.UserId);
            return Result.Failure<PlayVerifyResponse>(ErrorMessages.PaymentServiceUnavailable);
        }

        if (state is null || !state.GrantsOrbitPro(_settings))
        {
            LogPurchaseNotActive(logger, request.UserId);
            return Result.Failure<PlayVerifyResponse>(ErrorMessages.PlayPurchaseNotActive);
        }

        var isOwner = state.AccountId() is { } purchaseAccountId
            ? purchaseAccountId == request.UserId
            : state.Follows(request.PurchaseToken, user.PlayPurchaseToken);
        if (!isOwner)
        {
            LogAccountMismatch(logger, request.UserId);
            return Result.Failure<PlayVerifyResponse>(ErrorMessages.PlayPurchaseAccountMismatch);
        }

        var verifyResult = await SavePurchaseAsync(request, state, cancellationToken);
        if (verifyResult.IsFailure)
            return verifyResult;

        LogPlayPurchaseVerified(logger, request.UserId, state.ExpiresAt);
        if (!state.IsAcknowledged)
            await AcknowledgeAsync(request, state, cancellationToken);
        return verifyResult;
    }

    private async Task AcknowledgeAsync(
        VerifyPlayPurchaseCommand request, PlaySubscriptionState state, CancellationToken cancellationToken)
    {
        try
        {
            await playBilling.AcknowledgeAsync(state.ProductId, request.PurchaseToken, cancellationToken,
                state.AccountToAttach(request.UserId));
        }
        catch (BillingProviderException ex)
        {
            LogAcknowledgeError(logger, ex, request.UserId);
        }
    }

    private async Task<Result<PlayVerifyResponse>> SavePurchaseAsync(
        VerifyPlayPurchaseCommand request, PlaySubscriptionState state, CancellationToken cancellationToken)
    {
        try
        {
            return await unitOfWork.ExecuteInTransactionAsync(async ct =>
            {
                await unitOfWork.AcquireUserRowLockAsync(request.UserId, ct);
                var user = await userRepository.FindOneTrackedAsync(u => u.Id == request.UserId, cancellationToken: ct);
                if (user is null)
                    return Result.Failure<PlayVerifyResponse>(ErrorMessages.UserNotFound);
                await userRepository.ReloadAsync(user, ct);
                var consumedCouponId = referralCouponConsumer.ConsumeOnNewPurchase(user, state, request.PurchaseToken);
                user.SetPlaySubscription(request.PurchaseToken, state.ExpiresAt, state.Interval, state.IsInGracePeriod);
                if (!string.IsNullOrEmpty(consumedCouponId))
                    await couponCancellationRepository.AddAsync(PendingCouponCancellation.Create(user.Id, consumedCouponId), ct);
                await unitOfWork.SaveChangesAsync(ct);
                return BuildResponse(user);
            }, cancellationToken);
        }
        catch (DbUpdateException)
        {
            if (await userRepository.AnyIgnoringFiltersAsync(
                u => u.PlayPurchaseToken == request.PurchaseToken && u.Id != request.UserId, cancellationToken))
            {
                LogAccountMismatch(logger, request.UserId);
                return Result.Failure<PlayVerifyResponse>(
                    ErrorMessages.PlayPurchaseAccountMismatch);
            }
            throw;
        }
    }

    private static Result<PlayVerifyResponse> BuildResponse(User user) =>
        Result.Success(new PlayVerifyResponse(
            user.HasProAccess,
            user.SubscriptionSource.ToApiValue(),
            user.SubscriptionInterval?.ToString().ToLowerInvariant(),
            user.PlanExpiresAt));

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "Play purchase verify failed for user {UserId}")]
    private static partial void LogVerifyError(ILogger logger, Exception ex, Guid userId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Play purchase not active for user {UserId}")]
    private static partial void LogPurchaseNotActive(ILogger logger, Guid userId);

    [LoggerMessage(EventId = 4, Level = LogLevel.Error, Message = "Failed to acknowledge Play purchase for user {UserId}")]
    private static partial void LogAcknowledgeError(ILogger logger, Exception ex, Guid userId);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "Play purchase verified for user {UserId}, expires {Expires}")]
    private static partial void LogPlayPurchaseVerified(ILogger logger, Guid userId, DateTime expires);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Play purchase account mismatch for user {UserId}")]
    private static partial void LogAccountMismatch(ILogger logger, Guid userId);
}
