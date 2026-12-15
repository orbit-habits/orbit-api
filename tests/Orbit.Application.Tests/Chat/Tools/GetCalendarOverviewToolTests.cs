using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.Calendar.Services;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

public class GetCalendarOverviewToolTests
{
    [Theory]
    [MemberData(nameof(OptionalParameterCases.Fields), typeof(GetCalendarOverviewTool), "", MemberType = typeof(OptionalParameterCases))]
    public async Task SyncGateFailure_KeepsEventsAndOmitsSyncRow(string field)
    {
        using var app = new ChatToolPipeline();
        var item = new CalendarEventItem("1", "Appointment", null, "2026-09-25", null, null,
            false, null, []);
        app.Calendar.FetchAsync(default!, default, default, default, default)
            .ReturnsForAnyArgs(_ =>
            {
                app.User.StartTrial(DateTime.UtcNow.AddDays(-1));
                return new List<CalendarEventItem> { item };
            });

        var result = await new GetCalendarOverviewTool(app.Mediator).ExecuteAsync(
            JsonDocument.Parse("{}").RootElement, app.User.Id, CancellationToken.None);

        result.Success.Should().BeTrue();
        var payload = result.Payload.Should().BeOfType<CalendarOverviewPayload>().Subject;
        payload.Events.Should().ContainSingle().Which.Should().Be(item);
        payload.AutoSyncState.Should().BeNull();
        app.User.StartTrial(DateTime.UtcNow.AddDays(7));
        var explicitNull = await new GetCalendarOverviewTool(app.Mediator).ExecuteAsync(JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { [field] = null }), app.User.Id, default);
        explicitNull.Should().BeEquivalentTo(result);
    }

    [Theory]
    [InlineData("2026-11-06T15:00:00", "2026-11-06T15:00:00.0000000Z")]
    [InlineData("2026-11-06", "2026-11-06T00:00:00.0000000Z")]
    [InlineData("2026-11-06T15:00:00-03:00", "2026-11-06T18:00:00.0000000Z")]
    [InlineData("2026-11-06T15:00:00.0000000Z", "2026-11-06T15:00:00.0000000Z")]
    [InlineData("soon", "2026-04-01T03:00:00.0000000Z")]
    public async Task ReadScopeCarriesExactlyTheWindowTheToolReads(string sent, string expected)
    {
        using var app = new ChatToolPipeline();
        CalendarReadWindow? read = null;
        app.Calendar.FetchAsync(default!, default, default, default, Arg.Do<CalendarReadWindow?>(w => read = w))
            .ReturnsForAnyArgs(new List<CalendarEventItem>());
        app.UserDates.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 4, 1));
        app.UserDates.GetUserTimeZoneAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo"));
        var blocks = new ReadBlockFactory(app.UserDates, Substitute.For<IReadQueryTokenService>(), app.Users);

        var scope = (await blocks.ResolveAsync("get_calendar_overview", JsonSerializer.SerializeToElement(
            new { date_from = "2026-04-01", date_to = "2026-11-10", window_from_utc = sent }), app.User.Id, default)).Value;
        (await new GetCalendarOverviewTool(app.Mediator).ExecuteAsync(scope, app.User.Id, default)).Success.Should().BeTrue();

        read.Should().NotBeNull();
        read!.FromAtUtc.Kind.Should().Be(DateTimeKind.Utc);
        read.FromAtUtc.ToString("O", CultureInfo.InvariantCulture).Should().Be(expected);
        scope.GetProperty("window_from_utc").GetString().Should().Be(expected);
        scope.GetProperty("window_to_utc").GetString().Should().Be(read.ToAtUtc.ToString("O", CultureInfo.InvariantCulture));
    }
}
