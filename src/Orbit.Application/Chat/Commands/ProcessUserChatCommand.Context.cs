using Microsoft.Extensions.Logging;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    private async Task<Result<ChatContext>> LoadChatContextAsync(ProcessUserChatCommand request, CancellationToken cancellationToken)
    {
        using var phase = ChatTurnTimer.Measure(ChatPhase.ContextLoad);
        LogFetchingContext(logger);
        var userToday = await execution.UserDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var user = ChatTurnReadScope.For(request.UserId)?.User ?? await data.UserRepository.GetByIdAsync(request.UserId, cancellationToken);
        var tags = await data.TagRepository.FindAsync(tag => tag.UserId == request.UserId, cancellationToken);
        var flags = await ResolveTurnFeatureFlagsAsync(request.UserId, cancellationToken);
        return Result.Success(new ChatContext(user, ChatLocale.Resolve(request.ClientContext, user?.Language),
            tags.OrderBy(tag => tag.Id).ToArray(), flags, userToday));
    }

    internal sealed record ChatContext(User? User, string? Language, IReadOnlyList<Tag> UserTags,
        IReadOnlyList<string> EnabledFeatureFlags, DateOnly UserToday);
}
