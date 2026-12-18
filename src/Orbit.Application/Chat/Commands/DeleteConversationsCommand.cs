using FluentValidation;
using MediatR;
using Orbit.Application.Common;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Commands;

public sealed record DeleteConversationsCommand(Guid UserId, IReadOnlyList<Guid> ConversationIds)
    : IRequest<Result<DeleteConversationsResult>>;

public sealed record DeleteConversationsResult(IReadOnlyList<DeleteConversationItemResult> Results);

public sealed record DeleteConversationItemResult(int Index, Guid ConversationId, string Status, string? Error = null)
{
    public const string Success = "success";
    public const string NotFound = "not_found";
}

public sealed class DeleteConversationsCommandValidator : AbstractValidator<DeleteConversationsCommand>
{
    public DeleteConversationsCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.ConversationIds)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.BulkConversationIdsRequired)
            .Must(ids => ids.Count <= AppConstants.MaxBulkOperationSize)
            .WithCopy(ValidationErrorCodes.BulkDeleteConversationLimit);
        RuleForEach(x => x.ConversationIds).NotEmpty();
    }
}

public sealed class DeleteConversationsCommandHandler(IConversationTurnRecorder store)
    : IRequestHandler<DeleteConversationsCommand, Result<DeleteConversationsResult>>
{
    public async Task<Result<DeleteConversationsResult>> Handle(DeleteConversationsCommand request, CancellationToken cancellationToken)
    {
        var deleted = (await store.DeleteManyAsync(request.UserId, request.ConversationIds, cancellationToken)).ToHashSet();
        return Result.Success(new DeleteConversationsResult(request.ConversationIds.Select((id, index) => deleted.Contains(id)
            ? new DeleteConversationItemResult(index, id, DeleteConversationItemResult.Success)
            : new DeleteConversationItemResult(index, id, DeleteConversationItemResult.NotFound, ConversationErrors.NotFound.Message)).ToList()));
    }
}
