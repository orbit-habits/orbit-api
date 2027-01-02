using System.Buffers;
using System.Text.Json;
using FluentValidation;
using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Connections;
using Orbit.Application.Goals.Services;
using Orbit.Application.Profile.Models;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Profile.Queries;

public record StreamUserDataQuery(Guid UserId) : IRequest<Result<StreamedUserData>>;

public sealed record StreamedUserData(Func<Stream, CancellationToken, Task> WriteAsync);

public sealed record ExportedHabitLogRow(Guid HabitId, Guid Id, ExportedHabitLog Log);

public sealed record ExportedGoalProgressLogRow(Guid GoalId, Guid Id, ExportedGoalProgressLog Log);

public sealed class StreamUserDataQueryValidator : AbstractValidator<StreamUserDataQuery>
{
    public StreamUserDataQueryValidator() => RuleFor(query => query.UserId).NotEmpty();
}

public sealed class StreamUserDataQueryHandler(
    ExportUserDataRepositories repos,
    IUserDateService dates,
    IGoalProgressReadSyncer progress) : IRequestHandler<StreamUserDataQuery, Result<StreamedUserData>>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int ParentBatchSize = 500;
    private const int ChildBatchSize = 5000;

    public async Task<Result<StreamedUserData>> Handle(StreamUserDataQuery request, CancellationToken cancellationToken)
    {
        var user = await repos.Users.GetByIdAsync(request.UserId, cancellationToken);
        if (user is null) return Result.Failure<StreamedUserData>(ErrorMessages.UserNotFound);
        var today = await dates.GetUserTodayAsync(user.Id, cancellationToken);
        var fresh = await progress.ComputeFreshValuesAsync(user.Id, today, cancellationToken);
        var exportedAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        return Result.Success(new StreamedUserData((destination, ct) => WriteAsync(destination, user, fresh, exportedAtUtc, ct)));
    }

    private async Task WriteAsync(Stream destination, User user, IReadOnlyDictionary<Guid, int> fresh,
        DateTime exportedAtUtc, CancellationToken ct)
    {
        using var output = new JsonStream(destination);
        var writer = output.Writer;
        writer.WriteStartObject();
        Write(writer, "exportedAtUtc", exportedAtUtc);
        Write(writer, "account", new ExportedAccount(user.Name, user.Email, user.CreatedAtUtc, user.HasProAccess ? "pro" : "free"));
        Write(writer, "settings", new ExportedSettings(user.TimeZone, user.Language, user.WeekStartDay,
            user.ThemePreference, user.ColorScheme, user.AiSummaryEnabled, user.EffectiveProactivePushEnabled,
            user.Uses24HourClockPreference, user.ProactiveAiEnabled, MascotMotionEnabled: user.MascotMotionEnabled,
            ShowGeneralOnToday: user.ShowGeneralOnToday));
        Write(writer, "subscription", new ExportedSubscription(user.Plan.ToString(), user.IsLifetimePro,
            user.SubscriptionSource?.ToString(), user.SubscriptionInterval?.ToString(), user.PlanExpiresAt, user.TrialEndsAt));
        await WriteHabitsAsync(output, user.Id, ct);
        await WriteGoalsAsync(output, user.Id, fresh, ct);
        await WriteRows(output, "tags", repos.Tags.StreamAsync(t => t.UserId == user.Id,
            q => q.Select(t => new ExportedTag(t.Id, t.Name, t.Color, t.CreatedAtUtc)), ct), ct);
        await WriteRows(output, "notifications", repos.Notifications.StreamAsync(n => n.UserId == user.Id,
            q => q.OrderBy(n => n.CreatedAtUtc).ThenBy(n => n.Id).Select(n => new ExportedNotification(n.Id, n.Title, n.Body, n.Url, n.IsRead, n.CreatedAtUtc)), ct), ct);
        await WriteRows(output, "checklistTemplates", repos.ChecklistTemplates.StreamAsync(t => t.UserId == user.Id,
            q => q.OrderBy(t => t.CreatedAtUtc).ThenBy(t => t.Id).Select(t => new ExportedChecklistTemplate(t.Id, t.Name, t.Items, t.CreatedAtUtc)), ct), ct);
        await WriteRows(output, "achievements", repos.UserAchievements.StreamAsync(a => a.UserId == user.Id,
            q => q.OrderBy(a => a.EarnedAtUtc).ThenBy(a => a.Id).Select(a => new ExportedAchievement(a.AchievementId, a.EarnedAtUtc)), ct), ct);
        await WriteRows(output, "streakFreezes", repos.StreakFreezes.StreamAsync(s => s.UserId == user.Id,
            q => q.OrderBy(s => s.UsedOnDate).ThenBy(s => s.Id).Select(s => new ExportedStreakFreeze(s.UsedOnDate, s.CreatedAtUtc)), ct), ct);
        await WriteRows(output, "referrals", repos.Referrals.StreamAsync(r => r.ReferrerId == user.Id,
            q => q.OrderBy(r => r.CreatedAtUtc).ThenBy(r => r.Id).Select(r => new ExportedReferral(r.Status.ToString(), r.CreatedAtUtc, r.CompletedAtUtc, r.RewardGrantedAtUtc)), ct), ct);
        await WriteRows(output, "apiKeys", repos.ApiKeys.StreamAsync(k => k.UserId == user.Id,
            q => q.OrderBy(k => k.CreatedAtUtc).ThenBy(k => k.Id).Select(k => ExportUserDataQueryHandler.MapApiKey(k)), ct), ct);
        foreach (var retired in new[] { "friendships", "cheers", "blockedUsers", "reports", "friendFeedEvents" })
        {
            writer.WriteStartArray(retired);
            writer.WriteEndArray();
        }
        await WriteRows(output, "proactiveItems", repos.ProactiveItems.StreamAsync(i => i.UserId == user.Id,
            q => q.OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id).Select(i => new ExportedProactiveItem(i.Id, i.Trigger.ToString(), i.LocalDate,
                i.Text, i.ActionLabel, i.ActionPrompt, i.CreatedAtUtc, i.ShownAtUtc, i.PushedAtUtc, i.OpenedAtUtc,
                i.ActedAtUtc, i.EndedAtUtc, i.EndReason == null ? null : i.EndReason.ToString())), ct), ct);
        var connections = await repos.NotionConnections.ProjectAsync(c => c.UserId == user.Id,
            q => q.Select(c => new ExportedNotionConnection(c.WorkspaceName, c.Status.ToString(), c.CreatedAtUtc, c.LastPollAtUtc)), ct);
        Write(writer, "notionConnection", connections.SingleOrDefault());
        await WriteRows(output, "notionTasks", repos.NotionTasks.StreamAsync(t => t.UserId == user.Id,
            q => q.Select(t => NotionTaskResponse.FromEntity(t)), ct), ct);
        await WriteRows(output, "conversations", repos.ConversationTurns.StreamAsync(t => t.UserId == user.Id,
            q => q.OrderBy(t => t.CreatedAtUtc).ThenBy(t => t.Role == "user" ? 0 : 1).ThenBy(t => t.Id)
                .Select(t => MapConversation(t)), ct), ct);
        writer.WriteStartArray("conversationOffers");
        if (repos.ConversationOffers is { } offers)
            await foreach (var offer in offers.StreamAsync(o => o.UserId == user.Id,
                q => q.Select(o => new ExportedConversationOffer(o.ConversationId, o.OfferKey, o.Dismissed, o.DefinitionJson)), ct))
                await WriteRowAsync(output, offer, ct);
        writer.WriteEndArray();
        writer.WriteEndObject();
        await output.FlushAsync(ct);
    }

    private async Task WriteHabitsAsync(JsonStream output, Guid userId, CancellationToken ct)
    {
        var writer = output.Writer;
        writer.WriteStartArray("habits");
        Guid? cursor = null;
        while (true)
        {
            var batch = await repos.Habits.ProjectAsync(h => h.UserId == userId && (cursor == null || h.Id.CompareTo(cursor.Value) > 0),
                q => q.OrderBy(h => h.Id).Take(ParentBatchSize), ct);
            if (batch.Count == 0) break;
            var ids = batch.Select(habit => habit.Id).ToArray();
            await using var logs = ReadPages<ExportedHabitLogRow>(last => ReadHabitLogsAsync(ids, last, ct)).GetAsyncEnumerator(ct);
            var hasLog = await logs.MoveNextAsync();
            foreach (var habit in batch)
            {
                WriteWithoutArray(writer, ExportUserDataQueryHandler.MapHabit(habit, []), "logs");
                writer.WriteStartArray("logs");
                for (; hasLog && logs.Current.HabitId == habit.Id; hasLog = await logs.MoveNextAsync())
                    await WriteRowAsync(output, logs.Current.Log, ct);
                writer.WriteEndArray();
                writer.WriteEndObject();
                await output.FlushWhenFullAsync(ct);
            }
            cursor = batch[^1].Id;
        }
        writer.WriteEndArray();
    }

    private async Task WriteGoalsAsync(JsonStream output, Guid userId, IReadOnlyDictionary<Guid, int> fresh, CancellationToken ct)
    {
        var writer = output.Writer;
        writer.WriteStartArray("goals");
        Guid? cursor = null;
        while (true)
        {
            var batch = await repos.Goals.ProjectAsync(g => g.UserId == userId && (cursor == null || g.Id.CompareTo(cursor.Value) > 0),
                q => q.OrderBy(g => g.Id).Take(ParentBatchSize), ct);
            if (batch.Count == 0) break;
            var ids = batch.Select(goal => goal.Id).ToArray();
            await using var logs = ReadPages<ExportedGoalProgressLogRow>(last => ReadProgressLogsAsync(ids, last, ct)).GetAsyncEnumerator(ct);
            var hasLog = await logs.MoveNextAsync();
            foreach (var goal in batch)
            {
                WriteWithoutArray(writer, ExportUserDataQueryHandler.MapGoal(goal, [], fresh), "progressLogs");
                writer.WriteStartArray("progressLogs");
                for (; hasLog && logs.Current.GoalId == goal.Id; hasLog = await logs.MoveNextAsync())
                    await WriteRowAsync(output, logs.Current.Log, ct);
                writer.WriteEndArray();
                writer.WriteEndObject();
                await output.FlushWhenFullAsync(ct);
            }
            cursor = batch[^1].Id;
        }
        writer.WriteEndArray();
    }

    /// <summary>
    /// One statement reads the next logs of many habits, in the order of the habits, so the count of statements follows
    /// the size of the history and not the count of habits.
    /// </summary>
    private Task<IReadOnlyList<ExportedHabitLogRow>> ReadHabitLogsAsync(Guid[] habitIds, ExportedHabitLogRow? last, CancellationToken ct)
    {
        var open = From(habitIds, last?.HabitId);
        var (habitId, date, id) = (last?.HabitId, last?.Log.Date, last?.Id);
        return repos.HabitLogs.ProjectAsync(
            l => open.Contains(l.HabitId) && (habitId == null || l.HabitId != habitId || l.Date > date
                || (l.Date == date && l.Id.CompareTo(id!.Value) > 0)),
            q => q.OrderBy(l => l.HabitId).ThenBy(l => l.Date).ThenBy(l => l.Id).Take(ChildBatchSize)
                .Select(l => new ExportedHabitLogRow(l.HabitId, l.Id, new ExportedHabitLog(l.Date, l.Value, l.Note, l.CreatedAtUtc))), ct);
    }

    private Task<IReadOnlyList<ExportedGoalProgressLogRow>> ReadProgressLogsAsync(Guid[] goalIds, ExportedGoalProgressLogRow? last, CancellationToken ct)
    {
        var open = From(goalIds, last?.GoalId);
        var (goalId, createdAtUtc, id) = (last?.GoalId, last?.Log.CreatedAtUtc, last?.Id);
        return repos.GoalProgressLogs.ProjectAsync(
            l => open.Contains(l.GoalId) && (goalId == null || l.GoalId != goalId || l.CreatedAtUtc > createdAtUtc
                || (l.CreatedAtUtc == createdAtUtc && l.Id.CompareTo(id!.Value) > 0)),
            q => q.OrderBy(l => l.GoalId).ThenBy(l => l.CreatedAtUtc).ThenBy(l => l.Id).Take(ChildBatchSize)
                .Select(l => new ExportedGoalProgressLogRow(l.GoalId, l.Id,
                    new ExportedGoalProgressLog(l.Value, l.PreviousValue, l.Note, l.CreatedAtUtc))), ct);
    }

    private static Guid[] From(Guid[] ids, Guid? first) =>
        first is { } id ? ids[Array.IndexOf(ids, id)..] : ids;

    private static async IAsyncEnumerable<T> ReadPages<T>(Func<T?, Task<IReadOnlyList<T>>> read) where T : class
    {
        T? last = null;
        while (true)
        {
            var page = await read(last);
            foreach (var row in page)
                yield return row;
            if (page.Count < ChildBatchSize) yield break;
            last = page[^1];
        }
    }

    private static void WriteWithoutArray<T>(Utf8JsonWriter writer, T value, string array)
    {
        writer.WriteStartObject();
        foreach (var property in JsonSerializer.SerializeToElement(value, JsonOptions).EnumerateObject())
            if (property.Name != array) property.WriteTo(writer);
    }

    private static void Write<T>(Utf8JsonWriter writer, string name, T value)
    {
        writer.WritePropertyName(name);
        JsonSerializer.Serialize(writer, value, JsonOptions);
    }

    private static async Task WriteRows<T>(JsonStream output, string name, IAsyncEnumerable<T> rows, CancellationToken ct)
    {
        var writer = output.Writer;
        writer.WriteStartArray(name);
        await foreach (var row in rows.WithCancellation(ct))
            await WriteRowAsync(output, row, ct);
        writer.WriteEndArray();
    }

    private static Task WriteRowAsync<T>(JsonStream output, T row, CancellationToken ct)
    {
        JsonSerializer.Serialize(output.Writer, row, JsonOptions);
        return output.FlushWhenFullAsync(ct);
    }

    private sealed class JsonStream : IDisposable
    {
        private const int FullBytes = 32 * 1024;
        private readonly ArrayBufferWriter<byte> _buffer = new();
        private readonly Stream _destination;
        public Utf8JsonWriter Writer { get; }

        public JsonStream(Stream destination)
        {
            _destination = destination;
            Writer = new Utf8JsonWriter(_buffer);
        }

        public Task FlushWhenFullAsync(CancellationToken ct) =>
            Writer.BytesPending + _buffer.WrittenCount < FullBytes ? Task.CompletedTask : FlushAsync(ct);

        public async Task FlushAsync(CancellationToken ct)
        {
            Writer.Flush();
            await _destination.WriteAsync(_buffer.WrittenMemory, ct);
            await _destination.FlushAsync(ct);
            _buffer.Clear();
        }

        public void Dispose() => Writer.Dispose();
    }

    private static ExportedConversationTurn MapConversation(ConversationTurn turn) => new(turn.TurnId, turn.Role,
        turn.CreatedAtUtc, turn.Model, turn.Content,
        JsonSerializer.Deserialize<Orbit.Application.Chat.ConversationToolCall[]>(turn.ToolCallsJson) ?? [],
        turn.ResponseJson, turn.ConversationId, turn.TurnOrder, turn.ToolResultsJson, turn.PreviewOutcomesJson,
        turn.ImageObjectKey is null ? null : Path.GetFileName(turn.ImageObjectKey));
}
