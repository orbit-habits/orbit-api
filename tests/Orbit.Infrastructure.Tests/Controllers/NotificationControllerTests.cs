using System.Linq.Expressions;
using System.Security.Claims;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Common;
using Orbit.Application.Notifications.Commands;
using Orbit.Application.Notifications.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class NotificationControllerTests : IDisposable
{
    private const string WebEndpoint = "https://fcm.googleapis.com/fcm/send/token";
    private readonly IGenericRepository<Notification> _notifications = Substitute.For<IGenericRepository<Notification>>();
    private readonly IGenericRepository<PushSubscription> _pushSubscriptions = Substitute.For<IGenericRepository<PushSubscription>>();
    private readonly INotificationInboxAggregateReader _aggregate = Substitute.For<INotificationInboxAggregateReader>();
    private readonly IPushNotificationService _pushService = Substitute.For<IPushNotificationService>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ILogger<NotificationController> _logger = Substitute.For<ILogger<NotificationController>>();
    private readonly ServiceProvider _services;
    private readonly NotificationController _controller;
    private static readonly Guid UserId = Guid.NewGuid();

    public NotificationControllerTests()
    {
        _services = RealMediator.Create(services => services
            .AddSingleton(_notifications).AddSingleton(_pushSubscriptions).AddSingleton(_aggregate)
            .AddSingleton(_pushService).AddSingleton(Substitute.For<IGenericRepository<User>>()).AddSingleton(_unitOfWork));
        _controller = new NotificationController(RealMediator.Of(_services), _logger);
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) };
        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    public void Dispose() => _services.Dispose();

    private Notification StoreNotification(Guid? owner = null)
    {
        var row = Notification.Create(owner ?? UserId, "Reminder", "Drink water");
        _notifications.FindOneTrackedAsync(Arg.Any<Expression<Func<Notification, bool>>>(), default, Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(call => call.Arg<Expression<Func<Notification, bool>>>().Compile()(row) ? row : null);
        _notifications.FindTrackedAsync(Arg.Any<Expression<Func<Notification, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { row }.Where(call.Arg<Expression<Func<Notification, bool>>>().Compile()).ToList());
        return row;
    }

    private PushSubscription StoreSubscription(Guid owner, string endpoint = WebEndpoint, string p256dh = "p256dh", string auth = "auth")
    {
        var row = PushSubscription.Create(owner, endpoint, p256dh, auth).Value;
        _pushSubscriptions.FindOneTrackedAsync(Arg.Any<Expression<Func<PushSubscription, bool>>>(), default, Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(call => call.Arg<Expression<Func<PushSubscription, bool>>>().Compile()(row) ? row : null);
        return row;
    }

    [Fact]
    public async Task GetNotifications_Success_ReturnsOk()
    {
        var row = Notification.Create(UserId, "Reminder", "Drink water");
        _notifications.FindAsync(Arg.Any<Expression<Func<Notification, bool>>>(), Arg.Any<Func<IQueryable<Notification>, IQueryable<Notification>>?>(), Arg.Any<CancellationToken>()).Returns([row]);
        _aggregate.ReadAsync(UserId, Arg.Any<CancellationToken>()).Returns(new NotificationInboxAggregate(1, 1, "rev-1"));

        var result = await _controller.GetNotifications(CancellationToken.None);

        var body = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GetNotificationsResponse>().Subject;
        body.Items.Should().ContainSingle(item => item.Id == row.Id);
        body.UnreadCount.Should().Be(1);
    }

    [Fact]
    public async Task GetNotifications_OffsetAndLimit_ReturnTheRowsAfterTheFirstPage()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var rows = Enumerable.Range(0, 60).Select(index =>
        {
            var row = Notification.Create(UserId, $"Notice {index}", "Body");
            typeof(Notification).GetProperty(nameof(Notification.CreatedAtUtc))!
                .SetValue(row, new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-index));
            return row;
        }).ToList();
        factory.Context.Notifications.AddRange(rows);
        await factory.Context.SaveChangesAsync();
        await using var services = RealMediator.Create(collection => collection
            .AddSingleton<IGenericRepository<Notification>>(new GenericRepository<Notification>(factory.Context))
            .AddSingleton<INotificationInboxAggregateReader>(new NotificationInboxAggregateReader(factory.Context)));
        var controller = new NotificationController(RealMediator.Of(services), _logger) { ControllerContext = _controller.ControllerContext };

        var older = await controller.GetNotifications(CancellationToken.None, offset: 50, limit: 50);
        var first = await controller.GetNotifications(CancellationToken.None);

        Items(older).Should().Equal(rows.Skip(50).Select(row => row.Id));
        Items(first).Should().Equal(rows.Take(50).Select(row => row.Id));

        static IEnumerable<Guid> Items(IActionResult result) => result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<GetNotificationsResponse>().Subject.Items.Select(item => item.Id);
    }

    [Fact]
    public async Task GetSubscriptions_UsesAuthenticatedUserId()
    {
        var own = PushSubscription.Create(UserId, WebEndpoint, "p256dh", "auth").Value;
        var foreign = PushSubscription.Create(Guid.NewGuid(), "https://fcm.googleapis.com/fcm/send/other", "p256dh", "auth").Value;
        _pushSubscriptions.FindAsync(Arg.Any<Expression<Func<PushSubscription, bool>>>(), Arg.Any<Func<IQueryable<PushSubscription>, IQueryable<PushSubscription>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { own, foreign }.Where(call.Arg<Expression<Func<PushSubscription, bool>>>().Compile()).ToList());

        var result = await _controller.GetSubscriptions(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GetPushSubscriptionsResponse>()
            .Which.Items.Should().ContainSingle(item => item.Id == own.Id);
    }

    [Fact]
    public async Task GetNotifications_EmptyUser_IsRejectedByValidation()
    {
        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.Empty.ToString())], "Test"));

        var act = () => _controller.GetNotifications(CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        await _notifications.DidNotReceiveWithAnyArgs().FindAsync(default!, default, default);
    }

    [Fact]
    public async Task MarkAsRead_Success_ReturnsNoContent()
    {
        var row = StoreNotification();

        var result = await _controller.MarkAsRead(row.Id, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        row.IsRead.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MarkAsRead_NotFound_ReturnsNotFound()
    {
        var result = await _controller.MarkAsRead(Guid.NewGuid(), CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(404);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MarkAllAsRead_Success_ReturnsNoContent()
    {
        var row = StoreNotification();

        var result = await _controller.MarkAllAsRead(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        row.IsRead.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MarkAllAsRead_OtherUsersNotification_LeavesItUnread()
    {
        var foreign = StoreNotification(Guid.NewGuid());

        var result = await _controller.MarkAllAsRead(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        foreign.IsRead.Should().BeFalse();
    }

    [Fact]
    public async Task Delete_Success_ReturnsNoContent()
    {
        var row = StoreNotification();

        var result = await _controller.Delete(row.Id, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        row.IsDeleted.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_EmptyId_IsRejectedByValidation()
    {
        var act = () => _controller.Delete(Guid.Empty, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAll_Success_ReturnsNoContent()
    {
        var row = StoreNotification();

        var result = await _controller.DeleteAll(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        row.IsDeleted.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAll_OtherUsersNotification_LeavesItUndeleted()
    {
        var foreign = StoreNotification(Guid.NewGuid());

        var result = await _controller.DeleteAll(CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        foreign.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task Subscribe_Success_ReturnsOk()
    {
        var request = new NotificationController.SubscribeRequest(WebEndpoint, "p256dh", "auth");
        var result = await _controller.Subscribe(request, CancellationToken.None);

        result.Should().BeOfType<OkResult>();
        await _pushSubscriptions.Received(1).AddAsync(
            Arg.Is<PushSubscription>(sub => sub.UserId == UserId && sub.Endpoint == WebEndpoint), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_DesktopMetadata_IsForwarded()
    {
        var deviceId = Guid.NewGuid();
        var request = new NotificationController.SubscribeRequest("token", "apns", "apns", "org.useorbit.desktop", deviceId);
        (await _controller.Subscribe(request, default)).Should().BeOfType<OkResult>();
        await _pushSubscriptions.Received(1).AddAsync(
            Arg.Is<PushSubscription>(sub => sub.UserId == UserId && sub.ApnsTopic == request.ApnsTopic && sub.DeviceId == deviceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_Failure_ReturnsBadRequest()
    {
        var foreign = StoreSubscription(Guid.NewGuid(), WebEndpoint, "other-p256dh", "other-auth");

        var request = new NotificationController.SubscribeRequest(WebEndpoint, "p256dh", "auth");
        var result = await _controller.Subscribe(request, CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        foreign.UserId.Should().NotBe(UserId);
    }

    [Fact]
    public async Task Unsubscribe_Success_ReturnsOk()
    {
        var own = StoreSubscription(UserId);

        var request = new NotificationController.UnsubscribeRequest(WebEndpoint, "p256dh", "auth");
        var result = await _controller.Unsubscribe(request, CancellationToken.None);

        result.Should().BeOfType<OkResult>();
        await _pushSubscriptions.Received(1).DeleteAsync(
            Arg.Is<Expression<Func<PushSubscription, bool>>>(predicate => predicate.Compile()(own)), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("""{"endpoint":"https://endpoint"}""")]
    [InlineData("""{"endpoint":"https://endpoint","p256dh":"fcm","auth":"fcm"}""")]
    public async Task Unsubscribe_LegacyRequest_ReleasesOnlyTheCallersRow(string json)
    {
        StoreSubscription(Guid.NewGuid(), "https://endpoint", "fcm", "secret");
        var request = System.Text.Json.JsonSerializer.Deserialize<NotificationController.UnsubscribeRequest>(
            json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        request.Should().NotBeNull();
        (await _controller.Unsubscribe(request!, CancellationToken.None)).Should().BeOfType<OkResult>();
        await _pushSubscriptions.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default);

        var own = StoreSubscription(UserId, "https://endpoint", "fcm", "secret");
        (await _controller.Unsubscribe(request!, CancellationToken.None)).Should().BeOfType<OkResult>();
        await _pushSubscriptions.Received(1).DeleteAsync(
            Arg.Is<Expression<Func<PushSubscription, bool>>>(predicate => predicate.Compile()(own)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unsubscribe_ForwardsExplicitCrossAccountReleaseWithDeviceKeys()
    {
        var foreign = StoreSubscription(Guid.NewGuid(), WebEndpoint, "p256dh", "auth");

        var request = new NotificationController.UnsubscribeRequest(WebEndpoint, "p256dh", "auth", ReleaseOtherAccount: true);
        (await _controller.Unsubscribe(request, CancellationToken.None)).Should().BeOfType<OkResult>();

        await _pushSubscriptions.Received(1).DeleteAsync(
            Arg.Is<Expression<Func<PushSubscription, bool>>>(predicate => predicate.Compile()(foreign)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unsubscribe_EmptyEndpoint_IsRejectedByValidation()
    {
        var request = new NotificationController.UnsubscribeRequest("", "p256dh", "auth");
        var act = () => _controller.Unsubscribe(request, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        await _pushSubscriptions.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default);
    }

    [Fact]
    public async Task TestPush_Success_ReturnsOk()
    {
        _pushSubscriptions.CountAsync(Arg.Any<Expression<Func<PushSubscription, bool>>>(), Arg.Any<CancellationToken>()).Returns(2);
        _pushService.TrySendToUserAsync(UserId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);

        var result = await _controller.TestPush(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeEquivalentTo(new TestPushNotificationResponse(2, "sent"));
        await _pushService.Received(1).TrySendToUserAsync(UserId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TestPush_Failure_ReturnsBadRequest()
    {
        var result = await _controller.TestPush(CancellationToken.None);

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(400);
        await _pushService.DidNotReceiveWithAnyArgs().TrySendToUserAsync(default, default!, default!, default, default);
    }

    [Fact]
    public async Task TestPush_FailedStatus_StillReturnsOk()
    {
        _pushSubscriptions.CountAsync(Arg.Any<Expression<Func<PushSubscription, bool>>>(), Arg.Any<CancellationToken>()).Returns(1);
        _pushService.TrySendToUserAsync(UserId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new HttpRequestException("Send error"));

        var result = await _controller.TestPush(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<TestPushNotificationResponse>().Which.Status.Should().Be("failed");
    }
}
