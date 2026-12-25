using Orbit.Domain.Enums;
using System.Linq.Expressions;
using System.Text.Json;
using Orbit.Application.Chat.Models;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Fact]
    public async Task HistoricalQuery_BlockUsesActualFilteredRows()
    {
        SetupUserAndPayGate();
        var past = Today.AddDays(-7);
        var old = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Historical task", null, null, past)).Value;
        var live = CreateHabit("Live task");
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { old, live }.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());
        var tool = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        SetupAiResponse(ToolResponse(tool.Name, "historical_call", "{\"date\":\"" + past.ToString("yyyy-MM-dd") + "\",\"include_overdue\":false}"));
        AnswerAfterTools(FirstCard);
        var handler = CreateHandler(tool);
        UseProductionReadExecutor(tool);

        var result = await handler.Handle(new(UserId, "Show that past day",
            ClientContext: new AgentClientContext(SupportsHabitListCard: true, SupportsHabitListDoneStatus: true, SupportsDatedHabitListCard: true)), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.HabitList.Should().NotBeNull();
        result.Value.HabitList!.Items.Select(item => item.Title).Should().Equal(old.Title);
        result.Value.HabitList.Date.Should().Be(past);
        result.Value.HabitList.Scope.Should().Be("date");
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DatedReadNegotiation_PreservesLegacyFinalAndParts(bool parts, bool supports)
    {
        SetupUserAndPayGate();
        var past = Today.AddDays(-7);
        var old = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Historical task", null, null, past)).Value;
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { old }.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToList());
        var tool = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var handler = CreateHandler(tool);
        UseProductionReadExecutor(tool);
        SetupAiResponse(ToolResponse(tool.Name, "dated", JsonSerializer.Serialize(new { date = past.ToString("yyyy-MM-dd") })));
        AnswerAfterTools(FirstCard);

        var result = await handler.Handle(new(UserId, "Show the past day", ClientContext: new(
            SupportsHabitListCard: true, SupportsParts: parts, PartKinds: ["habitList"], SupportsDatedHabitListCard: supports)), default);

        result.IsSuccess.Should().BeTrue();
        if (supports)
        {
            var card = parts ? (HabitListCard)result.Value.Parts!.OfType<ChatBlockPart>().Single().Block : result.Value.HabitList!;
            card.Date.Should().Be(past);
            card.Scope.Should().Be("date");
            card.Items.Single().Title.Should().Be("Historical task");
            return;
        }
        result.Value.HabitList.Should().BeNull("dated interactions require their own explicit capability");
        result.Value.Parts?.OfType<ChatBlockPart>().Should().BeEmpty();
        result.Value.AiMessage.Should().Contain("Historical task").And.Contain(past.ToString("MM/dd/yyyy")).And.NotMatchRegex(@"\d{4}-\d{2}-\d{2}");
        using var final = JsonDocument.Parse(ChatStreamEvent.Final(result.Value).ToJson());
        var response = final.RootElement.GetProperty("response");
        response.GetProperty("habitList").ValueKind.Should().Be(JsonValueKind.Null);
        if (parts)
            response.GetProperty("parts").EnumerateArray().Should().OnlyContain(part => part.GetProperty("type").GetString() == "text");
    }

    private ReadBlockFactory UseProductionReadExecutor(params Orbit.Application.Chat.Tools.IAiTool[] tools)
    {
        var tokens = new Orbit.Infrastructure.Services.ReadQueryTokenService(Microsoft.Extensions.Options.Options.Create(
            new Orbit.Infrastructure.Configuration.JwtSettings { SecretKey = "test-read-query-signing-key-with-32-bytes", Issuer = "test", Audience = "test" }));
        var blocks = new ReadBlockFactory(_userDateService, tokens, _userRepo);
        var executors = tools.ToDictionary(tool => tool.Name,
            tool => Orbit.Application.Tests.Chat.ReadBlockScopeTests.CreateExecutor(tool, blocks));
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(c => executors[c.Arg<AgentExecuteOperationRequest>().OperationId]
                .ExecuteAsync(c.Arg<AgentExecuteOperationRequest>(), c.Arg<CancellationToken>()));
        return blocks;
    }
}
