using Orbit.Application.Tests.Chat;
using System.ClientModel.Primitives;
using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Queries;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.ChecklistTemplates.Queries;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Fact]
    public async Task LargeAccountPayload_HabitReadKeepsEveryMatchForTheCardAndCutsOnlyTheModelText()
    {
        SetupUserAndPayGate();
        var habits = Enumerable.Range(0, 120).Select(index => Habit.Create(new(HabitSchedule.OneTime,
            UserId, $"Reservation {index:D3} " + new string('x', 80), null, null, Today)).Value).ToList();
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(),
            Arg.Any<CancellationToken>()).Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        var tool = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var read = await tool.ExecuteAsync(ParseArguments("{\"limit\":120}"), UserId, default);
        var full = read.Payload.Should().BeOfType<HabitListCard>().Subject;
        full.Items.Should().HaveCount(120);
        var sent = new Orbit.Application.Chat.Loop.LoopTurn(new()).Output(new { result = read.EntityName });
        sent.Should().Contain("Reservation 000");
        if (read.EntityName!.Length > ModelTextLimit) sent.Length.Should().BeLessThanOrEqualTo(ModelTextLimit + 60);
    }

    private const int ModelTextLimit = 24_000;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, true)]
    [InlineData(true, false, 1)]
    [InlineData(true, false, 11)]
    [InlineData(true, false, 400)]
    public async Task TemplatePayloadBudget_ProductionReadKeepsTheWholeCardAndCutsOnlyTheModelText(bool supports, bool escapedNames = false, int total = 40)
    {
        SetupUserAndPayGate();
        var templates = Enumerable.Range(0, total).Select(index => ChecklistTemplate.Create(UserId,
            escapedNames ? $"Template {index:D2} ".PadRight(63, '\u6f22') + "\U0001f600" + new string('\u6f22', 35)
                : $"Template {index:D2}", Enumerable.Range(0, 10)
                .Select(item => $"Step {item:D2}: " + new string('x', 72)).ToList()).Value).ToList();
        _checklistTemplateRepo.FindAsync(Arg.Any<Expression<Func<ChecklistTemplate, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(templates);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var queryHandler = new GetChecklistTemplatesQueryHandler(_checklistTemplateRepo, cache);
        _mediator.Send(Arg.Any<GetChecklistTemplatesQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => queryHandler.Handle(call.Arg<GetChecklistTemplatesQuery>(), call.Arg<CancellationToken>()));
        var tool = new GetChecklistTemplatesTool(_mediator);
        var handler = CreateHandler(tool);
        var blocks = UseProductionReadExecutor(tool);
        SetupAiResponse(ToolResponse(tool.Name, "templates", "{}"));
        AnswerAfterTools(FirstCard);

        var result = await handler.Handle(new(UserId, "Show my templates", ClientContext: new AgentClientContext(
            SupportsParts: supports, PartKinds: ["recordList"], SupportsRecordListCard: supports)), default);

        result.IsSuccess.Should().BeTrue();
        var full = (await tool.ExecuteAsync(ParseArguments("{}"), UserId, default)).Payload
            .Should().BeAssignableTo<IReadOnlyList<ChecklistTemplateResponse>>().Subject;
        full.Should().HaveCount(total).And.OnlyContain(template => template.Items.Count == 10);
        foreach (var template in full)
            template.Items.Should().Equal(templates.Single(original => original.Id == template.Id).Items);
        var sent = SentOutput().Text;
        sent.Length.Should().BeLessThanOrEqualTo(ModelTextLimit + 60);
        sent.Should().Contain(full[0].Items[0]);
        if (!sent.EndsWith("The rest is cut. Ask for less.", StringComparison.Ordinal))
            SentOutput().Json().GetProperty("result").GetArrayLength().Should().Be(total, "a read that fits keeps every template");
        if (supports)
        {
            var card = result.Value.Parts!.OfType<ChatBlockPart>().Should().ContainSingle().Which.Block
                .Should().BeOfType<RecordListCard>().Subject;
            card.TotalCount.Should().Be(total);
            card.Items.Should().HaveCount(Math.Min(10, total)).And.OnlyContain(item => item.Count == 10);
            card.Read!.RefreshToken.Should().NotBeNullOrWhiteSpace();
            card.Read.QueryFamily.Should().Be(tool.Name);
            var readTokens = new ReadQueryTokenService(Options.Create(new JwtSettings
            {
                SecretKey = "test-read-query-signing-key-with-32-bytes",
                Issuer = "test",
                Audience = "test"
            }));
            var refresh = new RefreshReadBlockQueryHandler(readTokens, _operationExecutor, blocks, _featureFlagService);
            var refreshed = await refresh.Handle(new(UserId, card.Read.RefreshToken,
                new(SupportsParts: true, PartKinds: ["recordList"], SupportsRecordListCard: true)), default);
            refreshed.IsSuccess.Should().BeTrue();
            refreshed.Value.Block.Should().BeOfType<RecordListCard>().Which.Items.Should().BeEquivalentTo(card.Items);
            var ids = card.Items.Select(item => item.Id).ToList();
            var pages = new GetRecordListPageQueryHandler(_mediator);
            while (card.NextCursor is { } cursor)
            {
                var page = await pages.Handle(new(UserId, "templates", cursor), default);
                page.IsSuccess.Should().BeTrue();
                card = page.Value;
                ids.AddRange(card.Items.Select(item => item.Id));
            }
            ids.Should().Equal(full.Select(template => template.Id.ToString()));
        }
        else result.Value.AiMessage.Should().Contain("Template").And.NotContain("[[orbit:");
    }

    [Fact]
    public async Task TemplatePayloadBudget_EleventhTemplateLookupPreservesItemsForAppend()
    {
        SetupUserAndPayGate();
        var templates = Enumerable.Range(0, 40).Select(index => ChecklistTemplate.Create(UserId,
            $"Template {index:D2}", Enumerable.Range(0, 10)
                .Select(item => $"Step {item:D2}: " + new string('x', 72)).ToList()).Value).ToList();
        var foreign = ChecklistTemplate.Create(Guid.NewGuid(), "Foreign", ["Private"]).Value;
        _checklistTemplateRepo.FindAsync(Arg.Any<Expression<Func<ChecklistTemplate, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => templates.Append(foreign).Where(call.Arg<Expression<Func<ChecklistTemplate, bool>>>().Compile()).ToList());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var queryHandler = new GetChecklistTemplatesQueryHandler(_checklistTemplateRepo, cache);
        _mediator.Send(Arg.Any<GetChecklistTemplatesQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => queryHandler.Handle(call.Arg<GetChecklistTemplatesQuery>(), call.Arg<CancellationToken>()));
        var tool = new GetChecklistTemplatesTool(_mediator);
        var handler = CreateHandler(tool);
        UseProductionReadExecutor(tool);
        var ordered = (await queryHandler.Handle(new(UserId), default)).Value;
        var target = ordered[10];
        SetupAiResponse(ToolResponse(tool.Name, "template_lookup", JsonSerializer.Serialize(new { template_id = target.Id })));
        AnswerAfterTools(FirstCard);

        var result = await handler.Handle(new(UserId, "Append a step to my eleventh template"), default);

        result.IsSuccess.Should().BeTrue();
        var lookup = SentOutput().Json().GetProperty("result").EnumerateArray().Should().ContainSingle().Which;
        lookup.GetProperty("name").GetString().Should().Be(target.Name);
        var steps = lookup.GetProperty("items").EnumerateArray().Select(item => item.GetString()!).ToArray();
        steps.Should().Equal(target.Items, "the lookup keeps each step that the update must repeat");
        _checklistTemplateRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<ChecklistTemplate, bool>>>(),
            cancellationToken: Arg.Any<CancellationToken>()).Returns(call => templates
                .SingleOrDefault(call.Arg<Expression<Func<ChecklistTemplate, bool>>>().Compile()));
        var updateHandler = new UpdateChecklistTemplateCommandHandler(_checklistTemplateRepo, _unitOfWork, cache);
        _mediator.Send(Arg.Any<UpdateChecklistTemplateCommand>(), Arg.Any<CancellationToken>())
            .Returns(call => updateHandler.Handle(call.Arg<UpdateChecklistTemplateCommand>(), call.Arg<CancellationToken>()));
        var updated = await new UpdateChecklistTemplateTool(_mediator).ExecuteAsync(ParseArguments(
            JsonSerializer.Serialize(new { template_id = target.Id, items = steps.Append("New step") })), UserId, default);
        updated.Success.Should().BeTrue();
        templates.Single(template => template.Id == target.Id).Items.Should().Equal(target.Items.Append("New step"));
        var missing = await tool.ExecuteAsync(ParseArguments(JsonSerializer.Serialize(new { template_id = foreign.Id })), UserId, default);
        missing.Payload.Should().BeAssignableTo<IReadOnlyList<ChecklistTemplateResponse>>().Subject.Should().BeEmpty();
    }
}
