using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Tests.Persistence;
using Orbit.Api.Controllers;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Infrastructure.Tests.Controllers;

public class HabitTagUpdateContractTests
{
    [Theory]
    [InlineData("")]
    [InlineData(",\"tagIds\":null")]
    [InlineData(",\"tagIds\":[]")]
    [InlineData(",\"tagIds\":[\"$tag\"]")]
    public async Task Update_DeserializesAndPersistsOptionalTagsWithoutChangingNoContentContract(string tags)
    {
        var json = $$"""
            {"title":"Read","description":"Details","frequencyUnit":"Day","frequencyQuantity":1,
             "days":["Monday"],"isBadHabit":false,"dueDate":"2026-04-06","dueTime":"09:00:00","dueEndTime":"10:00:00",
             "reminderEnabled":true,"reminderTimes":[15],"scheduledReminders":[{"when":"day_before","time":"08:00:00"}],
             "slipAlertEnabled":false,"checklistItems":[{"text":"Same","isChecked":true},{"text":"Other","isChecked":false},{"text":"Same","isChecked":false}],
             "isGeneral":false,"endDate":"2026-04-30","clearEndDate":false,"isFlexible":false,
             "goalIds":["$goal"],"emoji":"book","intervalWeeks":2,
             "relativeReminders":[{"minutesBefore":30,"when":null,"time":null}],"startDate":"2026-04-06"{{tags}}}
            """;
        using var account = await Account.CreateAsync();
        var (oldTag, newTag) = (Tag.Create(account.UserId, "Old", "#111111").Value, Tag.Create(account.UserId, "New", "#222222").Value);
        var goal = Goal.Create(new(account.UserId, "Pages", 10, "pages")).Value;
        account.Habit.AddTag(oldTag);
        account.Database.Context.AddRange(oldTag, newTag, goal);
        await account.Database.Context.SaveChangesAsync();
        json = json.Replace("$tag", newTag.Id.ToString(), StringComparison.Ordinal).Replace("$goal", goal.Id.ToString(), StringComparison.Ordinal);
        var request = JsonSerializer.Deserialize<HabitsController.UpdateHabitRequest>(json, ReminderInputContractTests.MvcOptions())!;

        var response = await account.Controller.UpdateHabit(account.Habit.Id, request, default);

        response.Should().BeOfType<NoContentResult>().Which.StatusCode.Should().Be(204);
        await using var readback = account.Database.CreateContext();
        var saved = await readback.Habits.Include(habit => habit.Tags).Include(habit => habit.Goals).SingleAsync();
        saved.Should().BeEquivalentTo(new
        {
            Title = "Read",
            Description = "Details",
            Emoji = "book",
            FrequencyUnit = (FrequencyUnit?)FrequencyUnit.Day,
            FrequencyQuantity = (int?)1,
            Days = new[] { DayOfWeek.Monday },
            IsBadHabit = false,
            DueTime = (TimeOnly?)new TimeOnly(9, 0),
            DueEndTime = (TimeOnly?)new TimeOnly(10, 0),
            ReminderEnabled = true,
            ReminderTimes = new[] { 15 },
            SlipAlertEnabled = false,
            ChecklistItems = new ChecklistItem[] { new("Same", true), new("Other", false), new("Same", false) },
            ScheduledReminders = Array.Empty<ScheduledReminderTime>(),
            RelativeReminders = new RelativeReminderTime[] { new(30) },
            StartDate = new DateOnly(2026, 4, 6),
            EndDate = (DateOnly?)new DateOnly(2026, 4, 30),
            Schedule = HabitSchedule.Recurring
        });
        saved.Goals.Select(linked => linked.Id).Should().Equal(goal.Id);
        var expectedTags = tags.Contains("$tag", StringComparison.Ordinal) ? new[] { newTag.Id }
            : tags.Contains("[]", StringComparison.Ordinal) ? [] : [oldTag.Id];
        saved.Tags.Select(tag => tag.Id).Should().Equal(expectedTags);
    }

    [Fact]
    public void Update_MalformedTagId_IsRejectedByActualMvcSerializer()
    {
        const string json = """{"title":"Read","tagIds":["invalid"]}""";
        var deserialize = () => JsonSerializer.Deserialize<HabitsController.UpdateHabitRequest>(json, ReminderInputContractTests.MvcOptions());
        deserialize.Should().Throw<JsonException>();
    }

    [Fact]
    public async Task Update_UnresolvedAssociation_RetainsNotFoundErrorContract()
    {
        using var account = await Account.CreateAsync();
        var result = await account.Controller.UpdateHabit(account.Habit.Id,
            new("Read", null, null, null, TagIds: [Guid.NewGuid()]), CancellationToken.None);
        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [InlineData("openapi.json")]
    [InlineData("openapi_v2.json")]
    [InlineData("openapi_v1-r2.json")]
    [InlineData("openapi_v2-r2.json")]
    public void PublishedRequest_AppendsOptionalNullableUuidArray(string file)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "src/Orbit.Api", file));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var schema = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("UpdateHabitRequest");
        schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).Should().NotContain("tagIds");
        var tags = schema.GetProperty("properties").GetProperty("tagIds");
        tags.GetProperty("type").EnumerateArray().Select(value => value.GetString()).Should().BeEquivalentTo("array", "null");
        tags.GetProperty("items").GetProperty("type").GetString().Should().Be("string");
        tags.GetProperty("items").GetProperty("format").GetString().Should().Be("uuid");
    }

    private sealed class Account(SqliteOrbitDbContextFactory database, ServiceProvider services, Habit habit,
        HabitsController controller) : IDisposable
    {
        public SqliteOrbitDbContextFactory Database => database;
        public Habit Habit => habit;
        public HabitsController Controller => controller;
        public Guid UserId => habit.UserId;

        public static async Task<Account> CreateAsync()
        {
            var database = new SqliteOrbitDbContextFactory();
            var today = new DateOnly(2026, 4, 3);
            var user = User.Create("Alex", "tag-contract@example.test").Value;
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Original", FrequencyUnit.Day, 1, today)).Value;
            database.Context.AddRange(user, habit);
            await database.Context.SaveChangesAsync();
            var services = new ServiceCollection().AddChatTurnPipeline().AddSingleton(database.CreateContext())
                .AddScoped<IGoalCompletionService, GoalCompletionService>().BuildServiceProvider();
            var dates = services.GetRequiredService<IUserDateService>();
            dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(today);
            var controller = new HabitsController(services.GetRequiredService<IMediator>(), NullLogger<HabitsController>.Instance, dates)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "Test"))
                    }
                }
            };
            return new(database, services, habit, controller);
        }

        public void Dispose()
        {
            services.Dispose();
            database.Dispose();
        }
    }
}
