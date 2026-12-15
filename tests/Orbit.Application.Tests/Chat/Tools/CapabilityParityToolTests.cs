using System.Text.Json;
using FluentAssertions;
using MediatR;
using NSubstitute;
using Orbit.Application.Calendar.Commands;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.ChecklistTemplates.Validators;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Profile.Commands;
using Orbit.Application.Profile.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public class CapabilityParityToolTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task UpdateChecklistTemplate_DispatchesPartialUpdate(bool rename, bool replaceItems)
    {
        using var pipeline = new ChatToolPipeline();
        var template = ChecklistTemplate.Create(pipeline.User.Id, "Morning", ["Water"]).Value;
        pipeline.ChecklistTemplates.Add(template);
        var result = await new UpdateChecklistTemplateTool(pipeline.Mediator).ExecuteAsync(
            JsonSerializer.SerializeToElement(new
            {
                template_id = template.Id,
                name = rename ? "Evening" : null,
                items = replaceItems ? new[] { "Read" } : null
            }), pipeline.User.Id, default);
        result.Success.Should().BeTrue(result.Error);
        template.Name.Should().Be(rename ? "Evening" : "Morning");
        template.Items.Should().Equal(replaceItems ? ["Read"] : ["Water"]);
    }

    [Fact]
    public async Task SetName_DispatchesExistingCommand()
    {
        using var pipeline = new ChatToolPipeline();
        var result = await new UpdateProfilePreferencesTool(pipeline.Mediator).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "set_name", name = "Jordan" }), pipeline.User.Id, default);
        result.Success.Should().BeTrue(result.Error);
        pipeline.User.Name.Should().Be("Jordan");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SetSelectedCalendars_DispatchesSelectionIncludingReset(bool reset)
    {
        using var pipeline = new ChatToolPipeline();
        pipeline.User.SetSelectedCalendars(["seed@example.com"]);
        string[] ids = reset ? [] : ["primary", "work@example.com"];
        var result = await new ManageCalendarSyncTool(pipeline.Mediator).ExecuteAsync(
            JsonSerializer.SerializeToElement(new { action = "set_selected_calendars", calendar_ids = ids }), pipeline.User.Id, default);
        result.Success.Should().BeTrue(result.Error);
        (pipeline.User.GetSelectedCalendarIds() ?? []).Should().Equal(ids);
    }
    [Theory]
    [InlineData("update_checklist_template")]
    [InlineData("update_profile_preferences")]
    [InlineData("manage_calendar_sync")]
    public async Task ArgumentCheck_ValidatesWithoutDispatchingWrite(string operation)
    {
        using var context = new HeldWriteTestContext();
        var template = ChecklistTemplate.Create(context.UserId, "Morning", ["Water"]).Value;
        context.Records.Add(template);
        var args = operation switch
        {
            "update_checklist_template" => JsonSerializer.SerializeToElement(new { template_id = template.Id, name = "Evening" }),
            "update_profile_preferences" => JsonSerializer.SerializeToElement(new { action = "set_name", name = "Alex" }),
            _ => JsonSerializer.SerializeToElement(new { action = "set_selected_calendars", calendar_ids = Array.Empty<string>() })
        };
        var result = await ((IArgumentCheckTool)context.Tool(operation)).CheckArgumentsAsync(args, context.UserId, default);
        result.IsSuccess.Should().BeTrue(result.Error);
        context.Checks.Should().ContainSingle();
        context.Commands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(50, true)]
    [InlineData(51, false)]
    public async Task SetName_ArgumentCheckUsesCommandValidatorBeforePreview(int length, bool valid)
    {
        using var context = new HeldWriteTestContext();
        var name = new string('a', length);
        var validation = new SetNameCommandValidator().Validate(new SetNameCommand(context.UserId, name));
        var result = await ((IArgumentCheckTool)context.Tool("update_profile_preferences")).CheckArgumentsAsync(
            JsonSerializer.SerializeToElement(new { action = "set_name", name }), context.UserId, default);

        result.IsSuccess.Should().Be(valid).And.Be(validation.IsValid);
        if (!valid)
            result.ErrorCode.Should().Be(ValidationErrorCodes.ProfileNameLength)
                .And.Be(validation.Errors.Single().ErrorCode);
        context.Commands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, ValidationErrorCodes.TemplateItemLimit)]
    [InlineData(false, ValidationErrorCodes.TemplateItemLength)]
    public async Task UpdateChecklistTemplate_ArgumentCheckPreservesCommandValidationCode(bool tooMany, string code)
    {
        using var context = new HeldWriteTestContext();
        var template = ChecklistTemplate.Create(context.UserId, "Morning", ["Water"]).Value;
        context.Records.Add(template);
        var items = tooMany ? Enumerable.Repeat("Item", AppConstants.MaxChecklistItems + 1).ToArray()
            : [new string('a', AppConstants.MaxChecklistItemTextLength + 1)];
        var validation = new UpdateChecklistTemplateCommandValidator().Validate(
            new UpdateChecklistTemplateCommand(context.UserId, template.Id, Items: items));

        var result = await ((IArgumentCheckTool)context.Tool("update_checklist_template")).CheckArgumentsAsync(
            JsonSerializer.SerializeToElement(new { template_id = template.Id, items }), context.UserId, default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(code).And.Be(validation.Errors.Single().ErrorCode);
        context.Commands.Should().BeEmpty();
        template.Items.Should().Equal("Water");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"calendar_ids\":null}")]
    [InlineData("{\"calendar_ids\":[3]}")]
    [InlineData("{\"calendar_ids\":[\" \"]}")]
    public async Task Selection_RejectsMalformedInputInsteadOfResetting(string json)
    {
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        values["action"] = JsonSerializer.SerializeToElement("set_selected_calendars");
        using var pipeline = new ChatToolPipeline();
        var result = await new ManageCalendarSyncTool(pipeline.Mediator).ExecuteAsync(JsonSerializer.SerializeToElement(values), pipeline.User.Id, default);
        result.Success.Should().BeFalse();
        await pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Overview_ExposesSelectedAndUnselectedCalendars()
    {
        using var pipeline = new ChatToolPipeline();
        pipeline.User.GrantLifetimePro();
        pipeline.User.SetSelectedCalendars(["primary"]);
        var calendars = new List<UserCalendarItem>
        {
            new("primary", "Personal", "owner", true, null, true),
            new("work", "Work", "owner", false, null, false)
        };
        pipeline.Calendar.ListCalendarsAsync(default!, default).ReturnsForAnyArgs(
            calendars.Select(c => new Orbit.Application.Calendar.Services.CalendarListItem(c.Id, c.Name, c.AccessRole, c.Primary, c.BackgroundColor, c.IsSynced)).ToList());
        var result = await new GetCalendarOverviewTool(pipeline.Mediator).ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            include_events = false,
            include_auto_sync_state = false,
            include_suggestions = false
        }), pipeline.User.Id, default);
        result.Success.Should().BeTrue();
        result.Payload.Should().BeOfType<CalendarOverviewPayload>().Which.Calendars.Should().Equal(calendars);
    }

}
