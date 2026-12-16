using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Api.Controllers;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;
using Xunit.Abstractions;

namespace Orbit.Infrastructure.Tests.Services;

public sealed class StoredPreviewExecutePostgresTests(ITestOutputHelper output)
{
    [PostgresTheory]
    [InlineData("bulk_update_habits")]
    [InlineData("unlog_habit")]
    [InlineData("delete_tag")]
    [InlineData("create_goal")]
    [InlineData("move_habit_parent")]
    [InlineData("undo_skip_habit")]
    public async Task ExecuteStoredPreview_EightyItems_ReadsAsOftenAsTen(string operationId)
    {
        var ten = await ExecuteAsync(operationId, 10);
        var eighty = await ExecuteAsync(operationId, 80);

        output.WriteLine($"{operationId} 10 items: {ten}");
        output.WriteLine($"{operationId} 80 items: {eighty}");
        eighty.Reads.Should().Be(ten.Reads);
        eighty.Writes.Should().Be(ten.Writes);
    }

    [PostgresFact]
    public async Task SaveManySkipUndos_OneHabitChangedSince_Throws()
    {
        await using var app = await PostgresOrbitApp.StartAsync();
        var (userId, _) = await SeedAsync(app, "bulk_update_habits", 2);
        await using var scope = app.CreateScope();
        var habits = await scope.ServiceProvider.GetRequiredService<OrbitDbContext>().Habits
            .Where(habit => habit.UserId == userId).ToListAsync();

        var save = () => scope.ServiceProvider.GetRequiredService<IHabitSkipUndoWriter>().SaveManyAsync(
            [(habits[0], habits[0].UpdatedAtUtc), (habits[1], habits[1].UpdatedAtUtc.AddSeconds(-1))], CancellationToken.None);

        await save.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    private static async Task<(int Reads, int Writes, long Milliseconds)> ExecuteAsync(string operationId, int count)
    {
        var counter = new CountingDbCommandInterceptor();
        await using var app = await PostgresOrbitApp.StartAsync(services =>
        {
            services.ConfigureDbContext<OrbitDbContext>(options => options.AddInterceptors(counter));
            services.AddScoped<AgentPendingStores>();
        });
        var (userId, arguments) = await SeedAsync(app, operationId, count);
        var client = new AgentClientContext("web", "pt-BR", SupportsPendingOperationChanges: true, SupportsParts: true,
            SupportsPendingOperationPlacement: true, SupportsProactiveOffers: true, ConversationId: Guid.NewGuid(),
            SupportsPendingOperationEntityDetail: true);
        var pendingId = await PreviewAsync(app, userId, operationId, arguments, client, count);
        string token;
        await using (var scope = app.CreateScope())
            token = scope.ServiceProvider.GetRequiredService<IPendingAgentOperationStore>().Confirm(userId, pendingId)!.ConfirmationToken;

        await using var execution = app.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<AiController>(execution.ServiceProvider);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = execution.ServiceProvider,
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Bearer"))
            }
        };
        counter.Reset();
        var clock = Stopwatch.StartNew();
        var response = await controller.ExecutePendingOperation(pendingId,
            new AiController.ExecutePendingOperationRequest(token, client), CancellationToken.None);
        clock.Stop();
        var measure = (Reads: counter.SelectCommandCount, Writes: counter.WriteCommandCount, clock.ElapsedMilliseconds);

        var result = response.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AgentExecuteOperationResponse>().Which;
        result.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, result.Operation.PolicyReason);
        await AssertAppliedAsync(app, operationId, userId, count);
        return measure;
    }

    private static async Task<Guid> PreviewAsync(PostgresOrbitApp app, Guid userId, string operationId,
        JsonElement arguments, AgentClientContext client, int count)
    {
        await using var scope = app.CreateScope();
        var response = await scope.ServiceProvider.GetRequiredService<IAgentOperationExecutor>().ExecuteAsync(
            new AgentExecuteOperationRequest(userId, operationId, arguments, AgentExecutionSurface.Chat,
                AgentAuthMethod.Jwt, ClientContext: client));
        response.PendingOperation.Should().NotBeNull(response.Operation.PolicyReason);
        response.PendingOperation!.Items.Should().HaveCount(count);
        return response.PendingOperation.Id;
    }

    private static async Task<(Guid UserId, JsonElement Arguments)> SeedAsync(PostgresOrbitApp app, string operationId, int count)
    {
        await using var scope = app.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrbitDbContext>();
        var user = User.Create("Alex", $"alex-{Guid.NewGuid():N}@example.com").Value;
        user.StartTrial(DateTime.UtcNow.AddDays(7));
        db.Users.Add(user);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        Habit NewHabit(string title) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, title,
            FrequencyUnit.Day, 1, today)).Value;
        var numbers = Enumerable.Range(1, count).ToList();
        var habits = operationId is "create_goal" or "delete_tag" ? [] : numbers.Select(number => NewHabit($"Lote {number:00}")).ToList();
        db.Habits.AddRange(habits);
        object items;
        switch (operationId)
        {
            case "bulk_update_habits":
                items = habits.Select((habit, index) => new { habit_id = habit.Id, updates = new { title = $"Round {index + 1:00}" } });
                break;
            case "unlog_habit":
                db.HabitLogs.AddRange(habits.Select(habit => habit.Log(today, advanceDueDate: false).Value));
                items = habits.Select(habit => new { habit_id = habit.Id, date = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
                break;
            case "delete_tag":
                var tags = numbers.Select(number => Tag.Create(user.Id, $"Tag {number:00}", "#22c55e").Value).ToList();
                db.Tags.AddRange(tags);
                items = tags.Select(tag => new { tag_id = tag.Id });
                break;
            case "create_goal":
                items = numbers.Select(number => new { title = $"Goal {number:00}", target_value = 10, unit = "times" });
                break;
            case "undo_skip_habit":
                items = habits;
                break;
            default:
                var parent = NewHabit("Projects");
                db.Habits.Add(parent);
                items = habits.Select(habit => new { habit_id = habit.Id, parent_id = parent.Id });
                break;
        }
        await db.SaveChangesAsync();
        if (operationId == "undo_skip_habit")
            items = await SkipAsync(app, user.Id, habits);
        return (user.Id, JsonSerializer.SerializeToElement(new { items }));
    }

    private static async Task<List<object>> SkipAsync(PostgresOrbitApp app, Guid userId, IEnumerable<Habit> habits)
    {
        var skips = new List<object>();
        foreach (var habit in habits)
        {
            await using var scope = app.CreateScope();
            var skipped = await scope.ServiceProvider.GetRequiredService<AiToolRegistry>().GetTool("skip_habit")!
                .ExecuteAsync(JsonSerializer.SerializeToElement(new { habit_id = habit.Id }), userId, CancellationToken.None);
            var skipId = JsonSerializer.SerializeToElement(skipped.Payload).GetProperty("skip_id").GetString();
            skips.Add(new { habit_id = habit.Id, skip_id = skipId });
        }
        return skips;
    }

    private static async Task AssertAppliedAsync(PostgresOrbitApp app, string operationId, Guid userId, int count)
    {
        var applied = await app.ReadAsync(db => operationId switch
        {
            "bulk_update_habits" => db.Habits.CountAsync(habit => habit.UserId == userId && habit.Title.StartsWith("Round ")),
            "unlog_habit" => db.Habits.CountAsync(habit => habit.UserId == userId && !habit.Logs.Any(log => !log.IsDeleted)),
            "undo_skip_habit" => db.Habits.CountAsync(habit => habit.UserId == userId && habit.NextDueDate <= DateOnly.FromDateTime(DateTime.UtcNow)),
            "delete_tag" => db.Tags.IgnoreQueryFilters().CountAsync(tag => tag.UserId == userId && tag.IsDeleted),
            "create_goal" => db.Goals.CountAsync(goal => goal.UserId == userId),
            _ => db.Habits.CountAsync(habit => habit.UserId == userId && habit.ParentHabitId != null)
        });
        applied.Should().Be(count);
    }
}
