using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class AdditionalOptionalToolTests
{
    public static IEnumerable<object[]> OptionalActions()
    {
        (Type Type, string Json)[] cases =
        [
            (typeof(ManageAccountTool), """{"action":"confirm_deletion","code":"000000"}"""),
            (typeof(ManageSubscriptionTool), """{"action":"create_checkout","interval":"monthly"}"""),
            (typeof(ManageApiKeysTool), """{"action":"create","name":"Key","scopes":["read_habits"],"is_read_only":false}"""),
            (typeof(ManageFeatureFlagsTool), """{"action":"create","key":"test","description":"Test","emails":["reader@example.com"]}"""),
            (typeof(UpdateNotificationsTool), """{"action":"subscribe_push","endpoint":"https://fcm.googleapis.com/fcm/send/device","p256dh":"key","auth":"secret"}"""),
            (typeof(DeleteNotificationsTool), """{"action":"delete_all"}"""),
            (typeof(UpdateProfilePreferencesTool), """{"action":"set_name","name":"Reader"}"""),
            (typeof(ManageCalendarSyncTool), """{"action":"set_selected_calendars","calendar_ids":["primary"]}"""),
            (typeof(UpdateChecklistTemplateTool), """{"template_id":"11111111-1111-1111-1111-111111111111","name":"Read","items":["Read"]}""")
        ];
        foreach (var (type, json) in cases)
            foreach (var row in OptionalParameterCases.Fields(type, ""))
                yield return [type, json, row[0]];
    }

    [Theory]
    [MemberData(nameof(OptionalActions))]
    public async Task OptionalNull_ActionDispatchesTheSameCommandOrErrorAsAbsent(Type type, string json, string field)
    {
        using var context = new HeldWriteTestContext();
        var template = ChecklistTemplate.Create(context.UserId, "Read", ["Read"]).Value;
        typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(template, Guid.Parse("11111111-1111-1111-1111-111111111111"));
        context.Records.Add(template);
        var tool = (IAiTool)Activator.CreateInstance(type, context.Mediator)!;
        var args = JsonNode.Parse(json)!.AsObject();
        async Task<ToolResult> Run()
        {
            try { return await tool.ExecuteAsync(JsonSerializer.SerializeToElement(args), context.UserId, default); }
            catch (FluentValidation.ValidationException error) { return new(false, Error: error.Message); }
        }
        args.Remove(field);
        var absent = await Run();
        var commands = context.Commands.Select(command => JsonSerializer.Serialize(command, command.GetType())).ToArray();
        context.Commands.Clear();
        args[field] = null;
        var explicitNull = await Run();
        if (type == typeof(ManageApiKeysTool))
            explicitNull.Should().BeEquivalentTo(absent, options => options.Excluding(result => result.EntityId).Excluding(result => result.Payload));
        else
            explicitNull.Should().BeEquivalentTo(absent);
        context.Commands.Select(command => JsonSerializer.Serialize(command, command.GetType())).Should().Equal(commands);
        if (tool is IArgumentCheckTool check)
        {
            args.Remove(field);
            var absentCheck = await check.CheckArgumentsAsync(JsonSerializer.SerializeToElement(args), context.UserId, default);
            args[field] = null;
            var nullCheck = await check.CheckArgumentsAsync(JsonSerializer.SerializeToElement(args), context.UserId, default);
            nullCheck.Should().BeEquivalentTo(absentCheck);
        }
    }

    [Theory]
    [InlineData(typeof(GetApiKeysTool))]
    [InlineData(typeof(GetReferralCodeTool))]
    [InlineData(typeof(GetReferralOverviewTool))]
    [InlineData(typeof(CreateChecklistTemplateTool))]
    [InlineData(typeof(DeleteChecklistTemplateTool))]
    [InlineData(typeof(SetProactiveAiTool))]
    [InlineData(typeof(SendSupportRequestTool))]
    public void ToolsWithoutOptionalFields_HaveNoNullVersusAbsentCases(Type type)
    {
        OptionalParameterCases.Fields(type, "").Should().BeEmpty();
    }
}
