using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Api.Controllers;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Notifications.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public class NotificationBulkRouteTests : IDisposable
{
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly SqliteOrbitDbContextFactory _factory = new();
    private readonly ServiceProvider _services;
    private readonly NotificationController _controller;

    public NotificationBulkRouteTests()
    {
        var context = _factory.Context;
        _services = new ServiceCollection()
            .AddLogging()
            .AddMediatR(configuration =>
            {
                configuration.RegisterServicesFromAssemblyContaining<BulkDeleteNotificationsCommand>();
                configuration.AddOpenBehavior(typeof(ValidationBehavior<,>));
            })
            .AddValidatorsFromAssemblyContaining<BulkDeleteNotificationsCommand>()
            .AddSingleton<IGenericRepository<Notification>>(new GenericRepository<Notification>(context))
            .AddSingleton<IUnitOfWork>(new UnitOfWork(context, new DatabaseConnectionSettings()))
            .BuildServiceProvider();
        _controller = new NotificationController(
            _services.GetRequiredService<IMediator>(), NullLogger<NotificationController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "Test"))
                }
            }
        };
    }

    public void Dispose()
    {
        _services.Dispose();
        _factory.Dispose();
    }

    private async Task<List<Notification>> SeedAsync(int count, Guid? owner = null)
    {
        var rows = Enumerable.Range(0, count).Select(i => Notification.Create(owner ?? UserId, $"N{i}", "Body")).ToList();
        _factory.Context.Notifications.AddRange(rows);
        await _factory.Context.SaveChangesAsync();
        return rows;
    }

    private static NotificationController.BulkNotificationsRequest Body(IEnumerable<Guid> ids) =>
        JsonSerializer.Deserialize<NotificationController.BulkNotificationsRequest>(
            JsonSerializer.Serialize(new Dictionary<string, object> { ["notification_ids"] = ids }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public async Task PutRead_EightyIdsOfTheBody_MarkEachOwnedNotificationAndSkipAForeignOne()
    {
        var own = await SeedAsync(80);
        var foreign = (await SeedAsync(1, Guid.NewGuid()))[0];

        var result = await _controller.BulkMarkAsRead(Body(own.Select(n => n.Id).Append(foreign.Id)), CancellationToken.None);

        var response = result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<BulkNotificationResult>().Subject;
        response.Results.Count(r => r.Status == BulkItemStatus.Success).Should().Be(80);
        response.Results[^1].Status.Should().Be(BulkItemStatus.Failed);
        var rows = await _factory.Context.Notifications.AsNoTracking().ToListAsync();
        rows.Count(n => n.IsRead).Should().Be(80);
        rows.Single(n => n.Id == foreign.Id).IsRead.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteBulk_OneHundredIds_DeleteEachAndOneHundredAndOneAreRefusedWhole()
    {
        var rows = await SeedAsync(101);

        var refused = async () => await _controller.BulkDelete(Body(rows.Select(n => n.Id)), CancellationToken.None);
        var accepted = await _controller.BulkDelete(Body(rows.Take(100).Select(n => n.Id)), CancellationToken.None);

        (await refused.Should().ThrowAsync<ValidationException>()).Which.Errors
            .Should().ContainSingle(e => e.ErrorCode == ValidationErrorCodes.BulkNotificationLimit);
        accepted.Should().BeOfType<OkObjectResult>();
        (await _factory.Context.Notifications.IgnoreQueryFilters().AsNoTracking().CountAsync(n => n.IsDeleted))
            .Should().Be(100);
    }

    [Fact]
    public async Task BulkRoutes_EmptyList_IsRefused()
    {
        var read = async () => await _controller.BulkMarkAsRead(Body([]), CancellationToken.None);
        var delete = async () => await _controller.BulkDelete(Body([]), CancellationToken.None);

        await read.Should().ThrowAsync<ValidationException>();
        await delete.Should().ThrowAsync<ValidationException>();
    }
}
