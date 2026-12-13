using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Auth.Services;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Chat;

public sealed class HeldWriteRevisionTests
{
    [Theory]
    [InlineData("subscribe_push")]
    [InlineData("unsubscribe_push")]
    public void PushDeviceArguments_AreFixedInTheArgumentPreview(string action)
    {
        using var context = new HeldWriteTestContext();
        var tool = context.Tool("update_notifications");
        var arguments = JsonSerializer.SerializeToElement(new
        {
            action,
            endpoint = "https://push.example.com/device",
            p256dh = "device-key",
            auth = "device-auth",
            release_other_account = true
        });

        var preview = AgentArgumentPreview.Build(tool.Name, arguments, null,
            JsonSerializer.SerializeToElement(tool.GetParameterSchema()));

        preview!.Items.Should().ContainSingle().Which.Fields.Should().HaveCount(5)
            .And.OnlyContain(field => !field.IsEditable);
    }

    [Theory]
    [InlineData("subscribe_push", "endpoint")]
    [InlineData("subscribe_push", "p256dh")]
    [InlineData("subscribe_push", "auth")]
    [InlineData("subscribe_push", "release_other_account")]
    [InlineData("unsubscribe_push", "endpoint")]
    [InlineData("unsubscribe_push", "p256dh")]
    [InlineData("unsubscribe_push", "auth")]
    [InlineData("unsubscribe_push", "release_other_account")]
    public async Task PushDeviceArguments_CannotBeRevised(string action, string field)
    {
        using var context = new HeldWriteTestContext();
        var original = JsonSerializer.Serialize(new
        {
            action,
            endpoint = "https://push.example.com/device",
            p256dh = "device-key",
            auth = "device-auth",
            release_other_account = true
        });
        var (revision, stored) = await context.ReviseAsync(context.Tool("update_notifications"),
            original, JsonSerializer.Serialize(new Dictionary<string, object>
            {
                [field] = field == "release_other_account" ? false : "replacement"
            }));

        revision.Error.Should().Be("field_not_offered");
        JsonElement.DeepEquals(stored, JsonSerializer.Deserialize<JsonElement>(original)).Should().BeTrue();
        context.Commands.Should().BeEmpty();
    }

    public static TheoryData<string, string, string, string, string> EditableTools => new()
    {
        { "create_habit", """{"title":"Read"}""", "title", "\"Write\"", "Write" },
        { "update_habit", """{"habit_id":"$habit","title":"Read"}""", "title", "\"Write\"", "Write" },
        { "assign_tags", """{"habit_id":"$habit","tag_names":["Study"]}""", "tag_names", """["Work"]""", "Work" },
        { "bulk_create_habits", """{"habits":[{"title":"Read"}]}""", "title", "\"Write\"", "Write" },
        { "bulk_update_habits", """{"filter":{"all":true},"updates":{"title":"Read"}}""", "title", "\"Write\"", "Write" },
        { "bulk_reschedule_habits", """{"filter":{"all":true},"due_date":"2026-10-01"}""", "due_date", "\"2026-10-02\"", "2026-10-02" },
        { "bulk_log_habits", """{"filter":{"all":true},"date":"2026-09-29"}""", "date", "\"2026-09-30\"", "2026-09-30" },
        { "bulk_skip_habits", """{"filter":{"all":true},"date":"2026-09-29"}""", "date", "\"2026-09-30\"", "2026-10-01" },
        { "bulk_update_habit_emojis", """{"filter":{"all":true},"emoji":"📚"}""", "emoji", "\"✍️\"", "✍️" },
        { "create_goal", """{"title":"Read","goal_type":"Standard"}""", "title", "\"Write\"", "Write" },
        { "create_sub_habit", """{"parent_habit_id":"$habit","title":"Read"}""", "title", "\"Write\"", "Write" },
        { "log_habit", """{"habit_id":"$habit","date":"2026-09-29"}""", "date", "\"2026-09-30\"", "2026-09-30" },
        { "skip_habit", """{"habit_id":"$habit","date":"2026-09-29"}""", "date", "\"2026-09-30\"", "2026-10-01" },
        { "update_profile_preferences", """{"action":"set_timezone","timezone":"UTC"}""", "timezone", "\"America/Sao_Paulo\"", "America/Sao_Paulo" },
        { "update_profile_preferences", """{"action":"set_language","language":"en"}""", "language", "\"pt-BR\"", "pt-BR" },
        { "update_profile_preferences", """{"action":"set_week_start_day","week_start_day":0}""", "week_start_day", "1", "1" },
        { "update_profile_preferences", """{"action":"set_clock_format","uses_24_hour_clock":false}""", "uses_24_hour_clock", "true", "True" },
        { "update_profile_preferences", """{"action":"set_theme_preference","theme_preference":"light"}""", "theme_preference", "\"dark\"", "dark" },
        { "set_ai_summary", """{"enabled":true}""", "enabled", "false", "False" },
        { "manage_calendar_sync", """{"action":"set_auto_sync","enabled":true}""", "enabled", "false", "False" },
        { "create_checklist_template", """{"name":"Prepare","items":["Read"]}""", "items", """["Write"]""", "Write" },
        { "manage_subscription", """{"action":"create_checkout","interval":"monthly"}""", "interval", "\"yearly\"", "price_yearly_usd" },
        { "manage_api_keys", """{"action":"create","name":"Read","scopes":["read_habits"]}""", "name", "\"Write\"", "Write" },
        { "manage_account", """{"action":"confirm_deletion","code":"000000"}""", "code", "\"$code\"", "True" },
        { "send_support_request", """{"subject":"Help","message":"Read"}""", "message", "\"Write\"", "Write" },
        { "update_checklist", """{"habit_id":"$habit","checklist_items":[{"text":"Read"}]}""", "checklist_items", """[{"text":"Write"}]""", "Write" },
        { "reorder_habits", """{"positions":[{"habit_id":"$habit","position":0},{"habit_id":"$second","position":1}]}""", "positions", """[{"habit_id":"$habit","position":2},{"habit_id":"$second","position":1}]""", "1" },
        { "reorder_goals", """{"positions":[{"goal_id":"$goal","position":0},{"goal_id":"$second","position":1}]}""", "positions", """[{"goal_id":"$goal","position":2},{"goal_id":"$second","position":1}]""", "1" },
        { "create_tag", """{"name":"Read","color":"#7c3aed"}""", "name", "\"Write\"", "Write" },
        { "update_tag", """{"tag_id":"$tag","name":"Read","color":"#7c3aed"}""", "name", "\"Write\"", "Write" },
        { "update_goal", """{"goal_id":"$goal","title":"Read"}""", "title", "\"Write\"", "Write" },
        { "update_goal_progress", """{"goal_id":"$goal","current_value":1}""", "current_value", "2", "2" },
        { "update_goal_status", """{"goal_id":"$goal","status":"Completed"}""", "status", "\"Abandoned\"", "Abandoned" },
        { "suggest_breakdown", """{"title":"Read","suggested_sub_habits":[{"title":"Read"}]}""", "title", "\"Write\"", "Write" }
    };

    [Theory]
    [MemberData(nameof(EditableTools))]
    public async Task ValidEdit_ExecutesStoredRevisedValue(string name, string arguments, string field,
        string value, string changedState)
    {
        using var context = new HeldWriteTestContext();
        SeedStateTheEditMustChange(context, name, field);
        var tool = context.Tool(name);
        var (revision, revised) = await context.ReviseAsync(tool, arguments, $"{{\"{field}\":{value}}}");
        revision.IsSuccess.Should().BeTrue(revision.Error);
        context.Commands.Should().BeEmpty("checking a revision cannot dispatch a write command");
        context.Added.Should().BeEmpty();
        context.Habit.Title.Should().Be("Read");
        context.Goal.CurrentValue.Should().Be(0);
        context.Goal.Status.Should().Be(GoalStatus.Active);
        await context.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        ReadState(context, name, field, execution: null).Should().NotBe(changedState);

        var execution = await tool.ExecuteAsync(revised, context.UserId, CancellationToken.None);

        execution.Success.Should().BeTrue(execution.Error);
        ReadState(context, name, field, execution).Should().Be(changedState,
            $"{name} must execute the approved edited value of {field}");
        if (name is not ("send_support_request" or "suggest_breakdown"))
            await context.UnitOfWork.Received().SaveChangesAsync(Arg.Any<CancellationToken>());
        if (name == "update_habit")
        {
            context.Habit.DueTime.Should().Be(new TimeOnly(9, 0));
            context.Habit.DueEndTime.Should().Be(new TimeOnly(10, 0));
        }
    }

    private static void SeedStateTheEditMustChange(HeldWriteTestContext context, string name, string field)
    {
        var user = context.Records.OfType<User>().Single();
        if (field == "week_start_day")
            user.SetWeekStartDay(0).IsSuccess.Should().BeTrue();
        if (name == "manage_calendar_sync")
        {
            user.SetGoogleTokens("access-token", "refresh-token");
            user.EnableCalendarAutoSync().IsSuccess.Should().BeTrue();
        }
        if (name == "update_habit")
            context.Habit.Update(new HabitUpdateParams(context.Habit.Schedule, context.Habit.Title, null,
                FrequencyUnit.Day, 1, null, false, null, new TimeOnly(9, 0), new TimeOnly(10, 0)))
                .IsSuccess.Should().BeTrue();
    }

    private static string? ReadState(HeldWriteTestContext context, string name, string field, ToolResult? execution)
    {
        var user = context.Records.OfType<User>().Single();
        object? state = name switch
        {
            "create_habit" or "create_sub_habit" or "bulk_create_habits" => context.Added.OfType<Habit>().SingleOrDefault()?.Title,
            "update_habit" or "bulk_update_habits" => context.Habit.Title,
            "assign_tags" => context.Habit.Tags.SingleOrDefault()?.Name,
            "bulk_reschedule_habits" => context.Habit.NextDueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "bulk_log_habits" or "log_habit" => context.Added.OfType<HabitLog>().SingleOrDefault()?.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "bulk_skip_habits" or "skip_habit" => context.Habit.NextDueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "bulk_update_habit_emojis" => context.Habit.Emoji,
            "create_goal" => context.Added.OfType<Goal>().SingleOrDefault()?.Title,
            "update_profile_preferences" => field switch
            {
                "timezone" => user.TimeZone,
                "language" => user.Language,
                "week_start_day" => user.WeekStartDay,
                "uses_24_hour_clock" => user.Uses24HourClockPreference,
                _ => user.ThemePreference
            },
            "set_ai_summary" => user.AiSummaryEnabled,
            "manage_calendar_sync" => user.GoogleCalendarAutoSyncEnabled,
            "create_checklist_template" => context.Added.OfType<ChecklistTemplate>().SingleOrDefault()?.Items[0],
            "manage_subscription" => context.Billing.ReceivedCalls()
                .SingleOrDefault(call => call.GetMethodInfo().Name == nameof(IBillingService.CreateCheckoutSessionAsync))?.GetArguments()[1],
            "manage_api_keys" => context.Added.OfType<ApiKey>().SingleOrDefault()?.Name,
            "manage_account" => user.IsDeactivated,
            "send_support_request" => ((string?)context.Email.ReceivedCalls().SingleOrDefault()?.GetArguments()[3])?.Split("\n\n")[^1],
            "update_checklist" => context.Habit.ChecklistItems.SingleOrDefault()?.Text,
            "reorder_habits" => context.Habit.Position,
            "reorder_goals" => context.Goal.Position,
            "create_tag" => context.Added.OfType<Tag>().SingleOrDefault()?.Name,
            "update_tag" => context.Tag.Name,
            "update_goal" => context.Goal.Title,
            "update_goal_progress" => context.Goal.CurrentValue,
            "update_goal_status" => context.Goal.Status,
            "suggest_breakdown" => execution?.EntityName,
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "No state reader for this tool.")
        };
        return Convert.ToString(state, CultureInfo.InvariantCulture);
    }

    public static IEnumerable<object[]> EditableFields => EditableTools.Select(row => row.Take(3).ToArray());

    [Theory]
    [MemberData(nameof(EditableFields))]
    public async Task WrongType_ReturnsInvalidRevisionAndPreservesHold(string name, string arguments,
        string field)
    {
        using var context = new HeldWriteTestContext();
        var (revision, revised) = await context.ReviseAsync(context.Tool(name), arguments, $"{{\"{field}\":{{}}}}");
        revision.IsSuccess.Should().BeFalse();
        revision.Error.Should().Be("invalid_revision");
        JsonElement.DeepEquals(revised, JsonSerializer.Deserialize<JsonElement>(context.Expand(arguments)))
            .Should().BeTrue();
        context.Commands.Should().BeEmpty();
        context.Added.Should().BeEmpty();
    }

    public static TheoryData<string, string, string> InvalidValues => new()
    {
        { "assign_tags", """{"habit_id":"$habit","tag_names":["Study"]}""", """{"tag_names":[""]}""" },
        { "bulk_create_habits", """{"habits":[{"title":"Read","sub_habits":[{"title":"Step"}]}]}""", """{"sub_habits":[{"title":""}]}""" },
        { "bulk_create_habits", """{"habits":[{"title":"Read"}]}""", """{"title":""}""" },
        { "bulk_update_habits", """{"filter":{"all":true},"updates":{"frequency_unit":"Day"}}""", """{"frequency_unit":"Fortnight"}""" },
        { "bulk_update_habits", """{"filter":{"all":true},"updates":{"title":"Read"}}""", """{"title":""}""" },
        { "bulk_reschedule_habits", """{"filter":{"all":true},"due_date":"2026-10-01"}""", """{"due_date":"10/02/2026"}""" },
        { "bulk_log_habits", """{"filter":{"all":true},"date":"2026-09-29"}""", """{"date":"2026-10-01"}""" },
        { "bulk_skip_habits", """{"filter":{"all":true},"date":"2026-09-29"}""", """{"date":"2026-10-01"}""" },
        { "bulk_update_habit_emojis", """{"filter":{"all":true},"emoji":"📚"}""", """{"emoji":"words"}""" },
        { "create_goal", """{"title":"Read","goal_type":"Standard"}""", """{"goal_type":"Unknown"}""" },
        { "create_goal", """{"title":"Read","target_value":1}""", """{"target_value":0}""" },
        { "create_goal", """{"title":"Read","unit":"books"}""", """{"unit":""}""" },
        { "create_sub_habit", """{"parent_habit_id":"$habit","title":"Read"}""", """{"title":""}""" },
        { "log_habit", """{"habit_id":"$habit","date":"2026-09-29"}""", """{"date":"2026-10-01"}""" },
        { "skip_habit", """{"habit_id":"$habit","date":"2026-09-29"}""", """{"date":"2026-10-01"}""" },
        { "update_profile_preferences", """{"action":"set_timezone","timezone":"UTC"}""", """{"timezone":"Invalid/Zone"}""" },
        { "update_profile_preferences", """{"action":"set_language","language":"en"}""", """{"language":"invalid"}""" },
        { "update_profile_preferences", """{"action":"set_week_start_day","week_start_day":0}""", """{"week_start_day":2}""" },
        { "update_profile_preferences", """{"action":"set_theme_preference","theme_preference":"light"}""", """{"theme_preference":"invalid"}""" },
        { "manage_subscription", """{"action":"create_checkout","interval":"monthly"}""", """{"interval":"weekly"}""" },
        { "manage_api_keys", """{"action":"create","name":"Key","scopes":["read_habits"]}""", """{"scopes":["invented:write"]}""" },
        { "manage_api_keys", """{"action":"create","name":"Key","is_read_only":false}""", """{"is_read_only":null}""" },
        { "manage_account", """{"action":"confirm_deletion","code":"$code"}""", """{"code":"000000"}""" },
        { "send_support_request", """{"subject":"Help","message":"Read"}""", """{"subject":""}""" },
        { "update_checklist", """{"habit_id":"$habit","checklist_items":[{"text":"Read"}]}""", """{"checklist_items":[{"text":""}]}""" },
        { "reorder_habits", """{"positions":[{"habit_id":"$habit","position":0}]}""", """{"positions":[{"habit_id":"$foreign","position":2}]}""" },
        { "reorder_habits", """{"positions":[{"habit_id":"$habit","position":0}]}""", """{"positions":[{"habit_id":"$habit","position":-1}]}""" },
        { "reorder_goals", """{"positions":[{"goal_id":"$goal","position":0}]}""", """{"positions":[{"goal_id":"$foreign","position":2}]}""" },
        { "create_tag", """{"name":"Read","color":"#7c3aed"}""", """{"color":"invalid"}""" },
        { "update_tag", """{"tag_id":"$tag","name":"Read","color":"#7c3aed"}""", """{"name":""}""" },
        { "update_goal", """{"goal_id":"$goal","target_value":1}""", """{"target_value":0}""" },
        { "update_goal", """{"goal_id":"$goal","title":"Read"}""", """{"title":""}""" },
        { "update_goal", """{"goal_id":"$goal","title":"Read"}""", """{"title":null}""" },
        { "update_goal_progress", """{"goal_id":"$goal","current_value":1}""", """{"current_value":-1}""" },
        { "update_goal_status", """{"goal_id":"$goal","status":"Completed"}""", """{"status":"Active"}""" }
    };

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public async Task InvalidValue_ReturnsInvalidRevisionAndPreservesHold(string name, string arguments, string edits)
    {
        using var context = new HeldWriteTestContext();
        var (revision, revised) = await context.ReviseAsync(context.Tool(name), arguments, edits);
        revision.Error.Should().Be("invalid_revision");
        JsonElement.DeepEquals(revised, JsonSerializer.Deserialize<JsonElement>(context.Expand(arguments)))
            .Should().BeTrue();
        context.Commands.Should().BeEmpty();
        context.Added.Should().BeEmpty();
    }

    [Theory]
    [InlineData("assign_tags", "tag_names")]
    [InlineData("create_checklist_template", "items")]
    [InlineData("update_checklist", "checklist_items")]
    public async Task OverCapList_ReturnsInvalidRevisionAndPreservesHold(string name, string field)
    {
        using var context = new HeldWriteTestContext();
        var arguments = name switch
        {
            "assign_tags" => """{"habit_id":"$habit","tag_names":["Study"]}""",
            "create_checklist_template" => """{"name":"Study","items":["Read"]}""",
            _ => """{"habit_id":"$habit","checklist_items":[{"text":"Read"}]}"""
        };
        var cap = name == "assign_tags" ? AppConstants.MaxTagsPerHabit : AppConstants.MaxChecklistItems;
        var entries = Enumerable.Repeat(name == "update_checklist" ? (object)new { text = "Read" } : "Read", cap + 1);
        var edits = JsonSerializer.Serialize(new Dictionary<string, object> { [field] = entries });
        var (revision, revised) = await context.ReviseAsync(context.Tool(name), arguments, edits);
        revision.Error.Should().Be("invalid_revision");
        JsonElement.DeepEquals(revised, JsonSerializer.Deserialize<JsonElement>(context.Expand(arguments)))
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("update_profile_preferences", """{"action":"set_language","language":"en","timezone":"UTC"}""", "timezone")]
    [InlineData("manage_account", """{"action":"request_deletion","code":"000000"}""", "code")]
    [InlineData("manage_subscription", """{"action":"create_portal","interval":"monthly"}""", "interval")]
    [InlineData("manage_calendar_sync", """{"action":"run_sync","enabled":true}""", "enabled")]
    [InlineData("manage_api_keys", """{"action":"revoke","key_id":"$habit","name":"Key"}""", "name")]
    [InlineData("update_notifications", """{"action":"mark_all_read","endpoint":"https://example.com/a"}""", "endpoint")]
    [InlineData("suggest_breakdown", """{"title":"Read","suggested_sub_habits":[{"title":"Read"}]}""", "suggested_sub_habits")]
    public async Task IgnoredArgument_RemainsFixed(string name, string arguments, string field)
    {
        using var context = new HeldWriteTestContext();
        var tool = context.Tool(name);
        var preview = AgentArgumentPreview.Build(name, JsonSerializer.Deserialize<JsonElement>(context.Expand(arguments)),
            null, JsonSerializer.SerializeToElement(tool.GetParameterSchema()));
        preview!.Items![0].Fields.Single(change => change.Field == field).IsEditable.Should().BeFalse();
        var (revision, _) = await context.ReviseAsync(tool, arguments, $"{{\"{field}\":null}}");
        revision.Error.Should().Be("field_not_offered");
    }

    [Theory]
    [InlineData("create_tag", """{"name":"Other","color":"#7c3aed"}""")]
    [InlineData("update_tag", """{"tag_id":"$tag","name":"Study","color":"#7c3aed"}""")]
    public async Task DuplicateTagName_ReturnsInvalidRevision(string name, string arguments)
    {
        using var context = new HeldWriteTestContext();
        context.Records.Add(Tag.Create(context.UserId, "Taken", "#ffffff").Value);
        var (revision, revised) = await context.ReviseAsync(context.Tool(name), arguments, """{"name":"Taken"}""");
        revision.Error.Should().Be("invalid_revision");
        JsonElement.DeepEquals(revised, JsonSerializer.Deserialize<JsonElement>(context.Expand(arguments))).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteSelectedNotifications_ChecksEveryOwnerWithoutDeleting()
    {
        using var context = new HeldWriteTestContext();
        var own = Notification.Create(context.UserId, "Read", "Read");
        var foreign = Notification.Create(Guid.NewGuid(), "Foreign", "Foreign");
        context.Records.AddRange([own, foreign]);
        var args = JsonSerializer.SerializeToElement(new { action = "delete_selected", notification_ids = new[] { own.Id, foreign.Id } });

        var result = await ((IArgumentCheckTool)context.Tool("delete_notifications"))
            .CheckArgumentsAsync(args, context.UserId, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        own.IsDeleted.Should().BeFalse();
        foreign.IsDeleted.Should().BeFalse();
        context.Commands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AccountDeletionRevision_SharesLockoutWithOrdinaryConfirmation(int ordinaryAttempts)
    {
        using var context = new HeldWriteTestContext();
        var email = context.Records.OfType<User>().Single().Email;
        var tool = context.Tool("manage_account");
        const string arguments = """{"action":"confirm_deletion","code":"$code"}""";
        var original = JsonSerializer.Deserialize<JsonElement>(context.Expand(arguments));

        for (var attempt = 0; attempt < ordinaryAttempts; attempt++)
            (await context.Challenges.ConfirmAsync(EmailChallengeOperation.AccountDeletion, email, "000000"))
                .Error.Should().Be(ErrorMessages.InvalidDeletionCode.Format(AppConstants.MaxVerificationAttempts - attempt - 1).Message);
        for (var attempt = ordinaryAttempts; attempt < AppConstants.MaxVerificationAttempts; attempt++)
        {
            var (invalid, unchanged) = await context.ReviseAsync(tool, arguments, """{"code":"000000"}""");
            invalid.Error.Should().Be("invalid_revision");
            JsonElement.DeepEquals(unchanged, original).Should().BeTrue();
        }

        var (locked, stored) = await context.ReviseAsync(tool, arguments, """{"code":"$code"}""");
        locked.Error.Should().Be("invalid_revision");
        JsonElement.DeepEquals(stored, original).Should().BeTrue();
        var check = await ((IArgumentCheckTool)tool).CheckArgumentsAsync(original, context.UserId, CancellationToken.None);
        check.Error.Should().Be(ErrorMessages.TooManyCodeAttempts.Message);
        var confirmation = (await context.Challenges.ConfirmAsync(EmailChallengeOperation.AccountDeletion, email, context.DeletionCode));
        confirmation.Error.Should().Be(ErrorMessages.TooManyCodeAttempts.Message);
        context.Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task AccountDeletionRevision_LeavesCorrectCodeForOrdinaryConfirmation()
    {
        using var context = new HeldWriteTestContext();
        var tool = context.Tool("manage_account");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (revision, _) = await context.ReviseAsync(tool,
                """{"action":"confirm_deletion","code":"000000"}""", """{"code":"$code"}""");
            revision.IsSuccess.Should().BeTrue(revision.Error);
        }
        var email = context.Records.OfType<User>().Single().Email;
        (await context.Challenges.ConfirmAsync(EmailChallengeOperation.AccountDeletion, email, context.DeletionCode))
            .IsSuccess.Should().BeTrue();
        context.Commands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EmailChallengeOperation.AccountDeletion)]
    [InlineData(EmailChallengeOperation.ApiKeyManagement)]
    public async Task ChallengeCheck_WrongCodesExhaustConfirmationBudget(EmailChallengeOperation operation)
    {
        using var context = new HeldWriteTestContext();
        const string email = "challenge@example.com";
        var code = (await context.Challenges.IssueAsync(operation, email)).Value;
        for (var attempt = 0; attempt < AppConstants.MaxVerificationAttempts; attempt++)
        {
            var invalid = (await context.Challenges.CheckConfirmationAsync(operation, email, "000000"));
            var expected = operation == EmailChallengeOperation.AccountDeletion
                ? ErrorMessages.InvalidDeletionCode : ErrorMessages.InvalidApiKeyCreationCode;
            invalid.Error.Should().Be(expected.Format(AppConstants.MaxVerificationAttempts - attempt - 1).Message);
        }

        (await context.Challenges.CheckConfirmationAsync(operation, email, code))
            .Error.Should().Be(ErrorMessages.TooManyCodeAttempts.Message);
        (await context.Challenges.ConfirmAsync(operation, email, code))
            .Error.Should().Be(ErrorMessages.TooManyCodeAttempts.Message);
    }

    [Theory]
    [InlineData("checklist_items", """[{"text":"Before"}]""", """[{"text":"After","is_checked":true}]""")]
    [InlineData("checklist_items", """[{"text":"Before"}]""", """[{"text":"After","is_checked":false}]""")]
    [InlineData("checklist_items", """[{"text":"Before"}]""", """[{"text":"After"}]""")]
    [InlineData("scheduled_reminders", """[{"when":"same_day","time":"08:00"}]""", """[{"when":"same_day","time":"09:00"}]""")]
    [InlineData("scheduled_reminders", """[{"when":"same_day","time":"08:00"}]""", """[{"when":"day_before","time":"09:00"}]""")]
    public async Task BulkObjectListEdit_ExecutesStoredRevisedValue(string field, string before, string after)
    {
        using var context = new HeldWriteTestContext();
        var tool = context.Tool("bulk_update_habits");
        var arguments = $$$"""{"filter":{"all":true},"updates":{"{{{field}}}":{{{before}}}}}""";
        var (revision, revised) = await context.ReviseAsync(tool, arguments, $$"""{"{{field}}":{{after}}}""");

        revision.IsSuccess.Should().BeTrue(revision.Error);
        context.Commands.Should().BeEmpty();
        await context.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        var execution = await tool.ExecuteAsync(revised, context.UserId, CancellationToken.None);

        execution.Success.Should().BeTrue(execution.Error);
        await context.UnitOfWork.Received().SaveChangesAsync(Arg.Any<CancellationToken>());
        if (field == "checklist_items")
        {
            context.Habit.ChecklistItems.Should().Equal(new ChecklistItem("After", after.Contains("true", StringComparison.Ordinal)));
        }
        else
        {
            context.Habit.ScheduledReminders.Should().Equal(new ScheduledReminderTime(
                after.Contains("day_before", StringComparison.Ordinal) ? ScheduledReminderWhen.DayBefore : ScheduledReminderWhen.SameDay,
                new TimeOnly(9, 0)));
        }
    }

    [Theory]
    [InlineData("checklist_items", """[{"is_checked":false}]""")]
    [InlineData("checklist_items", """[{"text":null}]""")]
    [InlineData("checklist_items", """[{"text":"After","is_checked":"false"}]""")]
    [InlineData("checklist_items", """[{"text":"After","unexpected":true}]""")]
    [InlineData("scheduled_reminders", """[{"when":"same_day"}]""")]
    [InlineData("scheduled_reminders", """[{"time":"09:00"}]""")]
    [InlineData("scheduled_reminders", """[{"when":"next_day","time":"09:00"}]""")]
    [InlineData("scheduled_reminders", """[{"when":"same_day","time":"9:00"}]""")]
    [InlineData("scheduled_reminders", """[{"when":"same_day","time":900}]""")]
    [InlineData("scheduled_reminders", """[{"when":"same_day","time":"09:00","unexpected":true}]""")]
    public async Task BulkObjectListMalformedEntry_ReturnsInvalidRevisionAndPreservesHold(string field, string entries)
    {
        using var context = new HeldWriteTestContext();
        var before = field == "checklist_items" ? """[{"text":"Before"}]""" : """[{"when":"same_day","time":"08:00"}]""";
        var arguments = $$$"""{"filter":{"all":true},"updates":{"{{{field}}}":{{{before}}}}}""";
        var (revision, stored) = await context.ReviseAsync(context.Tool("bulk_update_habits"), arguments,
            $$"""{"{{field}}":{{entries}}}""");

        revision.Error.Should().Be("invalid_revision");
        JsonElement.DeepEquals(stored, JsonSerializer.Deserialize<JsonElement>(arguments)).Should().BeTrue();
        context.Commands.Should().BeEmpty();
        await context.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
