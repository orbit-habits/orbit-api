using Microsoft.Extensions.DependencyInjection;
using System.Linq.Expressions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Calendar.Commands;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.Common;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Notifications.Commands;
using Orbit.Application.Profile.Commands;
using Orbit.Application.Subscriptions.Commands;
using Orbit.Application.Support.Commands;
using Orbit.Application.Tags.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools;

/// <summary>
/// Checks the command produced by a chat tool's ordinary parser without dispatching that command.
/// Command validators remain the source of parameter limits; entity reads check ownership and
/// domain guards before an edited approval preview can be stored.
/// </summary>
public sealed record CheckChatCommandQuery(object Command) : IRequest<Result>;

public sealed class CheckChatCommandQueryHandler(IServiceProvider services) : IRequestHandler<CheckChatCommandQuery, Result>
{
    public async Task<Result> Handle(CheckChatCommandQuery request, CancellationToken ct)
    {
        var command = request.Command;
        var validatorType = typeof(IValidator<>).MakeGenericType(command.GetType());
        foreach (var validator in services.GetServices(validatorType).OfType<IValidator>())
        {
            var validation = await validator.ValidateAsync(new ValidationContext<object>(command), ct);
            if (!validation.IsValid)
                return Result.Failure(validation.ToString(), validation.Errors[0].ErrorCode);
        }

        return await CheckHabitAsync(command, ct)
            ?? await CheckGoalAsync(command, ct)
            ?? await CheckTagAsync(command, ct)
            ?? await CheckProfileAsync(command, ct)
            ?? await CheckNotificationAsync(command, ct)
            ?? await CheckOtherAsync(command, ct)
            ?? Result.Failure("Unsupported argument check.");
    }

    private IGenericRepository<T> Repository<T>() where T : Entity =>
        services.GetRequiredService<IGenericRepository<T>>();

    private async Task<Result> AllSuggestionsOwnedAsync(DismissCalendarSuggestionsCommand command, CancellationToken ct)
    {
        var ids = command.SuggestionIds.Distinct().ToList();
        var owned = await Repository<GoogleCalendarSyncSuggestion>().FindAsync(s => s.UserId == command.UserId && ids.Contains(s.Id), ct);
        return owned.Count == ids.Count ? Result.Success() : Result.Failure("Referenced record not found.");
    }

    private async Task<Result> ExistsAsync<T>(Expression<Func<T, bool>> predicate, CancellationToken ct) where T : Entity =>
        await Repository<T>().AnyAsync(predicate, ct) ? Result.Success() : Result.Failure("Referenced record not found.");

    private async Task<Result?> CheckHabitAsync(object command, CancellationToken ct) => command switch
    {
        HabitCreationCapacityRequest capacity => await CheckHabitCreationCapacityAsync(capacity, ct),
        HabitsUnderNewParentRequest moved => await CheckNewParentAsync(moved, ct),
        CreateSubHabitCommand create => await CheckSubHabitAsync(create, ct),
        AppendChecklistItemCommand append => await AppendChecklistItemCommandHandler.CheckAsync(append, Repository<Habit>(), ct),
        UpdateChecklistCommand update => await ExistsAsync<Habit>(h => h.Id == update.HabitId && h.UserId == update.UserId, ct),
        DeleteHabitCommand delete => await ExistsAsync<Habit>(h => h.Id == delete.HabitId && h.UserId == delete.UserId, ct),
        DuplicateHabitCommand duplicate => await CheckDuplicateAsync(duplicate, ct),
        MoveHabitParentCommand move => await MoveHabitParentCommandHandler.CheckArgumentsAsync(move,
            Repository<Habit>(), services.GetRequiredService<IAppConfigService>(), ct),
        BulkMoveHabitParentCommand move => await CheckBulkMoveAsync(move, ct),
        LinkGoalsToHabitCommand link => await CheckGoalLinksAsync(link, ct),
        ReorderHabitsCommand reorder => await CheckHabitIdsAsync(reorder.UserId, reorder.Positions.Select(p => p.HabitId).ToList(), ct),
        LogHabitCommand log => await CheckLogAsync(log, ct),
        SkipHabitCommand skip => await SkipHabitCommandHandler.CheckArgumentsAsync(skip,
            Repository<Habit>(), Repository<HabitLog>(), services.GetRequiredService<IUserDateService>(), ct),
        UndoSkipHabitCommand undo => await UndoSkipHabitCommandHandler.CheckArgumentsAsync(undo,
            new SkipHabitRepositories(Repository<Habit>(), Repository<HabitLog>(), Repository<HabitSkipUndo>(), Repository<Notification>()), ct),
        BulkCreateHabitsCommand create => await CheckBulkCreateAsync(create, ct),
        BulkUpdateHabitsCommand update => await CheckBulkUpdateAsync(update, ct),
        BulkLogHabitsCommand log => await CheckBulkLogsAsync(log, ct),
        BulkSkipHabitsCommand skip => await CheckBulkSkipsAsync(skip, ct),
        BulkUnlogHabitsCommand unlog => await CheckAnyHabitIdAsync(unlog.UserId, unlog.Items.Select(item => item.HabitId).ToList(), ct),
        BulkUndoSkipHabitsCommand undo => await CheckAnyHabitIdAsync(undo.UserId, undo.Items.Select(item => item.HabitId).ToList(), ct),
        BulkDuplicateHabitsCommand duplicate => await CheckAnyHabitIdAsync(duplicate.UserId, duplicate.Items.Select(item => item.HabitId).ToList(), ct),
        BulkUpdateChecklistCommand checklist => await CheckAnyHabitIdAsync(checklist.UserId, checklist.Items.Select(item => item.HabitId).ToList(), ct),
        BulkLinkGoalsToHabitsCommand links => await CheckAnyHabitIdAsync(links.UserId, links.Items.Select(item => item.HabitId).ToList(), ct),
        BulkDeleteHabitsCommand delete => await CheckHabitIdsAsync(delete.UserId, delete.HabitIds, ct),
        BulkRestoreHabitsCommand restore => await CheckDeletedHabitIdsAsync(restore.UserId, restore.HabitIds, ct),
        _ => null
    };

    private async Task<Result> CheckHabitCreationCapacityAsync(HabitCreationCapacityRequest request, CancellationToken ct)
    {
        var result = await services.GetRequiredService<IPayGateService>().CanCreateHabits(request.UserId, request.RootCount, ct);
        if (result.ErrorCode != ErrorCodes.HabitLimitReached)
            return result;
        var user = await Repository<User>().GetByIdAsync(request.UserId, ct);
        return ErrorCopy.TryResolve(result.ErrorCode, LocaleHelper.IsPortuguese(user?.Language), result.ErrorArgs, out var message)
            ? Result.Failure(message, result.ErrorCode, result.ErrorArgs) : result;
    }

    /// <summary>The rule of a move, for a parent that the same approval creates: an item with no date holds only items with no date.</summary>
    private async Task<Result> CheckNewParentAsync(HabitsUnderNewParentRequest request, CancellationToken ct)
    {
        var ids = request.Habits.Select(item => item.HabitId).ToHashSet();
        var habits = (await Repository<Habit>().FindAsync(habit => habit.UserId == request.UserId && ids.Contains(habit.Id), ct)).ToDictionary(habit => habit.Id);
        if (ids.Any(id => !habits.ContainsKey(id))) return Result.Failure(ErrorMessages.HabitNotFound);
        return request.Habits.Any(item => (item.IsGeneral ?? habits[item.HabitId].Schedule == HabitSchedule.General) != item.ParentIsGeneral)
            ? Result.Failure(ErrorMessages.GeneralMismatchWithParent) : Result.Success();
    }

    private async Task<Result> CheckDuplicateAsync(DuplicateHabitCommand command, CancellationToken ct)
    {
        var found = await Repository<Habit>().FindAsync(h => h.Id == command.HabitId && h.UserId == command.UserId, ct);
        if (found.Count == 0)
            return Result.Failure(ErrorMessages.HabitNotFound);
        var today = await services.GetRequiredService<IUserDateService>().GetUserTodayAsync(command.UserId, ct);
        return DuplicateHabitCommandHandler.HasEnded(found[0], today) ? Result.Failure(ErrorMessages.HabitEnded) : Result.Success();
    }

    private async Task<Result> CheckBulkMoveAsync(BulkMoveHabitParentCommand command, CancellationToken ct)
    {
        var targets = command.Targets ?? [.. command.HabitIds.Select(id => new BulkMoveHabitParentTarget(id, command.ParentId))];
        var habits = await CheckAnyHabitIdAsync(command.UserId, [.. targets.Select(target => target.HabitId)], ct);
        return habits.IsFailure || targets.Any(target => target.ParentId is null)
            ? habits
            : await CheckAnyHabitIdAsync(command.UserId, [.. targets.Select(target => target.ParentId!.Value)], ct);
    }

    private async Task<Result> CheckApiKeyIdsAsync(BulkRevokeApiKeysCommand command, CancellationToken ct) =>
        OwnershipValidation.AllResolved(command.KeyIds,
            await Repository<ApiKey>().FindAsync(k => k.UserId == command.UserId && command.KeyIds.Contains(k.Id), ct),
            k => k.Id, ErrorMessages.ApiKeyNotFound);

    private async Task<Result> CheckHabitIdsAsync(Guid userId, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var habits = await Repository<Habit>().FindAsync(h => h.UserId == userId && ids.Contains(h.Id), ct);
        return OwnershipValidation.AllResolved(ids, habits, h => h.Id, ErrorMessages.HabitNotFound);
    }

    /// <summary>
    /// The check of a command that gives each item its own result. An unknown habit fails only its item, so the check
    /// refuses the call only when no habit of it exists.
    /// </summary>
    private async Task<Result> CheckAnyHabitIdAsync(Guid userId, IReadOnlyList<Guid> ids, CancellationToken ct) =>
        await Repository<Habit>().AnyAsync(h => h.UserId == userId && ids.Contains(h.Id), ct)
            ? Result.Success() : Result.Failure(ErrorMessages.HabitNotFound);

    private async Task<Result> CheckDeletedHabitIdsAsync(Guid userId, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var habits = await Repository<Habit>().FindIgnoringFiltersAsync(
            h => h.UserId == userId && h.IsDeleted && ids.Contains(h.Id), cancellationToken: ct);
        return OwnershipValidation.AllResolved(ids, habits, h => h.Id, ErrorMessages.HabitNotFound);
    }

    private async Task<Result> CheckGoalLinksAsync(LinkGoalsToHabitCommand command, CancellationToken ct)
    {
        var habit = await ExistsAsync<Habit>(h => h.Id == command.HabitId && h.UserId == command.UserId, ct);
        if (habit.IsFailure)
            return habit;
        var goals = await Repository<Goal>().FindAsync(g => g.UserId == command.UserId && command.GoalIds.Contains(g.Id), ct);
        return OwnershipValidation.AllResolved(command.GoalIds, goals, g => g.Id, ErrorMessages.GoalNotFound);
    }

    private async Task<Result?> CheckGoalAsync(object command, CancellationToken ct) => command switch
    {
        CreateGoalCommand create => await CheckGoalCreationAsync(create, ct),
        DeleteGoalCommand delete => await ExistsAsync<Goal>(g => g.Id == delete.GoalId && g.UserId == delete.UserId && !g.IsDeleted, ct),
        LinkHabitsToGoalCommand link => (await ExistsAsync<Goal>(g => g.Id == link.GoalId && g.UserId == link.UserId, ct)) is { IsFailure: true } failure
            ? failure : await CheckHabitIdsAsync(link.UserId, link.HabitIds, ct),
        ReorderGoalsCommand reorder => await CheckGoalPositionsAsync(reorder, ct),
        BulkCreateGoalsCommand create => await CheckBulkGoalCreationAsync(create, ct),
        BulkUpdateGoalsCommand update => await BulkUpdateGoalsCommandHandler.CheckArgumentsAsync(update,
            Repository<Goal>(), services.GetRequiredService<IUserDateService>(), ct),
        BulkDeleteGoalsCommand delete => await CheckBulkGoalDeleteAsync(delete, ct),
        _ => null
    };

    private async Task<Result> CheckBulkGoalDeleteAsync(BulkDeleteGoalsCommand command, CancellationToken ct)
    {
        var ids = command.GoalIds.Distinct().ToList();
        var goals = await Repository<Goal>().FindAsync(g => g.UserId == command.UserId && !g.IsDeleted && ids.Contains(g.Id), ct);
        return OwnershipValidation.AllResolved(ids, goals, g => g.Id, ErrorMessages.GoalNotFound);
    }

    private async Task<Result> CheckBulkGoalCreationAsync(BulkCreateGoalsCommand command, CancellationToken ct)
    {
        foreach (var item in command.Items)
        {
            var result = await CheckGoalCreationAsync(new CreateGoalCommand(command.UserId, item.Title, item.Description,
                item.TargetValue, item.Unit, item.Deadline, Type: item.Type, HabitIds: item.HabitIds), ct);
            if (result.IsFailure)
                return result;
        }

        return Result.Success();
    }

    private async Task<Result> CheckGoalCreationAsync(CreateGoalCommand command, CancellationToken ct)
    {
        var result = Goal.Create(new Goal.CreateGoalParams(command.UserId, command.Title, command.TargetValue,
            command.Unit, command.Description, command.Deadline, Type: command.Type));
        if (result.IsFailure) return result;
        var today = await services.GetRequiredService<IUserDateService>().GetUserTodayAsync(command.UserId, ct);
        if (command.Deadline < today) return Result.Failure(ErrorMessages.DeadlineInPast);
        return command.HabitIds is { Count: > 0 } ids ? await CheckHabitIdsAsync(command.UserId, ids, ct) : Result.Success();
    }

    private async Task<Result> CheckGoalPositionsAsync(ReorderGoalsCommand command, CancellationToken ct)
    {
        if (command.Positions.Any(p => p.Position < 0)
            || command.Positions.Select(p => p.GoalId).Distinct().Count() != command.Positions.Count)
            return Result.Failure("Invalid goal positions.");
        var ids = command.Positions.Select(p => p.GoalId).ToList();
        var goals = await Repository<Goal>().FindAsync(g => g.UserId == command.UserId && ids.Contains(g.Id), ct);
        return OwnershipValidation.AllResolved(ids, goals, g => g.Id, ErrorMessages.GoalNotFound);
    }

    private async Task<Result?> CheckTagAsync(object command, CancellationToken ct) => command switch
    {
        CreateTagCommand create => await CheckTagNameAsync(create.UserId, null, create.Name, create.Color, ct),
        UpdateTagCommand update => (await ExistsAsync<Tag>(t => t.Id == update.TagId && t.UserId == update.UserId, ct)) is { IsFailure: true } failure
            ? failure : await CheckTagNameAsync(update.UserId, update.TagId, update.Name, update.Color, ct),
        DeleteTagCommand delete => await ExistsAsync<Tag>(t => t.Id == delete.TagId && t.UserId == delete.UserId, ct),
        BulkCreateTagsCommand create => CheckBulkTagRules(create.Items.Select(i => (i.Name, i.Color))),
        BulkUpdateTagsCommand update => await CheckBulkTagUpdateAsync(update, ct),
        BulkDeleteTagsCommand delete => await CheckTagIdsAsync(delete.UserId, delete.TagIds, deleted: false, ct),
        BulkRestoreTagsCommand restore => await CheckTagIdsAsync(restore.UserId, restore.TagIds, deleted: true, ct),
        CreateChecklistTemplateCommand create => ChecklistTemplate.Create(create.UserId, create.Name, create.Items),
        UpdateChecklistTemplateCommand update => await CheckTemplateUpdateAsync(update, ct),
        DeleteChecklistTemplateCommand delete => await ExistsAsync<ChecklistTemplate>(t => t.Id == delete.TemplateId && t.UserId == delete.UserId, ct),
        BulkCreateChecklistTemplatesCommand create => create.Templates
            .Select(item => (Result)ChecklistTemplate.Create(create.UserId, item.Name ?? "", item.Items ?? []))
            .FirstOrDefault(result => result.IsFailure) ?? Result.Success(),
        BulkUpdateChecklistTemplatesCommand update => await CheckBulkTemplateUpdateAsync(update, ct),
        BulkDeleteChecklistTemplatesCommand delete => await CheckTemplatesBulkAsync(delete.UserId, delete.TemplateIds, ct),
        _ => null
    };

    /// <summary>The first failure of the rules that the bulk handler applies to each item.</summary>
    private async Task<Result> CheckBulkTemplateUpdateAsync(BulkUpdateChecklistTemplatesCommand command, CancellationToken ct)
    {
        var ids = command.Templates.Select(t => t.TemplateId).ToHashSet();
        var owned = (await Repository<ChecklistTemplate>().FindAsync(t => ids.Contains(t.Id) && t.UserId == command.UserId, ct))
            .ToDictionary(t => t.Id);
        foreach (var item in command.Templates)
        {
            if (!owned.TryGetValue(item.TemplateId, out var template))
                return Result.Failure(ErrorMessages.TemplateNotFound);
            if (item.Name is null && item.Items is null)
                return Result.Failure("Provide a template name, items, or both.");
            var check = ChecklistTemplate.Create(command.UserId, item.Name ?? template.Name, item.Items ?? template.Items);
            if (check.IsFailure)
                return check;
        }
        return Result.Success();
    }

    private async Task<Result> CheckTemplatesBulkAsync(Guid userId, IEnumerable<Guid> templateIds, CancellationToken ct)
    {
        var ids = templateIds.ToHashSet();
        var owned = await Repository<ChecklistTemplate>().FindAsync(t => ids.Contains(t.Id) && t.UserId == userId, ct);
        return owned.Count == ids.Count ? Result.Success() : Result.Failure(ErrorMessages.TemplateNotFound);
    }

    private async Task<Result> CheckTemplateUpdateAsync(UpdateChecklistTemplateCommand command, CancellationToken ct)
    {
        var templates = await Repository<ChecklistTemplate>().FindAsync(
            t => t.Id == command.TemplateId && t.UserId == command.UserId, ct);
        var template = templates.FirstOrDefault();
        return template is null ? Result.Failure(ErrorMessages.TemplateNotFound)
            : ChecklistTemplate.Create(command.UserId, command.Name ?? template.Name, command.Items ?? template.Items);
    }

    private static Result CheckBulkTagRules(IEnumerable<(string Name, string Color)> items)
    {
        foreach (var (name, color) in items)
            if (BulkTagRules.Validate(name, color) is { } code)
                return ErrorCopy.TryResolve(code, isPtBr: false, [], out var message)
                    ? Result.Failure(message, code) : Result.Failure(code, code);
        return Result.Success();
    }

    private async Task<Result> CheckBulkTagUpdateAsync(BulkUpdateTagsCommand command, CancellationToken ct)
    {
        var owned = await CheckTagIdsAsync(command.UserId, command.Items.Select(i => i.TagId).ToList(), deleted: false, ct);
        return owned.IsFailure ? owned : CheckBulkTagRules(command.Items.Select(i => (i.Name, i.Color)));
    }

    private async Task<Result> CheckTagIdsAsync(Guid userId, IReadOnlyList<Guid> ids, bool deleted, CancellationToken ct)
    {
        var tags = await Repository<Tag>().FindIgnoringFiltersAsync(
            t => t.UserId == userId && t.IsDeleted == deleted && ids.Contains(t.Id), cancellationToken: ct);
        return OwnershipValidation.AllResolved(ids, tags, t => t.Id, ErrorMessages.TagNotFound);
    }

    private async Task<Result> CheckTagNameAsync(Guid userId, Guid? tagId, string name, string color, CancellationToken ct)
    {
        if (await Repository<Tag>().AnyAsync(t => t.UserId == userId && t.Name == name.Trim() && t.Id != tagId, ct))
            return Result.Failure(ErrorMessages.DuplicateTagName);
        return Tag.Create(userId, name, color);
    }

    private async Task<Result?> CheckProfileAsync(object command, CancellationToken ct) => command switch
    {
        SetTimezoneCommand timezone => CheckTimezone(timezone.TimeZone),
        SetNameCommand => Result.Success(),
        SetLanguageCommand => Result.Success(),
        SetWeekStartDayCommand => Result.Success(),
        SetClockFormatCommand => Result.Success(),
        SetThemePreferenceCommand theme => theme.Preference is null or "light" or "dark"
            ? Result.Success() : Result.Failure("Invalid theme preference."),
        SetAiSummaryCommand or SetProactiveAiEnabledCommand
            or CompleteOnboardingCommand or CompleteTourCommand or ResetTourCommand => Result.Success(),
        _ => await Task.FromResult<Result?>(null)
    };

    private static Result CheckTimezone(string timezone)
    {
        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(timezone);
            return Result.Success();
        }
        catch (TimeZoneNotFoundException)
        {
            return Result.Failure("Invalid timezone.");
        }
        catch (InvalidTimeZoneException)
        {
            return Result.Failure("Invalid timezone.");
        }
    }

    private async Task<Result?> CheckNotificationAsync(object command, CancellationToken ct) => command switch
    {
        MarkNotificationReadCommand mark => await ExistsAsync<Notification>(n => n.Id == mark.NotificationId && n.UserId == mark.UserId, ct),
        DeleteNotificationCommand delete => await ExistsAsync<Notification>(n => n.Id == delete.NotificationId && n.UserId == delete.UserId, ct),
        BulkMarkNotificationsReadCommand bulkMark => await CheckNotificationIdsAsync(bulkMark.UserId, bulkMark.NotificationIds, ct),
        BulkDeleteNotificationsCommand bulkDelete => await CheckNotificationIdsAsync(bulkDelete.UserId, bulkDelete.NotificationIds, ct),
        SubscribePushCommand subscribe => await CheckPushSubscriptionAsync(subscribe, ct),
        UnsubscribePushCommand => Result.Success(),
        MarkAllNotificationsReadCommand or DeleteAllNotificationsCommand or TestPushNotificationCommand => Result.Success(),
        _ => null
    };

    private async Task<Result> CheckNotificationIdsAsync(Guid userId, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var owned = await Repository<Notification>().FindAsync(n => n.UserId == userId && ids.Contains(n.Id), ct);
        return OwnershipValidation.AllResolved(ids, owned, n => n.Id, ErrorMessages.NotificationNotFound);
    }

    private async Task<Result> CheckPushSubscriptionAsync(SubscribePushCommand command, CancellationToken ct)
    {
        if (PushSubscription.ClassifyTransport(command.P256dh) != PushTransport.Fcm
            && (!Uri.TryCreate(command.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps))
            return Result.Failure(ErrorMessages.PushEndpointInvalid);
        var subscriptions = await Repository<PushSubscription>().FindAsync(s => s.Endpoint == command.Endpoint, ct);
        var existing = subscriptions.FirstOrDefault();
        if (existing is not null && existing.UserId != command.UserId && !existing.MatchesCredentials(command.P256dh, command.Auth))
            return Result.Failure(ErrorMessages.PushEndpointOwnedByOtherUser);
        return PushSubscription.Create(command.UserId, command.Endpoint, command.P256dh, command.Auth);
    }

    private async Task<Result?> CheckOtherAsync(object command, CancellationToken ct) => command switch
    {
        CreateApiKeyCommand create => ApiKey.Create(create.UserId, create.Name, create.Scopes, create.IsReadOnly, create.ExpiresAtUtc),
        RevokeApiKeyCommand revoke => await ExistsAsync<ApiKey>(k => k.Id == revoke.KeyId && k.UserId == revoke.UserId, ct),
        BulkRevokeApiKeysCommand bulkRevoke => await CheckApiKeyIdsAsync(bulkRevoke, ct),
        DismissCalendarSuggestionCommand dismiss => await ExistsAsync<GoogleCalendarSyncSuggestion>(s => s.Id == dismiss.SuggestionId && s.UserId == dismiss.UserId, ct),
        DismissCalendarSuggestionsCommand dismissMany => await AllSuggestionsOwnedAsync(dismissMany, ct),
        ConfirmAccountDeletionCommand confirm => await CheckDeletionCodeAsync(confirm, ct),
        CreateCheckoutCommand checkout => checkout.Interval is "monthly" or "yearly" ? Result.Success() : Result.Failure("Invalid interval."),
        CreatePortalSessionCommand or SendSupportCommand or ResetAccountCommand or RequestAccountDeletionCommand
            or SetCalendarAutoSyncCommand or SetSelectedCalendarsCommand or RunCalendarAutoSyncCommand or DismissCalendarImportCommand => Result.Success(),
        _ => null
    };

    private async Task<Result> CheckDeletionCodeAsync(ConfirmAccountDeletionCommand command, CancellationToken ct)
    {
        var user = await Repository<User>().GetByIdAsync(command.UserId, ct);
        return user is null ? Result.Failure(ErrorMessages.UserNotFound)
            : await services.GetRequiredService<Orbit.Application.Auth.Services.EmailChallengeService>()
                .CheckConfirmationAsync(Orbit.Application.Auth.Services.EmailChallengeOperation.AccountDeletion, user.Email, command.Code, ct);
    }

    private Task<Result> CheckSubHabitAsync(CreateSubHabitCommand command, CancellationToken ct) =>
        CreateSubHabitCommandHandler.CheckArgumentsAsync(command, Repository<Habit>(),
            services.GetRequiredService<IUserDateService>(), services.GetRequiredService<IAppConfigService>(), ct);

    private Task<Result> CheckLogAsync(LogHabitCommand command, CancellationToken ct) =>
        LogHabitCommandHandler.CheckArgumentsAsync(command, Repository<Habit>(), Repository<HabitLog>(),
            services.GetRequiredService<IUserDateService>(), ct);

    private Task<Result> CheckBulkCreateAsync(BulkCreateHabitsCommand command, CancellationToken ct) =>
        BulkCreateHabitsCommandHandler.CheckArgumentsAsync(command, services.GetRequiredService<BulkCreateHabitsRepositories>(),
            services.GetRequiredService<IUserDateService>(), services.GetRequiredService<IAppConfigService>(), ct);

    private Task<Result> CheckBulkUpdateAsync(BulkUpdateHabitsCommand command, CancellationToken ct) =>
        BulkUpdateHabitsCommandHandler.CheckArgumentsAsync(command, Repository<Habit>(), services.GetRequiredService<IUserDateService>(),
            new BulkUpdateLinkPorts(Repository<Tag>(), Repository<Goal>(), services.GetRequiredService<IAppConfigService>()), ct);

    private Task<Result> CheckBulkLogsAsync(BulkLogHabitsCommand command, CancellationToken ct) =>
        LogHabitCommandHandler.CheckBatchArgumentsAsync(command, Repository<Habit>(), Repository<HabitLog>(),
            services.GetRequiredService<IUserDateService>(), ct);

    private Task<Result> CheckBulkSkipsAsync(BulkSkipHabitsCommand command, CancellationToken ct) =>
        BulkSkipHabitsCommandHandler.CheckArgumentsAsync(command, Repository<Habit>(), Repository<HabitLog>(),
            services.GetRequiredService<IUserDateService>(), ct);
}
