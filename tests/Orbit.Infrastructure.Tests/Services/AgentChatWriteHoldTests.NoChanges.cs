using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public partial class AgentChatWriteHoldTests
{
    [Theory]
    [InlineData("bulk_update_habit_emojis", """{"filter":{"has_emoji":false}}""")]
    [InlineData("bulk_update_habits", """{"filter":{"is_bad_habit":true},"updates":{"description":"New"}}""")]
    [InlineData("bulk_reschedule_habits", """{"filter":{"is_bad_habit":true},"due_date":"2026-10-25"}""")]
    [InlineData("bulk_log_habits", """{"filter":{"is_bad_habit":true}}""")]
    [InlineData("bulk_log_habits", """{"filter":{"is_bad_habit":true},"dates":["2026-10-24"]}""")]
    [InlineData("bulk_skip_habits", """{"filter":{"is_bad_habit":true}}""")]
    [InlineData("bulk_delete_habits", """{"filter":{"is_bad_habit":true}}""")]
    [InlineData("bulk_update_habit_emojis", """{"filter":{"all":true},"emoji":"📚"}""")]
    [InlineData("bulk_update_habit_emojis", """{"filter":{"all":true},"replace_existing":true}""")]
    public async Task ExecuteAsync_ZeroBulkTargets_SucceedsWithoutApprovalOrMutation(string operationId, string arguments)
    {
        var (tools, previewer, inference, work) = await NoChangesToolsAsync(operationId);
        var before = JsonSerializer.Serialize(await _dbContext.Habits.OrderBy(habit => habit.Id).ToListAsync());

        var response = await CreateExecutor(tools, previewer).ExecuteAsync(new AgentExecuteOperationRequest(
            _userId, operationId, Parse(arguments), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt));

        response.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        response.Operation.PolicyReason.Should().BeNull();
        response.Operation.PendingOperationId.Should().BeNull();
        response.PolicyDenial.Should().BeNull();
        response.PendingOperation.Should().BeNull();
        foreach (var pending in _dbContext.PendingAgentOperations)
        {
            _pendingOperationStore.IsAwaitingConfirmation(_userId, pending.Id).Should().BeFalse();
            _pendingOperationStore.Confirm(_userId, pending.Id).Should().BeNull();
        }
        JsonSerializer.Serialize(await _dbContext.Habits.OrderBy(habit => habit.Id).ToListAsync()).Should().Be(before);
        await work.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        if (!arguments.Contains("replace_existing", StringComparison.Ordinal))
            await inference.DidNotReceiveWithAnyArgs().InferAsync(default, default!, default);
    }

    [Theory]
    [InlineData("bulk_update_habit_emojis", """{"filter":{"has_emoji":false}}""")]
    [InlineData("bulk_update_habits", """{"filter":{"is_bad_habit":true},"updates":{"description":"New"}}""")]
    [InlineData("bulk_log_habits", """{"filter":{"is_bad_habit":true}}""")]
    [InlineData("bulk_log_habits", """{"filter":{"is_bad_habit":true},"dates":["2026-10-24"]}""")]
    [InlineData("bulk_skip_habits", """{"filter":{"is_bad_habit":true}}""")]
    [InlineData("bulk_delete_habits", """{"filter":{"is_bad_habit":true}}""")]
    [InlineData("bulk_update_habit_emojis", """{"filter":{"search":"Read","has_emoji":false},"emoji":"📚"}""")]
    [InlineData("bulk_update_habit_emojis", """{"filter":{"search":"Read"},"emoji":"📚"}""")]
    public Task Handle_AChangeWithNoTarget_ShowsNoCardAndTellsTheModel(string operationId, string arguments) =>
        AssertNoCardAsync(operationId, arguments);

    [Theory]
    [InlineData("""{"filter":{"search":"meditação"}}""")]
    [InlineData("""{"filter":{"search":"meditação","is_bad_habit":true}}""")]
    public Task Handle_AChangeOfAMissingName_ShowsNoCardAndTellsTheModel(string arguments) =>
        AssertNoCardAsync("bulk_delete_habits", arguments);

    private async Task AssertNoCardAsync(string operationId, string arguments)
    {
        var (tools, previewer, inference, work) = await NoChangesToolsAsync(operationId);
        var executor = CreateExecutor(tools, previewer);
        var intent = Substitute.For<IAiIntentService>();
        intent.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse
            {
                ToolCalls = [new(operationId, "change", Parse(arguments))],
                ConversationContext = new AiConversationContext()
            }));
        var output = string.Empty;
        intent.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                output = call.Arg<IReadOnlyList<AiToolOutput>>().Single().Text;
                return Result.Success(new AiResponse { TextMessage = "Nothing to change." });
            });
        var quota = Substitute.For<IPayGateService>();
        quota.TryConsumeAiMessage(_userId, work, Arg.Any<CancellationToken>()).Returns(Result.Success());
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(_userId, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<string>());
        var syncer = Substitute.For<IGoalProgressReadSyncer>();
        syncer.ComputeFreshValuesAsync(_userId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int>());
        var scopeProvider = Substitute.For<IServiceProvider>();
        scopeProvider.GetService(typeof(IAgentOperationExecutor)).Returns(executor);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(scopeProvider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 10, 24));
        var logs = Substitute.For<IHabitScheduleLogReader>();
        logs.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<HabitScheduleLogDay>());
        var handler = new ProcessUserChatCommandHandler(
            new(new GenericRepository<Habit>(_dbContext), new GenericRepository<Goal>(_dbContext),
                new GenericRepository<User>(_dbContext), new GenericRepository<Tag>(_dbContext), flags),
            new(intent, tools, _catalogService),
            new(dates, Substitute.For<IUserStreakService>(), quota, work, scopes, executor, Substitute.For<IGamificationService>(),
                Substitute.For<IMediator>(), Substitute.For<IProductAnalytics>(), logs,
                Substitute.For<IIssuedAiBlockStore>(), _pendingOperationStore),
            NullLogger<ProcessUserChatCommandHandler>.Instance, ModerationTestDouble.Clean());

        var response = await handler.Handle(new(_userId, "Change them"), default);

        response.IsSuccess.Should().BeTrue(response.Error);
        output.Should().MatchRegex("No matching habits found|nothing_to_change").And.NotContain("saved");
        response.Value.AiMessage.Should().Be("Nothing to change.");
        response.Value.PendingOperations.Should().BeEmpty();
        response.Value.PolicyDenials.Should().BeEmpty();
        response.Value.Actions.Should().BeEmpty();
        await inference.DidNotReceiveWithAnyArgs().InferAsync(default, default!, default);
    }

    private async Task<(AiToolRegistry Tools, PendingOperationChangePreviewer Previewer,
        IHabitEmojiInferenceService Inference, IUnitOfWork Work)> NoChangesToolsAsync(string operationId)
    {
        var today = new DateOnly(2026, 10, 24);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, "Read", FrequencyUnit.Day, 1, today, Emoji: "📚")).Value;
        var completed = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, "Finished", null, null, today)).Value;
        completed.Log(today);
        _dbContext.Habits.AddRange(habit, completed);
        await _dbContext.SaveChangesAsync();
        var inference = Substitute.For<IHabitEmojiInferenceService>();
        inference.InferAsync(_userId, Arg.Any<IReadOnlyList<HabitEmojiInferenceInput>>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string> { [habit.Id] = "📚" }));
        var repository = new GenericRepository<Habit>(_dbContext);
        var work = Substitute.For<IUnitOfWork>();
        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Any<CheckChatCommandQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(today);
        var replay = new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(), work);
        IAiTool tool = operationId switch
        {
            "bulk_update_habit_emojis" => new BulkUpdateHabitEmojisTool(repository, inference, work, NullLogger<BulkUpdateHabitEmojisTool>.Instance),
            "bulk_update_habits" => new BulkUpdateHabitsTool(mediator),
            "bulk_reschedule_habits" => new BulkRescheduleHabitsTool(mediator),
            "bulk_log_habits" => new BulkLogHabitsTool(mediator, repository, dates, replay),
            "bulk_skip_habits" => new BulkSkipHabitsTool(mediator, repository, dates, replay),
            "bulk_delete_habits" => new BulkDeleteHabitsTool(mediator, repository),
            _ => throw new ArgumentOutOfRangeException(nameof(operationId))
        };
        var tools = new AiToolRegistry([tool]);
        return (tools, new PendingOperationChangePreviewer(repository, new GenericRepository<Goal>(_dbContext),
            new GenericRepository<Tag>(_dbContext), dates, tools), inference, work);
    }
}
