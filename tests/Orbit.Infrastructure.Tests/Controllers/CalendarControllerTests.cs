using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.Middleware;
using Orbit.Application.Calendar.Commands;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.Calendar.Services;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class CalendarControllerTests : IDisposable
{
    private readonly User _user = User.Create("Person", "calendar@example.com").Value;
    private readonly IGenericRepository<Habit> _habits = Substitute.For<IGenericRepository<Habit>>();
    private readonly IGenericRepository<GoogleCalendarSyncSuggestion> _suggestions =
        Substitute.For<IGenericRepository<GoogleCalendarSyncSuggestion>>();
    private readonly IGoogleTokenService _tokens = Substitute.For<IGoogleTokenService>();
    private readonly ICalendarEventFetcher _fetcher = Substitute.For<ICalendarEventFetcher>();
    private readonly ICalendarSyncLock _syncLock = Substitute.For<ICalendarSyncLock>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ServiceProvider _services;
    private readonly CalendarController _controller;

    public CalendarControllerTests()
    {
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(_user.Id, Arg.Any<CancellationToken>()).Returns(_user);
        users.FindOneTrackedAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(),
            Arg.Any<CancellationToken>()).Returns(call => call.Arg<Expression<Func<User, bool>>>().Compile()(_user) ? _user : null);
        _unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        _tokens.GetValidAccessTokenAsync(_user, Arg.Any<CancellationToken>()).Returns((string?)null);
        OfferEvents();
        _services = RealMediator.Create(ports => ports
            .AddSingleton(users)
            .AddSingleton(_habits)
            .AddSingleton(_suggestions)
            .AddSingleton(Substitute.For<IGenericRepository<Notification>>())
            .AddSingleton(_tokens)
            .AddSingleton(_fetcher)
            .AddSingleton(_syncLock)
            .AddSingleton(_unitOfWork)
            .AddSingleton(Substitute.For<IAppConfigService>())
            .AddSingleton(Substitute.For<IUserDateService>())
            .AddSingleton(Substitute.For<IFeatureFlagService>())
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IPayGateService, PayGateService>()
            .AddSingleton<GetCalendarEventsRepositories>()
            .AddSingleton<CalendarAutoSyncDependencies>());
        _controller = new CalendarController(RealMediator.Of(_services), Substitute.For<ILogger<CalendarController>>());
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _user.Id.ToString())], "Test"));
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } };
    }

    public void Dispose() => _services.Dispose();

    private void EndTrial() => _user.StartTrial(DateTime.UtcNow.AddDays(-1));

    private void ConnectGoogle()
    {
        _user.SetGoogleTokens("access", "refresh", DateTime.UtcNow.AddHours(1));
        _tokens.GetValidAccessTokenAsync(_user, Arg.Any<CancellationToken>()).Returns("access");
    }

    private Habit StoreImportedHabitAndOfferTwoEvents()
    {
        ConnectGoogle();
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _user.Id, "Imported", FrequencyUnit.Day, 1,
            new DateOnly(2026, 4, 3))).Value;
        habit.SetGoogleEventId("imported-event");
        _habits.ProjectAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<ImportedCalendarHabit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IQueryable<Habit>, IQueryable<ImportedCalendarHabit>>>()(
                new[] { habit }.AsQueryable().Where(call.Arg<Expression<Func<Habit, bool>>>())).ToList());
        OfferEvents(Event("new-event"), Event("imported-event"));
        return habit;
    }

    private void OfferEvents(params CalendarEventItem[] events) => _fetcher.FetchAsync(Arg.Any<string>(),
        Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<DateTime?>(), Arg.Any<CancellationToken>(),
        Arg.Any<CalendarReadWindow?>()).Returns(events.ToList());

    private static CalendarEventItem Event(string id) => new(id, id, null, "2026-04-03", null, null, false, null, []);

    private static T Body<T>(IActionResult result) => result.Should().BeOfType<OkObjectResult>().Which.Value
        .Should().BeOfType<T>().Subject;

    private static void ShouldFail(IActionResult result, int status, string errorCode)
    {
        var failure = result.Should().BeAssignableTo<ObjectResult>().Subject;
        failure.StatusCode.Should().Be(status);
        failure.Value.Should().BeOfType<ErrorResponse>().Which.ErrorCode.Should().Be(errorCode);
    }

    [Fact]
    public async Task GetEvents_Success_ReturnsOkAndDoesNotTriggerAutoSync()
    {
        StoreImportedHabitAndOfferTwoEvents();

        var result = await _controller.GetEvents(CancellationToken.None);

        Body<List<CalendarEventItem>>(result).Should().ContainSingle().Which.Id.Should().Be("new-event");
        _syncLock.ReceivedCalls().Should().BeEmpty();
        _user.GoogleCalendarLastSyncedAt.Should().BeNull();
    }

    [Fact]
    public async Task GetEvents_IncludeImported_ForwardsTheOptIn()
    {
        var habit = StoreImportedHabitAndOfferTwoEvents();

        var result = await _controller.GetEvents(CancellationToken.None, includeImported: true);

        var events = Body<List<CalendarEventItem>>(result);
        events.Select(item => item.Id).Should().Equal("new-event", "imported-event");
        events[1].IsImported.Should().BeTrue();
        events[1].ImportedHabitId.Should().Be(habit.Id);
    }

    [Fact]
    public async Task GetEvents_NotConnected_ReturnsBadRequest()
    {
        var result = await _controller.GetEvents(CancellationToken.None);

        ShouldFail(result, StatusCodes.Status400BadRequest, ErrorCodes.CalendarNotConnected);
    }

    [Fact]
    public async Task DismissImport_Success_ReturnsNoContent()
    {
        var result = await _controller.DismissImport(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        _user.HasImportedCalendar.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DismissImport_UnknownUser_ReturnsNotFound()
    {
        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "Test"));

        var result = await _controller.DismissImport(CancellationToken.None);

        ShouldFail(result, StatusCodes.Status404NotFound, ErrorCodes.UserNotFound);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetAutoSyncState_Success_ReturnsOk()
    {
        ConnectGoogle();

        var result = await _controller.GetAutoSyncState(CancellationToken.None);

        var state = Body<CalendarAutoSyncStateResponse>(result);
        state.HasGoogleConnection.Should().BeTrue();
        state.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task GetAutoSyncState_EndedTrial_ReturnsForbidden()
    {
        EndTrial();

        var result = await _controller.GetAutoSyncState(CancellationToken.None);

        ShouldFail(result, StatusCodes.Status403Forbidden, Result.PayGateErrorCode);
    }

    [Fact]
    public async Task SetAutoSync_ValidEnabled_Success_ReturnsOk()
    {
        ConnectGoogle();

        var result = await _controller.SetAutoSync(new CalendarController.SetAutoSyncRequest(true), CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        _user.GoogleCalendarAutoSyncEnabled.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetAutoSync_NotConnected_ReturnsBadRequest()
    {
        var result = await _controller.SetAutoSync(new CalendarController.SetAutoSyncRequest(true), CancellationToken.None);

        ShouldFail(result, StatusCodes.Status400BadRequest, DomainErrors.CalendarAutoSyncNotConnected.Code);
        _user.GoogleCalendarAutoSyncEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task GetSuggestions_Success_ReturnsOk()
    {
        var result = await _controller.GetSuggestions(CancellationToken.None);

        Body<List<CalendarSyncSuggestionItem>>(result).Should().BeEmpty();
    }

    [Fact]
    public async Task GetSuggestions_EndedTrial_ReturnsForbidden()
    {
        EndTrial();

        var result = await _controller.GetSuggestions(CancellationToken.None);

        ShouldFail(result, StatusCodes.Status403Forbidden, Result.PayGateErrorCode);
    }

    [Fact]
    public async Task DismissSuggestion_Success_ReturnsNoContent()
    {
        var suggestion = GoogleCalendarSyncSuggestion.Create(_user.Id, "event", "Event", DateTime.UtcNow, "{}", DateTime.UtcNow);
        _suggestions.FindOneTrackedAsync(Arg.Any<Expression<Func<GoogleCalendarSyncSuggestion, bool>>>(),
            Arg.Any<Func<IQueryable<GoogleCalendarSyncSuggestion>, IQueryable<GoogleCalendarSyncSuggestion>>?>(),
            Arg.Any<CancellationToken>()).Returns(call =>
                call.Arg<Expression<Func<GoogleCalendarSyncSuggestion, bool>>>().Compile()(suggestion) ? suggestion : null);

        var result = await _controller.DismissSuggestion(suggestion.Id, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        suggestion.DismissedAtUtc.Should().NotBeNull();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DismissSuggestion_UnknownSuggestion_ReturnsNotFound()
    {
        var result = await _controller.DismissSuggestion(Guid.NewGuid(), CancellationToken.None);

        ShouldFail(result, StatusCodes.Status404NotFound, ErrorCodes.SuggestionNotFound);
    }

    [Fact]
    public async Task RunSyncNow_Success_ReturnsOk()
    {
        ConnectGoogle();
        _syncLock.TryAcquireAsync(_user.Id, Arg.Any<CancellationToken>()).Returns(true);

        var result = await _controller.RunSyncNow(CancellationToken.None);

        Body<CalendarAutoSyncResult>(result).AlreadySyncing.Should().BeFalse();
        _user.GoogleCalendarLastSyncedAt.Should().NotBeNull();
        await _fetcher.Received(1).FetchAsync("access", Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<DateTime?>(),
            Arg.Any<CancellationToken>(), Arg.Any<CalendarReadWindow?>());
    }

    [Fact]
    public async Task RunSyncNow_AlreadySyncing_ReturnsOkWithClientVisibleFlag()
    {
        ConnectGoogle();

        var result = await _controller.RunSyncNow(CancellationToken.None);

        var response = result.Should().BeOfType<OkObjectResult>().Subject;
        response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = JsonSerializer.SerializeToElement(response.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        body.GetProperty("alreadySyncing").GetBoolean().Should().BeTrue();
        body.GetProperty("newSuggestions").GetInt32().Should().Be(0);
        body.GetProperty("reconciledHabits").GetInt32().Should().Be(0);
        body.GetProperty("status").GetInt32().Should().Be((int)GoogleCalendarAutoSyncStatus.Idle);
    }

    [Fact]
    public async Task RunSyncNow_NotConnected_ReturnsBadRequest()
    {
        var result = await _controller.RunSyncNow(CancellationToken.None);

        ShouldFail(result, StatusCodes.Status400BadRequest, DomainErrors.CalendarAutoSyncNotConnected.Code);
        _syncLock.ReceivedCalls().Should().BeEmpty();
    }
}
