using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed partial class PendingOperationChangePreviewerTests
{
    [Theory]
    [InlineData(null, "A cada 2 horas", 1)]
    [InlineData(" ", "A cada 2 horas", 1)]
    [InlineData("en", "Every 2 hours", 0)]
    public async Task Locale_RepeatPreviewFallsBackToTheProfileLanguage(string? locale, string expected, int reads)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.General, UserId, "Water", null, null,
            new(2026, 9, 25), ReminderEnabled: true, RepeatReminder: new(480))).Value;
        Setup([habit]);
        var users = PortugueseProfile();

        var preview = await PreviewWithProfile(users, "update_habit",
            $$$"""{"habit_id":"{{{habit.Id}}}","repeat_reminder":{"interval_minutes":120}}""", new(Locale: locale));

        preview.Items!.Single().Fields.Single(field => field.Field == "repeat_reminder")
            .NewValue.Should().Be(expected);
        await users.Received(reads).GetByIdAsync(UserId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null, "Pular", 1)]
    [InlineData("en", "Skip", 0)]
    public async Task Locale_SkipPreviewFallsBackToTheProfileLanguage(string? locale, string expected, int reads)
    {
        var habit = CreateHabit("Walk", null);
        Setup([habit]);
        var users = PortugueseProfile();

        var preview = await PreviewWithProfile(users, "skip_habit",
            JsonSerializer.Serialize(new { habit_id = habit.Id, date = "2026-09-25" }), new(Locale: locale));

        preview.Items!.Single().Fields.Single(field => field.Field == "action").NewValue.Should().Be(expected);
        await users.Received(reads).GetByIdAsync(UserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Locale_PreviewWithNoLocalizedValueDoesNotReadTheProfile()
    {
        var habit = CreateHabit("Walk", null);
        Setup([habit]);
        var users = PortugueseProfile();

        await PreviewWithProfile(users, "update_habit",
            JsonSerializer.Serialize(new { habit_id = habit.Id, title = "Run" }), new AgentClientContext());

        await users.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
    }

    private static IGenericRepository<User> PortugueseProfile()
    {
        var user = User.Create("Reader", "reader@example.test").Value;
        user.SetLanguage("pt-BR");
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(user);
        return users;
    }

    private async Task<PendingOperationChangePreview> PreviewWithProfile(IGenericRepository<User> users,
        string operation, string json, AgentClientContext client) =>
        (await new PendingOperationChangePreviewer(_habits, _goals, _tags, _userDateService,
            new AiToolRegistry([]), userRepository: users).PreviewAsync(
            UserId, operation, JsonDocument.Parse(json).RootElement, clientContext: client)).Value!;
}
