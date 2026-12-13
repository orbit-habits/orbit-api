using Orbit.Domain.Enums;
using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Queries;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

public sealed class ReadBlockScopeTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
    private readonly IFeatureFlagService _flags = Substitute.For<IFeatureFlagService>();
    private readonly ReadQueryTokenService _tokens = new(Options.Create(new JwtSettings
    {
        SecretKey = "read-query-test-signing-material-32-bytes",
        Issuer = "test",
        Audience = "test"
    }));
    private readonly ReadBlockFactory _blocks;
    private readonly IGenericRepository<User> _users = Substitute.For<IGenericRepository<User>>();
    private readonly DateOnly _day = new(2026, 4, 1);

    public ReadBlockScopeTests()
    {
        _dates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_day);
        _dates.GetUserWeekStartDayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(1);
        _dates.GetUserTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo"));
        _flags.GetEnabledKeysForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());
        _blocks = new(_dates, _tokens, _users);
    }

    [Fact]
    public async Task G6Rerun_SkippedScheduleRefreshRetainsItsDateAfterLocalMidnight()
    {
        _users.GetByIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(User.Create("Reader", "reader@example.test").Value);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, _userId, "Caminhada", FrequencyUnit.Day, 1, _day)).Value;
        habit.SkipFlexible(_day).IsSuccess.Should().BeTrue();
        var habits = Substitute.For<IGenericRepository<Habit>>();
        habits.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(new[] { habit });
        habits.ProjectAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<IQueryable<Habit>, IQueryable<ChatHabitCandidate>>>(1)(
                new[] { habit }.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).AsQueryable()).ToArray());
        var logs = Substitute.For<IHabitScheduleLogReader>();
        logs.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new[] { new HabitScheduleLogDay(habit.Id, _day, 0, 1, true) });
        var tool = new QueryHabitsTool(habits, _users, _dates, logs);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, Json("{\"date\":\"today\",\"is_completed\":null}"),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        var original = initial.Operation.ReadBlock!;
        var row = JsonSerializer.SerializeToElement(((HabitListCard)original.Block).Items.Single(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        row.TryGetProperty("isSkippedOnDate", out var skipped).Should().BeTrue();
        skipped.GetBoolean().Should().BeTrue();
        _dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(_day.AddDays(1));
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var client = new AgentClientContext(SupportsParts: true, PartKinds: ["habitList"], SupportsHabitListCard: true,
            SupportsSkippedHabitRows: true);

        (await refresh.Handle(new(_userId, original.Read.RefreshToken, client), default)).ErrorCode.Should().Be(ErrorMessages.NoPermission.Code);
        foreach (var supportsSkipped in new bool?[] { null, false })
            (await refresh.Handle(new(_userId, original.Read.RefreshToken,
                client with { SupportsDatedHabitListCard = true, SupportsSkippedHabitRows = supportsSkipped }), default))
                .ErrorCode.Should().Be(ErrorMessages.NoPermission.Code);
        var refreshed = await refresh.Handle(new(_userId, original.Read.RefreshToken,
            client with { SupportsDatedHabitListCard = true }), default);

        refreshed.IsSuccess.Should().BeTrue();
        refreshed.Value.Read.QueryId.Should().Be(original.Read.QueryId);
        var card = refreshed.Value.Block.Should().BeOfType<HabitListCard>().Subject;
        card.Scope.Should().Be("date");
        card.Date.Should().Be(_day);
        var stored = JsonSerializer.SerializeToElement(card.Items.Single(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        stored.GetProperty("isSkippedOnDate").GetBoolean().Should().BeTrue();
        card.Items.Single().Status.Should().Be("none");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"language\":\"en\"}")]
    public async Task RetrospectiveUsesProfileLanguageAndDoesNotReuseEnglishCache(string arguments)
    {
        var user = User.Create("Test", "test@example.com").Value;
        user.GrantLifetimePro();
        user.SetLanguage("en");
        _users.GetByIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(user);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, "Read", Orbit.Domain.Enums.FrequencyUnit.Day, 1, _day)).Value;
        habit.Log(_day);
        var habits = Substitute.For<IGenericRepository<Habit>>();
        habits.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(new[] { habit });
        var narratives = Substitute.For<IRetrospectiveService>();
        narratives.GenerateRetrospectiveAsync(Arg.Any<List<Habit>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(),
            "week", Arg.Any<string>(), Arg.Any<CancellationToken>(), 1).Returns(call => Result.Success(
                new RetrospectiveNarrative(call.ArgAt<string>(4) == "pt-BR" ? "Você leu." : "You read.", "", "", "")));
        using var pipeline = Pipeline(services => services.AddSingleton(habits).AddSingleton(narratives), user);
        var tool = new GetRetrospectiveTool(pipeline.Mediator, _dates);
        var executor = Executor(tool);
        var english = await executor.ExecuteAsync(new(_userId, tool.Name, Json(arguments),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        english.Operation.ReadBlock!.Block.Should().BeOfType<PeriodInsightCard>()
            .Which.Narrative.Highlights.Should().Be("You read.");

        user.SetLanguage("pt-BR");
        var portuguese = await executor.ExecuteAsync(new(_userId, tool.Name, Json(arguments),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);

        portuguese.Operation.ReadBlock!.Block.Should().BeOfType<PeriodInsightCard>()
            .Which.Narrative.Highlights.Should().Be("Você leu.");
        portuguese.Operation.ReadBlock.Read.Scope.GetProperty("language").GetString().Should().Be("pt-BR");
        english.Operation.Payload.Should().BeOfType<RetrospectiveResponse>().Which.FromCache.Should().BeFalse();
        portuguese.Operation.Payload.Should().BeOfType<RetrospectiveResponse>().Which.FromCache.Should().BeFalse();
        var cached = await executor.ExecuteAsync(new(_userId, tool.Name, Json(arguments),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        cached.Operation.Payload.Should().BeOfType<RetrospectiveResponse>().Which.FromCache.Should().BeTrue();
        await narratives.Received(1).GenerateRetrospectiveAsync(Arg.Any<List<Habit>>(), Arg.Any<DateOnly>(),
            Arg.Any<DateOnly>(), "week", "pt-BR", Arg.Any<CancellationToken>(), 1);
    }

    [Theory]
    [InlineData("get_daily_summary")]
    [InlineData("get_retrospective")]
    public async Task NarrativeScopeUsesCurrentProfileLanguageEvenWhenReplayed(string tool)
    {
        var user = User.Create("Test", "test@example.com").Value;
        user.SetLanguage("pt-BR");
        _users.GetByIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(user);

        var scope = (await _blocks.ResolveAsync(tool, Json("{\"language\":\"en\"}"), _userId, default)).Value;

        scope.GetProperty("language").GetString().Should().Be("pt-BR");
        user.SetLanguage("en");
        (await _blocks.ResolveAsync(tool, scope, _userId, default)).Value
            .GetProperty("language").GetString().Should().Be("en");
    }

    [Fact]
    public async Task RollingDatesResolveOnceAndCalendarUsesAccountZone()
    {
        var original = (await _blocks.ResolveAsync("query_habits", Json("{\"date\":\"today\",\"is_completed\":true}"), _userId, default)).Value;
        _dates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_day.AddDays(1));
        var replay = (await _blocks.ResolveAsync("query_habits", original, _userId, default)).Value;
        replay.GetRawText().Should().Be(original.GetRawText());
        replay.GetProperty("date").GetString().Should().Be("2026-04-01");
        replay.GetProperty("include_overdue").GetBoolean().Should().BeTrue();
        var calendar = (await _blocks.ResolveAsync("get_calendar_overview", Json("{\"date_from\":\"2026-04-01\"}"), _userId, default)).Value;
        calendar.GetProperty("window_from_utc").GetString().Should().StartWith("2026-04-01T03:00:00");
        calendar.GetProperty("window_to_utc").GetString().Should().StartWith("2026-04-02T03:00:00");
    }

    [Theory]
    [InlineData("2026-11-06T15:00:00", "2026-11-06T15:00:00.0000000Z")]
    [InlineData("2026-11-06", "2026-11-06T00:00:00.0000000Z")]
    [InlineData("2026-11-06T15:00:00-03:00", "2026-11-06T18:00:00.0000000Z")]
    [InlineData("2026-11-06T15:00:00Z", "2026-11-06T15:00:00.0000000Z")]
    [InlineData("2026-11-06T15:00:00.0000000Z", "2026-11-06T15:00:00.0000000Z")]
    public async Task CalendarScopeWritesEachAcceptedModelWindowAsUtcRoundTrip(string sent, string expected)
    {
        var scope = (await _blocks.ResolveAsync("get_calendar_overview",
            JsonSerializer.SerializeToElement(new { window_from_utc = sent, window_to_utc = "2026-11-08T00:00:00+02:00" }), _userId, default)).Value;

        scope.GetProperty("window_from_utc").GetString().Should().Be(expected);
        scope.GetProperty("window_to_utc").GetString().Should().Be("2026-11-07T22:00:00.0000000Z");
        var replay = (await _blocks.ResolveAsync("get_calendar_overview", scope, _userId, default)).Value;
        replay.GetProperty("window_from_utc").GetString().Should().Be(expected);
    }

    [Fact]
    public async Task CalendarScopeReplacesAnUnparseableModelWindowWithTheDefaultWindow()
    {
        var dated = (await _blocks.ResolveAsync("get_calendar_overview",
            Json("""{"date_from":"2026-04-01","date_to":"2026-04-02","window_from_utc":"soon","window_to_utc":17}"""), _userId, default)).Value;
        dated.GetProperty("window_from_utc").GetString().Should().Be("2026-04-01T03:00:00.0000000Z");
        dated.GetProperty("window_to_utc").GetString().Should().Be("2026-04-03T03:00:00.0000000Z");

        var beforeAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        var open = (await _blocks.ResolveAsync("get_calendar_overview",
            Json("""{"window_from_utc":"next week","window_to_utc":"2026-11-08T00:00:00Z"}"""), _userId, default)).Value;
        var fromAtUtc = DateTime.Parse(open.GetProperty("window_from_utc").GetString()!, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind);
        fromAtUtc.Kind.Should().Be(DateTimeKind.Utc);
        fromAtUtc.Should().BeOnOrAfter(beforeAtUtc).And.BeOnOrBefore(TimeProvider.System.GetUtcNow().UtcDateTime);
        open.GetProperty("window_to_utc").GetString().Should().Be("2026-11-08T00:00:00.0000000Z");
    }

    [Fact]
    public async Task CalendarScopeKeepsTheApiFilledDefaultAndDateWindows()
    {
        var single = (await _blocks.ResolveAsync("get_calendar_overview", Json("""{"date_from":"2026-04-01"}"""), _userId, default)).Value;
        single.GetProperty("window_from_utc").GetString().Should().Be("2026-04-01T03:00:00.0000000Z");
        single.GetProperty("window_to_utc").GetString().Should().Be("2026-04-02T03:00:00.0000000Z");
        var ranged = (await _blocks.ResolveAsync("get_calendar_overview", Json("""{"date_to":"2026-04-03"}"""), _userId, default)).Value;
        ranged.GetProperty("date_from").GetString().Should().Be("2026-04-01");
        ranged.GetProperty("window_from_utc").GetString().Should().Be("2026-04-01T03:00:00.0000000Z");
        ranged.GetProperty("window_to_utc").GetString().Should().Be("2026-04-04T03:00:00.0000000Z");

        var beforeAtUtc = TimeProvider.System.GetUtcNow().UtcDateTime;
        var open = (await _blocks.ResolveAsync("get_calendar_overview", Json("{}"), _userId, default)).Value;
        var fromAtUtc = DateTime.Parse(open.GetProperty("window_from_utc").GetString()!, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind);
        var toAtUtc = DateTime.Parse(open.GetProperty("window_to_utc").GetString()!, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind);
        fromAtUtc.Kind.Should().Be(DateTimeKind.Utc);
        fromAtUtc.Should().BeOnOrAfter(beforeAtUtc);
        (toAtUtc - fromAtUtc).Should().Be(TimeSpan.FromDays(60));
        open.GetProperty("window_from_utc").GetString().Should().Be(fromAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task HistoryPagesUseActualDatedLogsAndRejectDeletedSourceCursor()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, "Read", null, null, _day)).Value;
        var rows = Enumerable.Range(0, 3).Select(i => HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id,
            _day.AddDays(i), 1, 1, DateTime.UnixEpoch)).ToList();
        var repo = Substitute.For<IGenericRepository<Habit>>();
        repo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(habit);
        var reader = Substitute.For<IHabitLogReader>();
        reader.ReadRangeLogsAsync(habit.Id, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(_ => rows.Where(l => !l.IsDeleted).ToList());
        using var pipeline = Pipeline(services => services.AddSingleton(repo).AddSingleton(reader));
        var tool = new GetHabitHistoryTool(pipeline.Mediator);
        var executor = Executor(tool);
        var args = JsonSerializer.SerializeToElement(new { habit_id = habit.Id, date_from = "2026-04-01", date_to = "2026-04-03", limit = 2 });
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, args, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, null), default);
        var read = initial.Operation.ReadBlock!;
        read.Read.Completeness.Should().Be("partial");
        read.Read.TotalCount.Should().Be(3);
        var card = read.Block.Should().BeOfType<RecordListCard>().Subject;
        card.Items.Select(i => i.LogDate).Should().Equal(_day.AddDays(2), _day.AddDays(1));
        card.Items.Should().OnlyContain(i => i.Value == 1);
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var page = await refresh.Handle(new(_userId, read.Read.NextCursor!, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true), Page: true), default);
        page.IsSuccess.Should().BeTrue();
        page.Value.Read.QueryId.Should().Be(read.Read.QueryId);
        page.Value.Block.Should().BeOfType<RecordListCard>().Which.Items.Single().LogDate.Should().Be(_day);
        rows[0].SoftDelete();
        var stale = await refresh.Handle(new(_userId, read.Read.NextCursor!, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true), Page: true), default);
        stale.ErrorCode.Should().Be("READ_QUERY_STALE");
        var updated = await refresh.Handle(new(_userId, read.Read.RefreshToken, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true)), default);
        updated.IsSuccess.Should().BeTrue();
        updated.Value.Read.Revision.Should().NotBe(read.Read.Revision);
        updated.Value.Read.TotalCount.Should().Be(2);
        updated.Value.Read.Scope.GetProperty("date_from").GetString().Should().Be("2026-04-01");
    }

    [Fact]
    public async Task RefreshRejectsCrossUserReplayTamperingAndRevokedScopes()
    {
        var tool = Substitute.For<IAiTool>();
        tool.Name.Returns("get_habit_history");
        tool.IsReadOnly.Returns(true);
        tool.GetParameterSchema().Returns(new { type = "object" });
        tool.ExecuteAsync(Arg.Any<JsonElement>(), _userId, Arg.Any<CancellationToken>())
            .Returns(new ToolResult(true, Payload: new HabitHistoryRead(0, [], "empty")));
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, Json("{}"), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, null), default);
        var token = initial.Operation.ReadBlock!.Read.RefreshToken;
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        (await refresh.Handle(new(Guid.NewGuid(), token, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true)), default)).ErrorCode.Should().Be("READ_QUERY_EXPIRED");
        (await refresh.Handle(new(_userId, token + "x", new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true)), default)).ErrorCode.Should().Be("READ_QUERY_EXPIRED");
        var revoked = await refresh.Handle(new(_userId, token, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true),
            AuthMethod: AgentAuthMethod.ApiKey, GrantedScopes: []), default);
        revoked.IsFailure.Should().BeTrue();
        await tool.Received(1).ExecuteAsync(Arg.Any<JsonElement>(), _userId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task NewKindsRequirePartsAndExplicitAdvertisement(bool supportsParts, bool advertises)
    {
        var metric = new PeriodHabitMetrics(new(_day, _day), 0, 0, 0, 0, null, 0, 0);
        var payload = new PeriodAnalyticsResponse(new("positiveLogRecords", "records", 0, metric, new("day", [])), null, "zero");
        var read = _blocks.Capture("get_period_analytics", Json("{}"), _userId, payload)!;
        var executor = Substitute.For<IAgentOperationExecutor>();
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var result = await refresh.Handle(new(_userId, read.Read.RefreshToken,
            new(SupportsParts: supportsParts, PartKinds: advertises ? ["periodTotal"] : [])), default);
        result.IsFailure.Should().BeTrue();
        await executor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Fact]
    public async Task NarrativeRefreshNeverCallsNarrativeGeneratorAndKeepsOriginalDates()
    {
        var summaries = Substitute.For<ISummaryService>();
        using var pipeline = Pipeline(services => services.AddSingleton(summaries));
        pipeline.Habits.Add(Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, "Read", null, null, _day)).Value);
        var tool = new GetDailySummaryTool(pipeline.Mediator, _dates);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, Json("{}"), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, null), default);
        initial.Operation.ReadBlock!.Block.Should().BeOfType<DaySummaryCard>().Which.Due.Should().Be(1);
        _dates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_day.AddDays(100));
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var result = await refresh.Handle(new(_userId, initial.Operation.ReadBlock!.Read.RefreshToken,
            new(SupportsDaySummaryCard: true)), default);
        result.IsSuccess.Should().BeTrue();
        result.Value.Block.Should().BeOfType<DaySummaryCard>().Which.Should().Match<DaySummaryCard>(c => c.Date == _day && c.Due == 1);
        await summaries.DidNotReceiveWithAnyArgs().GenerateSummaryAsync(default!, default!, default);
    }


    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RefreshRechecksSubtypeSupportAndKeepsAbsoluteDay(bool history, bool supports)
    {
        var args = history ? Json("{\"date_from\":\"2026-04-01\",\"date_to\":\"2026-04-02\"}")
            : Json("{\"date\":\"2026-04-01\"}");
        object payload = history ? new HabitHistoryRead(0, [], "revision") : new HabitListCard("date", [], _day);
        var tool = Substitute.For<IAiTool>();
        tool.Name.Returns(history ? "get_habit_history" : "query_habits");
        tool.IsReadOnly.Returns(true);
        tool.GetParameterSchema().Returns(new { type = "object" });
        tool.ExecuteAsync(Arg.Any<JsonElement>(), _userId, Arg.Any<CancellationToken>())
            .Returns(new ToolResult(true, Payload: payload));
        var executor = Executor(tool);
        var read = _blocks.Capture(tool.Name, args, _userId, payload)!;
        _dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(_day.AddDays(1));
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var result = await refresh.Handle(new(_userId, read.Read.RefreshToken, new(SupportsHabitListCard: true,
            SupportsRecordListCard: true, SupportsDatedHabitListCard: supports, SupportsHabitHistoryCard: supports)), default);
        result.IsSuccess.Should().Be(supports);
        if (supports)
            result.Value.Read.Scope.GetProperty(history ? "date_from" : "date").GetString().Should().Be("2026-04-01");
        else
            result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorMessages.NoPermission.Code);
    }

    [Fact]
    public async Task MetricsRefreshPinsLegacyRollingRatesAndTracksAccountSettings()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, "Read", Orbit.Domain.Enums.FrequencyUnit.Day, 1, _day)).Value;
        habit.Log(_day);
        var habits = Substitute.For<IGenericRepository<Habit>>();
        habits.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(habit);
        var user = User.Create("Test", "test@example.com").Value;
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(user);
        using var pipeline = Pipeline(services => services.AddSingleton(habits).AddSingleton(users));
        var tool = new GetHabitMetricsTool(pipeline.Mediator);
        var executor = Executor(tool);
        var first = await executor.ExecuteAsync(new(_userId, tool.Name,
            JsonSerializer.SerializeToElement(new { habit_id = habit.Id }), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        var read = first.Operation.ReadBlock!;
        var original = (MetricsCard)read.Block;
        _dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(_day.AddDays(40));
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var result = await refresh.Handle(new(_userId, read.Read.RefreshToken, new(SupportsMetricsCard: true)), default);
        result.IsSuccess.Should().BeTrue();
        var refreshed = (MetricsCard)result.Value.Block;
        refreshed.WeeklyCompletionRate.Should().Be(original.WeeklyCompletionRate);
        refreshed.MonthlyCompletionRate.Should().Be(original.MonthlyCompletionRate);
        refreshed.PeriodMetrics.Should().BeEquivalentTo(original.PeriodMetrics);
        user.SetTimeZone("Pacific/Auckland").IsSuccess.Should().BeTrue();
        var changed = await refresh.Handle(new(_userId, read.Read.RefreshToken, new(SupportsMetricsCard: true)), default);
        changed.Value.Read.Revision.Should().NotBe(read.Read.Revision);
    }

    [Fact]
    public async Task CalendarDisconnectedCarriesSyncStateAndRecovery()
    {
        var googleTokens = Substitute.For<IGoogleTokenService>();
        googleTokens.GetValidAccessTokenAsync(Arg.Any<User>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        using var pipeline = Pipeline(services => services.AddSingleton(googleTokens));
        var tool = new GetCalendarOverviewTool(pipeline.Mediator);
        var result = await Executor(tool).ExecuteAsync(new(_userId, tool.Name, Json("{}"),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        var read = result.Operation.ReadBlock!;
        read.Read.Completeness.Should().Be("partial");
        read.Read.Recovery.Should().Be("reconnect");
        var card = read.Block.Should().BeOfType<CalendarCard>().Subject;
        card.Events.Should().BeEmpty();
        card.Sync!.HasGoogleConnection.Should().BeFalse();
    }

    [Fact]
    public void TokensExpireAndRefreshContractsSerializeDeclaredBlockTypes()
    {
        var ticket = new ReadQueryTicket(_userId, Guid.NewGuid(), "get_period_analytics", Json("{}"), "periodTotal", "zero", DateTime.UnixEpoch);
        _tokens.Read(_tokens.Issue(ticket), _userId).Should().BeNull();
        var metric = new PeriodHabitMetrics(new(_day, _day), 0, 0, 0, 0, null, 0, 0);
        var read = _blocks.Capture("get_period_analytics", Json("{}"), _userId,
            new PeriodAnalyticsResponse(new("positiveLogRecords", "records", 0, metric, new("day", [])), null, "zero"))!;
        var response = JsonSerializer.SerializeToElement(ReadBlockRefreshResponse.From(read), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        response.GetProperty("block").TryGetProperty("$type", out _).Should().BeFalse();
        response.GetProperty("block").GetProperty("metric").GetString().Should().Be("positiveLogRecords");
        response.GetProperty("block").GetProperty("metrics").GetProperty("completionRate").ValueKind.Should().Be(JsonValueKind.Null);
        var invalid = () => new Orbit.Application.Calendar.Services.CalendarReadWindow(DateTime.UnixEpoch, DateTime.UnixEpoch);
        invalid.Should().Throw<ArgumentException>();
    }


    [Fact]
    public async Task KeyRefreshPreservesTheStepUpBoundary()
    {
        using var pipeline = Pipeline();
        var tool = new GetApiKeysTool(pipeline.Mediator);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, Json("{}"), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        pipeline.ApiKeys.Add(ApiKey.Create(_userId, "CLI").Value.Entity);
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        (await refresh.Handle(new(_userId, initial.Operation.ReadBlock!.Read.RefreshToken, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true)), default)).Value.Read.TotalCount.Should().Be(1);
        pipeline.AppConfig.GetAsync(AppConfigKeys.RequireApiKeyCreationStepUp, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(true);
        var result = await refresh.Handle(new(_userId, initial.Operation.ReadBlock!.Read.RefreshToken, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true)), default);
        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorMessages.ApiKeyCreationChallengeRequired.Code);
    }

    [Fact]
    public async Task FailedRefreshKeepsTheOriginalQueryRecoverable()
    {
        var tool = Substitute.For<IAiTool>();
        tool.Name.Returns("get_habit_history"); tool.IsReadOnly.Returns(true);
        tool.GetParameterSchema().Returns(new { type = "object" });
        tool.ExecuteAsync(Arg.Any<JsonElement>(), _userId, Arg.Any<CancellationToken>())
            .Returns(new ToolResult(true, Payload: new HabitHistoryRead(0, [], "empty")));
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, Json("{\"date_from\":\"2026-04-01\",\"date_to\":\"2026-04-02\"}"), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        var read = initial.Operation.ReadBlock!.Read;
        tool.ExecuteAsync(Arg.Any<JsonElement>(), _userId, Arg.Any<CancellationToken>()).Returns(new ToolResult(false, Error: "Source unavailable"));
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var failed = await refresh.Handle(new(_userId, read.RefreshToken, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true)), default);
        failed.ErrorCode.Should().Be("READ_QUERY_REFRESH_FAILED");
        _tokens.Read(read.RefreshToken, _userId)!.Arguments.GetProperty("date_from").GetString().Should().Be("2026-04-01");
        tool.ExecuteAsync(Arg.Any<JsonElement>(), _userId, Arg.Any<CancellationToken>()).Returns(new ToolResult(true, Payload: new HabitHistoryRead(0, [], "empty")));
        var retried = await refresh.Handle(new(_userId, read.RefreshToken, new(SupportsRecordListCard: true, SupportsHabitHistoryCard: true)), default);
        retried.IsSuccess.Should().BeTrue();
        retried.Value.Read.QueryId.Should().Be(read.QueryId);
    }


    [Fact]
    public async Task CalendarRefreshCarriesQueriedCollectionsAndRetainsSuggestionScope()
    {
        var user = ProUser();
        user.SetGoogleTokens("access", "refresh", DateTime.UtcNow.AddHours(1));
        var item = new Orbit.Application.Calendar.Queries.CalendarEventItem("event", "Appointment", null,
            "2026-04-01", null, null, false, null, [], CalendarId: "calendar");
        var suggestionId = Guid.NewGuid();
        var calendar = new Orbit.Application.Calendar.Queries.UserCalendarItem("calendar", "Main", "owner", true, null, true);
        var suggestions = Substitute.For<IGenericRepository<GoogleCalendarSyncSuggestion>>();
        suggestions.ProjectAsync(Arg.Any<Expression<Func<GoogleCalendarSyncSuggestion, bool>>>(),
            Arg.Any<Func<IQueryable<GoogleCalendarSyncSuggestion>, IQueryable<Orbit.Application.Calendar.Queries.CalendarSuggestionRead>>>(),
            Arg.Any<CancellationToken>()).Returns([
                new(suggestionId, item.Id, Orbit.Application.Calendar.StoredCalendarEventJson.Serialize(item), DateTime.UnixEpoch, DateTime.UnixEpoch),
                new(Guid.NewGuid(), "later", Orbit.Application.Calendar.StoredCalendarEventJson.Serialize(item with { Id = "later", StartDate = "2026-04-05" }), DateTime.UnixEpoch, DateTime.UnixEpoch),
                new(Guid.NewGuid(), "other", Orbit.Application.Calendar.StoredCalendarEventJson.Serialize(item with { Id = "other", CalendarId = "other" }), DateTime.UnixEpoch, DateTime.UnixEpoch)]);
        using var pipeline = Pipeline(services => services.AddSingleton(suggestions), user);
        pipeline.Calendar.FetchAsync(default!, default, default, default, default).ReturnsForAnyArgs([item]);
        pipeline.Calendar.ListCalendarsAsync(default!, default)
            .ReturnsForAnyArgs([new Orbit.Application.Calendar.Services.CalendarListItem("calendar", "Main", "owner", true, null, true)]);
        var tool = new GetCalendarOverviewTool(pipeline.Mediator);
        var executor = Executor(tool);
        var args = Json("{\"date_from\":\"2026-04-01\",\"date_to\":\"2026-04-02\",\"calendar_ids\":[\"calendar\"]}");
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, args, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        var read = initial.Operation.ReadBlock!;
        var card = read.Block.Should().BeOfType<CalendarCard>().Subject;
        card.Suggestions.Should().ContainSingle().Which.Id.Should().Be(suggestionId);
        card.Calendars.Should().ContainSingle().Which.Should().Be(calendar);
        _dates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_day.AddDays(10));
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var refreshed = await refresh.Handle(new(_userId, read.Read.RefreshToken, new(SupportsCalendarCard: true)), default);
        refreshed.IsSuccess.Should().BeTrue();
        refreshed.Value.Block.Should().BeOfType<CalendarCard>().Which.Suggestions.Should().ContainSingle().Which.Id.Should().Be(suggestionId);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    [InlineData("en", true)]
    [InlineData("pt-BR", true)]
    public async Task HabitMonth_RefreshRetainsAbsolutePeriodAcrossLocalMonthBoundary(string language, bool legacy = false)
    {
        using var pipeline = Pipeline();
        pipeline.Habits.Add(Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, "April", null, null, new DateOnly(2026, 4, 15))).Value);
        pipeline.Habits.Add(Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, "May", null, null, new DateOnly(2026, 5, 15))).Value);
        var tool = new GetHabitMonthTool(pipeline.Mediator);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name,
            JsonSerializer.SerializeToElement(new { window = "month", language }), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        var read = initial.Operation.ReadBlock!;
        read.Kind.Should().Be("habitMonth");
        read.Read.Scope.GetProperty("date_from").GetString().Should().Be("2026-04-01");
        read.Read.Scope.GetProperty("date_to").GetString().Should().Be("2026-04-30");
        var month = read.Block.Should().BeOfType<HabitMonthCard>().Subject;
        month.Read.Should().Be(read.Read);
        HabitMonthReadBlockRefreshResponse.From(read).Block.Should().BeSameAs(month);
        var token = read.Read.RefreshToken;
        if (legacy)
        {
            var ticket = _tokens.Read(token, _userId)!;
            var args = System.Text.Json.Nodes.JsonNode.Parse(ticket.Arguments.GetRawText())!.AsObject();
            args.Remove("window");
            token = _tokens.Issue(ticket with { Arguments = JsonSerializer.SerializeToElement(args) });
        }
        _dates.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 5, 1));
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var refreshed = await refresh.Handle(new(_userId, token,
            new(SupportsParts: true, PartKinds: ["habitMonth"]), HabitMonthOnly: true), default);
        refreshed.IsSuccess.Should().BeTrue();
        refreshed.Value.Read.QueryId.Should().Be(read.Read.QueryId);
        refreshed.Value.Read.Scope.GetProperty("date_from").GetString().Should().Be("2026-04-01");
        refreshed.Value.Read.Scope.GetProperty("date_to").GetString().Should().Be("2026-04-30");
        refreshed.Value.Block.Should().BeOfType<HabitMonthCard>().Which.Calendar.Habits.Should().ContainSingle(item => item.Title == "April");
        _dates.ClearReceivedCalls();
        var denied = await refresh.Handle(new(_userId, read.Read.RefreshToken,
            new(SupportsParts: true, PartKinds: ["calendar"], SupportsCalendarCard: true), HabitMonthOnly: true), default);
        denied.ErrorCode.Should().Be(Orbit.Application.Common.ErrorMessages.NoPermission.Code);
        _dates.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HabitMonthRefresh_RejectsOtherContractsBeforeReadingSources(bool gamification)
    {
        using var pipeline = Pipeline();
        var tool = new GetHabitMonthTool(pipeline.Mediator);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, Json("{\"window\":\"month\"}"),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        _dates.ClearReceivedCalls();
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);

        var result = await refresh.Handle(new(_userId, initial.Operation.ReadBlock!.Read.RefreshToken,
            new(SupportsParts: true, PartKinds: ["habitMonth", "gamification"]), GamificationOnly: gamification), default);

        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorMessages.NoPermission.Code);
        _dates.ReceivedCalls().Should().BeEmpty();
    }

    private AgentOperationExecutor Executor(IAiTool tool) => CreateExecutor(tool, _blocks);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HabitMonthRefresh_RejectsGamificationAndStreakTokens(bool gamification)
    {
        using var pipeline = Pipeline();
        var tool = new GetGamificationOverviewTool(pipeline.Mediator);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, JsonSerializer.SerializeToElement(new
        { include_profile = true, include_achievements = false, include_streak = !gamification }),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        _users.ClearReceivedCalls();
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);

        var result = await refresh.Handle(new(_userId, initial.Operation.ReadBlock!.Read.RefreshToken,
            new(SupportsParts: true, PartKinds: ["habitMonth", "gamification", "streak"], SupportsStreakCard: true),
            HabitMonthOnly: true), default);

        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorMessages.NoPermission.Code);
        _users.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, false, false)]
    public void RefreshValidator_RejectsPagingForDedicatedContractsAndOverlappingContracts(
        bool habitMonth, bool gamification, bool page, bool valid)
    {
        var validator = new Orbit.Application.Chat.Validators.RefreshReadBlockQueryValidator();

        validator.Validate(new RefreshReadBlockQuery(_userId, "token", null,
            Page: page, GamificationOnly: gamification, HabitMonthOnly: habitMonth)).IsValid.Should().Be(valid);
    }

    [Theory]
    [InlineData(true, false, false, "gamification")]
    [InlineData(false, true, false, "gamification")]
    [InlineData(false, false, true, "gamification")]
    [InlineData(true, true, false, "gamification")]
    [InlineData(false, true, true, "gamification")]
    [InlineData(true, false, true, "streak")]
    [InlineData(true, true, true, "streak")]
    [InlineData(false, false, false, null)]
    public async Task GamificationIncludes_ProjectOnlyFetchedSourcesAndRefreshTheOriginalQuery(
        bool profile, bool achievements, bool streak, string? kind)
    {
        using var pipeline = Pipeline();
        var tool = new GetGamificationOverviewTool(pipeline.Mediator);
        var executor = Executor(tool);
        var args = JsonSerializer.SerializeToElement(new
        {
            include_profile = profile,
            include_achievements = achievements,
            include_streak = streak
        });
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, args, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        initial.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        if (kind is null)
        {
            initial.Operation.ReadBlock.Should().BeNull("no source was requested");
            _users.ReceivedCalls().Should().BeEmpty();
            return;
        }

        var read = initial.Operation.ReadBlock;
        read.Should().NotBeNull("each nonempty successful gamification read needs an accurate projection");
        read!.Kind.Should().Be(kind);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var wire = kind == "gamification"
            ? JsonSerializer.SerializeToElement(GamificationReadBlockRefreshResponse.From(read), options)
            : JsonSerializer.SerializeToElement(ReadBlockRefreshResponse.From(read), options);
        var state = wire.GetProperty("block").GetProperty("state");
        (state.GetProperty("profile").ValueKind != JsonValueKind.Null).Should().Be(profile);
        if (profile)
        {
            state.GetProperty("profile").GetProperty("level").GetInt32().Should().Be(3);
            (state.GetProperty("profile").GetProperty("achievements").GetArrayLength() == 0).Should().Be(achievements);
        }
        (state.GetProperty("achievements").ValueKind != JsonValueKind.Null).Should().Be(achievements);
        (state.GetProperty("streak").ValueKind != JsonValueKind.Null).Should().Be(streak);
        wire.GetProperty("block").TryGetProperty("$type", out _).Should().BeFalse();
        read.Read.Scope.GetProperty("as_of").GetString().Should().Be(_day.ToString("yyyy-MM-dd"));
        read.Read.Scope.GetProperty("include_profile").GetBoolean().Should().Be(profile);
        read.Read.Scope.GetProperty("include_achievements").GetBoolean().Should().Be(achievements);
        read.Read.Scope.GetProperty("include_streak").GetBoolean().Should().Be(streak);
        ReadBlockTelemetry.Describe(read.Block).Read.Should().Be(read.Read);

        _dates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_day.AddDays(10));
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);
        var result = await refresh.Handle(new(_userId, read.Read.RefreshToken,
            new(SupportsParts: true, PartKinds: [kind], SupportsStreakCard: true), GamificationOnly: kind == "gamification"), default);
        result.IsSuccess.Should().BeTrue();
        result.Value.Kind.Should().Be(kind);
        result.Value.Read.QueryId.Should().Be(read.Read.QueryId);
        result.Value.Read.Scope.GetProperty("as_of").GetString().Should().Be(_day.ToString("yyyy-MM-dd"));
        result.Value.Read.Scope.GetProperty("include_profile").GetBoolean().Should().Be(profile);
        result.Value.Read.Scope.GetProperty("include_achievements").GetBoolean().Should().Be(achievements);
        result.Value.Read.Scope.GetProperty("include_streak").GetBoolean().Should().Be(streak);
        var refreshed = kind == "gamification"
            ? JsonSerializer.SerializeToElement(GamificationReadBlockRefreshResponse.From(result.Value), options)
            : JsonSerializer.SerializeToElement(ReadBlockRefreshResponse.From(result.Value), options);
        refreshed.GetProperty("block").GetProperty("state").GetRawText().Should().Be(state.GetRawText());
        await _users.Received((profile ? 2 : 0) + (achievements ? 2 : 0) + (streak ? 2 : 0))
            .GetByIdAsync(_userId, Arg.Any<CancellationToken>());
        await pipeline.Streaks.Received(streak ? 2 : 0).CalculateAtAsync(_userId, _day, Arg.Any<CancellationToken>());
        await pipeline.UnitOfWork.DidNotReceive().ExecuteInTransactionAsync(
            Arg.Any<Func<CancellationToken, Task<IReadOnlyList<string>>>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task GamificationRefresh_RequiresPartsKindAndEnabledStatusBlocks(bool parts, bool advertisesKind, bool disabled)
    {
        using var pipeline = Pipeline();
        var tool = new GetGamificationOverviewTool(pipeline.Mediator);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name,
            Json("""{"include_profile":false,"include_achievements":true,"include_streak":false}"""), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        initial.Operation.ReadBlock.Should().NotBeNull();
        _users.ClearReceivedCalls();
        _flags.GetEnabledKeysForUserAsync(_userId, Arg.Any<CancellationToken>()).Returns(disabled
            ? [Orbit.Application.Common.FeatureFlagKeys.AiStatusBlocksDisabled] : Array.Empty<string>());
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);

        var result = await refresh.Handle(new(_userId, initial.Operation.ReadBlock!.Read.RefreshToken,
            new(SupportsParts: parts, PartKinds: advertisesKind ? ["gamification"] : ["streak"], SupportsStreakCard: true),
            GamificationOnly: true), default);

        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorMessages.NoPermission.Code);
        _users.ReceivedCalls().Should().BeEmpty("unsupported refreshes must be denied before reading sources");
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task GamificationRefresh_GenericContractRejectsTokenBeforeExecutingSources(bool profile, bool achievements, bool streak)
    {
        using var pipeline = Pipeline();
        var tool = new GetGamificationOverviewTool(pipeline.Mediator);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name, JsonSerializer.SerializeToElement(new
        { include_profile = profile, include_achievements = achievements, include_streak = streak }),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        _users.ClearReceivedCalls();
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);

        var result = await refresh.Handle(new(_userId, initial.Operation.ReadBlock!.Read.RefreshToken,
            new(SupportsParts: true, PartKinds: ["gamification"])), default);

        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorMessages.NoPermission.Code);
        _users.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GamificationRefresh_DedicatedContractRejectsStreakTokensAndPaging(bool page)
    {
        using var pipeline = Pipeline();
        var tool = new GetGamificationOverviewTool(pipeline.Mediator);
        var executor = Executor(tool);
        var initial = await executor.ExecuteAsync(new(_userId, tool.Name,
            JsonSerializer.SerializeToElement(new { include_profile = true, include_achievements = false, include_streak = !page }),
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);
        _users.ClearReceivedCalls();
        var refresh = new RefreshReadBlockQueryHandler(_tokens, executor, _blocks, _flags);

        var result = await refresh.Handle(new(_userId, initial.Operation.ReadBlock!.Read.RefreshToken,
            new(SupportsParts: true, PartKinds: ["gamification", "streak"], SupportsStreakCard: true),
            Page: page, GamificationOnly: true), default);

        result.ErrorCode.Should().Be(page ? "READ_QUERY_PAGE_INVALID" : Orbit.Application.Common.ErrorMessages.NoPermission.Code);
        _users.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void RefreshValidator_RejectsPagingOnlyForTheGamificationContract(bool gamification, bool page, bool valid)
    {
        var validator = new Orbit.Application.Chat.Validators.RefreshReadBlockQueryValidator();
        validator.Validate(new RefreshReadBlockQuery(_userId, "token", null, Page: page, GamificationOnly: gamification))
            .IsValid.Should().Be(valid);
    }

    [Fact]
    public async Task GamificationDefaults_KeepTheExistingCombinedStreakContract()
    {
        using var pipeline = Pipeline();
        var tool = new GetGamificationOverviewTool(pipeline.Mediator);
        var response = await Executor(tool).ExecuteAsync(new(_userId, tool.Name, Json("{}"), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt), default);

        response.Operation.ReadBlock!.Kind.Should().Be("streak");
        var card = response.Operation.ReadBlock.Block.Should().BeOfType<StreakCard>().Subject;
        card.CurrentStreak.Should().Be(5);
        card.Level.Should().Be(3);
        card.State!.Profile.Should().NotBeNull();
        card.State.Achievements.Should().NotBeNull();
        card.State.Streak.Should().NotBeNull();
    }

    private Tools.ChatToolPipeline Pipeline(Action<IServiceCollection>? configure = null, User? account = null)
    {
        account ??= ProUser();
        _users.GetByIdAsync(_userId, Arg.Any<CancellationToken>()).Returns(account);
        _users.FindAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<CancellationToken>()).Returns([account]);
        return new(services => { services.AddSingleton(_users).AddSingleton(_dates).AddSingleton(_flags); configure?.Invoke(services); });
    }

    private User ProUser() { var u = User.Create("Reader", "reader@example.test").Value; u.GrantLifetimePro(); u.AddXp(320); u.SetStreakState(5, 9, _day); return u; }

    internal static AgentOperationExecutor CreateExecutor(IAiTool tool, ReadBlockFactory blocks,
        IAgentTargetOwnershipService? ownership = null)
    {
        var catalog = new AgentCatalogService([tool]);
        var bridge = Substitute.For<IAgentStepUpAuthorizationBridge>();
        bridge.GetRequiredConfirmationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((AgentConfirmationRequirement?)null);
        var policy = Substitute.For<IAgentPolicyEvaluator>();
        policy.EvaluateAsync(Arg.Any<AgentPolicyEvaluationContext>()).Returns(c =>
        {
            var context = c.Arg<AgentPolicyEvaluationContext>();
            var capability = catalog.GetCapability(context.CapabilityId)!;
            return new AgentPolicyDecision(context.AuthMethod == AgentAuthMethod.ApiKey && !context.GrantedScopes.Contains(capability.Scope)
                ? AgentPolicyDecisionStatus.Denied : AgentPolicyDecisionStatus.Allowed, capability);
        });
        if (ownership is null)
        {
            ownership = Substitute.For<IAgentTargetOwnershipService>();
            ownership.GetDenialReasonAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        }
        return new(catalog, policy, Substitute.For<IAgentAuditService>(), ownership, bridge, new([tool]),
            Substitute.For<IPendingOperationChangePreviewer>(), Substitute.For<IPendingAgentOperationStore>(),
            Substitute.For<IUnitOfWork>(), NullLogger<AgentOperationExecutor>.Instance, blocks);
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
