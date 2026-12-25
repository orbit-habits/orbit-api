using Microsoft.Extensions.Logging;
using static Orbit.Application.Chat.ProactiveOfferActionKinds;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Application.Chat.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private async Task<ProcessUserChatCommand> LoadOfferDismissalsAsync(ProcessUserChatCommand request, CancellationToken ct)
    {
        if (!ProactiveProposal.Enabled(request.ClientContext) || offerStore is null) return request;
        var client = request.ClientContext!;
        var conversation = client.ConversationId!.Value;
        if (client.DismissedOfferKeys is { Count: > 0 } keys)
            await offerStore.DismissAsync(request.UserId, conversation, keys, ct);
        var dismissed = await offerStore.DismissedAsync(request.UserId, conversation, ct);
        return request with { ClientContext = client with { DismissedOfferKeys = dismissed.ToArray() } };
    }

    private async Task<Result<ProcessUserChatCommand>> PrepareSelectedOfferAsync(ProcessUserChatCommand request, CancellationToken ct)
    {
        if (request.ClientContext?.SelectedOfferKey is not { } key) return Result.Success(request);
        if (!ProactiveProposal.Enabled(request.ClientContext) || offerStore is null)
            return Result.Failure<ProcessUserChatCommand>("offers_not_supported");
        var conversation = request.ClientContext.ConversationId!.Value;
        var selected = await offerStore.FindIssuedAsync(request.UserId, conversation, key, ct);
        var today = await execution.UserDateService.GetUserTodayAsync(request.UserId, ct);
        if (selected is null || selected.LocalDate != today
            || selected.Action.Kind is not (PreparePreview or ContinueChat) || selected.Action.Prompt is null
            || !await OfferSourceCurrentAsync(request, selected, ct)
            || (await offerStore.DismissedAsync(request.UserId, conversation, ct)).Contains(key))
            return Result.Failure<ProcessUserChatCommand>("stale_offer");
        await offerStore.DismissAsync(request.UserId, conversation, [key], ct);
        return Result.Success(request with { Message = selected.Action.Prompt });
    }

    private async Task<bool> OfferSourceCurrentAsync(ProcessUserChatCommand request, AiOfferFact selected, CancellationToken ct)
    {
        if (selected.SourceKind == ParentResolutionOffer.SourceKind)
            return await new ParentResolutionOfferService(data.HabitRepository, data.UserRepository, execution.UserDateService,
                execution.ScheduleLogReader, offerStore!, NullLogger<ParentResolutionOfferService>.Instance)
                .IsCurrentAsync(request.UserId, selected, ct);
        if (selected.PendingOperationId is { } pendingId)
        {
            var pending = await execution.PendingOperationStore.GetExecutionAsync(request.UserId, pendingId, ct);
            if (pending is null || pending.RequiresReproposal || !await execution.PendingOperationStore.IsAwaitingConfirmationAsync(request.UserId, pendingId, ct)) return false;
            var previewer = execution.PendingOperationPreviewer ?? new PendingOperationChangePreviewer(data.HabitRepository,
                data.GoalRepository, data.TagRepository, execution.UserDateService, ai.ToolRegistry);
            var current = await previewer.PreviewAsync(request.UserId, pending.OperationId, pending.Arguments, ct, request.ClientContext);
            return current.IsSuccess && current.Value?.PreviewFingerprint == selected.Revision;
        }
        if (selected.Source is not { } source) return false;
        var fresh = await execution.Mediator.Send(new RefreshReadBlockQuery(request.UserId, source.RefreshToken,
            request.ClientContext, AuthMethod: request.AuthMethod, GrantedScopes: request.GrantedScopes,
            ReadOnlyCredential: request.IsReadOnlyCredential, GamificationOnly: selected.SourceKind == "gamification",
            HabitMonthOnly: selected.SourceKind == "habitMonth"), ct);
        return fresh.IsSuccess && fresh.Value.Read.Revision == selected.Revision;
    }
}
