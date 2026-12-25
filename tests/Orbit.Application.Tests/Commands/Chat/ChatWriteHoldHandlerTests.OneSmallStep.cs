using Orbit.Domain.Interfaces;
using System.Text.Json;
using System.Linq.Expressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    [Theory]
    [InlineData("en", "Open the book", false)]
    [InlineData("pt-BR", "Abrir o livro", false)]
    [InlineData("en", "Open the book", true)]
    [InlineData("pt-BR", "Abrir o livro", true)]
    public async Task ChecklistSave_PreservesExistingItemsAndWaitsForApproval(string language, string step, bool append)
    {
        _user.SetLanguage(language);
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, "Study", FrequencyUnit.Day, 1, Today,
            ChecklistItems: [new ChecklistItem("Existing item", true), new ChecklistItem("Unchecked item", false)])).Value;
        _dbContext.Habits.Add(parent);
        await _dbContext.SaveChangesAsync();
        var repository = new GenericRepository<Habit>(_dbContext);
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => repository.FindAsync(call.Arg<Expression<Func<Habit, bool>>>(), call.Arg<CancellationToken>()));
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => repository.FindAsync(call.Arg<Expression<Func<Habit, bool>>>(),
                call.ArgAt<Func<IQueryable<Habit>, IQueryable<Habit>>?>(1), call.Arg<CancellationToken>()));
        _habitRepo.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => repository.GetByIdAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
        _habitRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => repository.FindOneTrackedAsync(call.Arg<Expression<Func<Habit, bool>>>(),
                call.ArgAt<Func<IQueryable<Habit>, IQueryable<Habit>>?>(1), call.Arg<CancellationToken>()));
        _mediator.Send(Arg.Any<Orbit.Application.Chat.Tools.CheckChatCommandQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var update = new UpdateChecklistCommandHandler(repository, _unitOfWork);
        _mediator.Send(Arg.Any<UpdateChecklistCommand>(), Arg.Any<CancellationToken>()).Returns(call =>
            update.Handle(call.Arg<UpdateChecklistCommand>(), call.Arg<CancellationToken>()));
        var appendHandler = new AppendChecklistItemCommandHandler(repository, _unitOfWork, _flagCache, _userDateService);
        _mediator.Send(Arg.Any<AppendChecklistItemCommand>(), Arg.Any<CancellationToken>()).Returns(call =>
            appendHandler.Handle(call.Arg<AppendChecklistItemCommand>(), call.Arg<CancellationToken>()));
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(call => _dbContext.SaveChangesAsync(call.Arg<CancellationToken>()));
        var client = new AgentClientContext(SupportsParts: true, PartKinds: ["oneSmallStep"], SupportsPendingOperationChanges: true);
        var message = language == "pt-BR" ? $"Quero adicionar \"{step}\" ao checklist de um hábito." : $"Add \"{step}\" to a habit's checklist.";
        ScriptToolCall(append ? JsonSerializer.Serialize(new { habit_id = parent.Id, item_to_add = step }) : JsonSerializer.Serialize(new
        {
            habit_id = parent.Id,
            checklist_items = new[]
        {
            new { text = "Existing item", is_checked = true }, new { text = "Unchecked item", is_checked = false }, new { text = step, is_checked = false }
        }
        }), "update_checklist");
        var preview = await CreateHandler().Handle(new(_userId, message, ClientContext: client), default);
        preview.IsSuccess.Should().BeTrue(preview.Error);
        await _aiIntentService.Received().SendWithToolsAsync(
            Arg.Is<AiToolRequest>(request => request.UserMessage == message),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
        var pending = preview.Value.PendingOperations.Should().ContainSingle().Which;
        parent.ChecklistItems.Should().HaveCount(2);
        var checklistPreview = pending.Items.Should().ContainSingle().Which.Fields
            .Should().ContainSingle(field => field.Field == "checklist_items").Which.ProposedValue!.Value;
        checklistPreview.EnumerateArray().Select(item => item.GetProperty("text").GetString())
            .Should().Equal("Existing item", "Unchecked item", step);
        checklistPreview.EnumerateArray().Select(item => item.GetProperty("is_checked").GetBoolean())
            .Should().Equal(true, false, false);
        var beforeApproval = await _dbContext.Habits.AsNoTracking().SingleAsync();
        beforeApproval.ChecklistItems.Select(item => item.Text).Should().Equal("Existing item", "Unchecked item");
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        if (append)
        {
            stored.Arguments.GetProperty("item_to_add").GetString().Should().Be(step);
            stored.Arguments.TryGetProperty("checklist_items", out _).Should().BeFalse();
            pending.Items.Single().Fields.Should().OnlyContain(field => !field.IsEditable);
        }
        else
        {
            var proposedItems = stored.Arguments.GetProperty("checklist_items").EnumerateArray().ToArray();
            proposedItems.Select(item => item.GetProperty("text").GetString()).Should().Equal("Existing item", "Unchecked item", step);
            proposedItems.Select(item => item.GetProperty("is_checked").GetBoolean()).Should().Equal(true, false, false);
        }
        var confirmation = _pendingOperationStore.Confirm(_userId, pending.Id)!;
        var approved = await _executor.ExecuteAsync(new(_userId, stored.OperationId, stored.Arguments,
            stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        _dbContext.ChangeTracker.Clear();
        var read = await new GetHabitByIdQueryHandler(repository, new GenericRepository<HabitLog>(_dbContext), _userDateService, repeatReminderReader: Substitute.For<IRepeatReminderReader>())
            .Handle(new(_userId, parent.Id), default);
        read.Value.ChecklistItems.Select(item => item.Text).Should().Equal("Existing item", "Unchecked item", step);
        read.Value.ChecklistItems.Select(item => item.IsChecked).Should().Equal(true, false, false);
    }

    private static readonly OneSmallStepCard StoredStep = new(new StartingStep("Study", "Open the book", "en"),
    [
        new("smaller", "Smaller", "Make it smaller"), new("saveTask", "Save", "Save it as a task"),
        new("saveChecklistItem", "Add to a checklist", "Add it to a checklist")
    ]);

    /// <summary>A stored conversation keeps the starting steps of the old chat, and each app reads them as before.</summary>
    [Theory]
    [InlineData("legacy")]
    [InlineData("unknownKind")]
    [InlineData("partsDisabled")]
    [InlineData("supported")]
    public void OneSmallStep_AStoredStepNegotiatesTheClientCapabilities(string clientMode)
    {
        AgentClientContext? client = clientMode == "legacy" ? null
            : new(SupportsParts: true, PartKinds: clientMode == "unknownKind" ? [] : ["oneSmallStep"]);
        var stored = JsonSerializer.Deserialize<ChatResponse>(JsonSerializer.Serialize(
            new ChatResponse(null, [], Parts: [new ChatBlockPart("oneSmallStep", StoredStep)]), ChatStreamEvent.SerializerOptions), ChatStreamEvent.SerializerOptions)!;

        var response = ChatResponseNegotiation.ForClient(stored, client, clientMode == "partsDisabled" ? [FeatureFlagKeys.AiPartsDisabled] : [], "en");

        if (clientMode == "supported")
        {
            var card = response.Parts.Should().ContainSingle().Which.Should().BeOfType<ChatBlockPart>().Which.Block.Should().BeOfType<OneSmallStepCard>().Subject;
            card.Suggestion.Should().Be(StoredStep.Suggestion);
            foreach (var action in JsonSerializer.SerializeToElement(card, ChatStreamEvent.SerializerOptions).GetProperty("actions").EnumerateArray())
                action.EnumerateObject().Select(field => field.Name).Should().Equal(["id", "label", "message"], "an app that does not read the previous step gets the old shape");
            return;
        }
        response.AiMessage.Should().Be("Open the book");
        if (clientMode == "unknownKind") response.Parts.Should().Equal(new ChatTextPart("Open the book"));
        else response.Parts.Should().BeNull();
    }

    [Fact]
    public void OneSmallStep_AnAppThatReadsThePreviousStep_GetsItOnTheSmallerAction()
    {
        var response = ChatResponseNegotiation.ForClient(new ChatResponse(null, [], Parts: [new ChatBlockPart("oneSmallStep", StoredStep)]),
            new(SupportsParts: true, PartKinds: ["oneSmallStep"], SupportsStartingStepContext: true), [], "en");

        var card = response.Parts!.OfType<ChatBlockPart>().Single().Block.Should().BeOfType<OneSmallStepCard>().Subject;
        card.Actions.Select(action => action.PreviousStep).Should().Equal(StoredStep.Suggestion, null, null);
    }
}
