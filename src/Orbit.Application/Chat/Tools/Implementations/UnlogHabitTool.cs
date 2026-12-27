using System.Globalization;
using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

public sealed class UnlogHabitTool(
    IGenericRepository<Habit> habitRepository,
    IUserDateService userDateService,
    IUnitOfWork unitOfWork,
    IPayGateService payGate,
    IUserStreakService userStreakService,
    IGoalCompletionService goalCompletionService,
    IMediator mediator) : IAiTool, IArgumentCheckTool, ITransactionalAiTool, IConcurrencyRetryableTool
{
    private static readonly UnlogHabitArgumentsValidator Validator = new();

    public string Name => "unlog_habit";
    public string Description => "Undo the completion of a habit, or of many habits in one call with items. This call alone undoes it; send no update beside it. Completed General tasks use their latest completion; other schedules use the specified date or today. Fails if no completion exists. Use log_habit to mark it again.";

    public object GetParameterSchema()
    {
        var habitId = new { type = JsonSchemaTypes.String, description = "ID of the habit whose completion to undo" };
        var date = new
        {
            type = JsonSchemaTypes.String,
            description = "ISO date (YYYY-MM-DD). Defaults to today for dated schedules; ignored for completed General tasks."
        };
        return new
        {
            type = JsonSchemaTypes.Object,
            properties = new
            {
                habit_id = habitId,
                date,
                items = HabitItemsArgument.Schema(new Dictionary<string, object> { ["habit_id"] = habitId, ["date"] = date }, "habit_id")
            },
            required = Array.Empty<string>()
        };
    }

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, checkOnly: false, ct);

    public Task<Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, checkOnly: true, ct));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, bool checkOnly, CancellationToken ct)
    {
        if (HabitItemsArgument.Has(args))
            return await ExecuteItemsAsync(args, userId, checkOnly, ct);

        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("habit_id", out var idElement) || idElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(idElement.GetString(), out var habitId))
            return HabitToolHelpers.InvalidHabitIdResult();

        var today = await userDateService.GetUserTodayAsync(userId, ct);
        var targetDate = today;
        if (args.TryGetProperty("date", out var dateElement)
            && (dateElement.ValueKind != JsonValueKind.String
                || !DateOnly.TryParseExact(dateElement.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out targetDate)))
            return new ToolResult(false, Error: "Invalid date format. Use YYYY-MM-DD.");

        var validation = await Validator.ValidateAsync(new UnlogHabitArguments(userId, habitId), ct);
        if (!validation.IsValid)
            return new ToolResult(false, Error: validation.ToString());

        if (checkOnly)
        {
            var prepared = await LoadAsync(habitId, userId, targetDate, ct);
            return prepared.IsSuccess ? new ToolResult(true) : ToolResult.FromFailure(prepared);
        }

        var result = await HabitCeilingLock.ExecuteEntryAsync<Habit, ToolResult>(
            unitOfWork, userId, payGate,
            async token =>
            {
                var loaded = await LoadAsync(habitId, userId, targetDate, token);
                if (loaded is { IsSuccess: true, Value.IsCompleted: true })
                    await HabitHierarchy.LeaveParentsOfTheOtherKindAsync([loaded.Value], userId, habitRepository, token);
                return loaded;
            },
            HabitLiveRootEntry.FromUnlog,
            async (habit, token) =>
            {
                var completion = HabitCompletionLogResolver.Resolve(habit, targetDate);
                if (completion is null)
                    return Result.Failure<ToolResult>(DomainErrors.LogNotFoundForDate);
                var unlogged = habit.Unlog(completion.Date, completion.Id);
                if (unlogged.IsFailure)
                    return unlogged.PropagateError<ToolResult>();

                var parentUnlog = await BadHabitParentSlipService.RemoveIfIncompleteAsync(habit, completion.Date, habitRepository, token);
                if (parentUnlog.IsFailure)
                    return parentUnlog.PropagateError<ToolResult>();
                await unitOfWork.SaveChangesAsync(token);
                await goalCompletionService.SyncDerivedGoalsAsync(userId, habit.Goals.Select(goal => goal.Id).ToList(),
                    today, cancellationToken: token);
                await userStreakService.RecalculateAsync(userId, awardFreezeIfEligible: false, cancellationToken: token);
                await unitOfWork.SaveChangesAsync(token);
                return Result.Success(new ToolResult(true, EntityId: habit.Id.ToString(), EntityName: habit.Title));
            }, ct);
        return result.IsSuccess ? result.Value : ToolResult.FromFailure(result);
    }

    private async Task<ToolResult> ExecuteItemsAsync(JsonElement args, Guid userId, bool checkOnly, CancellationToken ct)
    {
        var (items, error) = HabitItemsArgument.Read(args, "habit_id", "date");
        if (items is null)
            return new ToolResult(false, Error: error);

        var targets = new List<BulkUnlogItem>();
        foreach (var item in items)
        {
            var (date, dateError) = HabitItemsArgument.OptionalDate(item.Element, "date");
            if (dateError is not null)
                return new ToolResult(false, Error: dateError);
            targets.Add(new BulkUnlogItem(item.HabitId, date));
        }

        var command = new BulkUnlogHabitsCommand(userId, targets);
        return checkOnly
            ? await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct)
            : await BulkItemsToolResult.ExecuteAsync<BulkUnlogHabitsCommand, BulkUnlogResult>(
                mediator, command, result => result.Results, "Unlogged", ct);
    }

    private async Task<Result<Habit>> LoadAsync(Guid habitId, Guid userId, DateOnly date, CancellationToken ct)
    {
        var habit = await habitRepository.FindOneTrackedAsync(habit => habit.Id == habitId,
            query => query.Include(habit => habit.Logs.Where(log => log.Date == date))
                .Include(habit => habit.Goals)
                .AsSplitQuery(), ct);
        if (habit is null)
            return Result.Failure<Habit>($"Habit {habitId} not found.");
        if (habit.UserId != userId)
            return Result.Failure<Habit>(ErrorMessages.HabitNotOwned);
        if (habit is { Schedule: HabitSchedule.General, IsCompleted: true })
        {
            habit = await habitRepository.FindOneTrackedAsync(habit => habit.Id == habitId,
                query => query.Include(habit => habit.Logs).Include(habit => habit.Goals).AsSplitQuery(), ct);
            if (habit is null)
                return Result.Failure<Habit>($"Habit {habitId} not found.");
        }
        if (HabitCompletionLogResolver.Resolve(habit, date) is null)
            return Result.Failure<Habit>(DomainErrors.LogNotFoundForDate);
        return Result.Success(habit);
    }
}
