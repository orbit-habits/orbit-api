using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Api.Controllers;
using Orbit.Application.Profile.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

/// <summary>
/// The proactive setting through the profile endpoints, their handlers and PostgreSQL. Both paths write only the new column,
/// and the profile sends the stored value under the new and the previous field name.
/// </summary>
public sealed class ProfileProactiveAiPostgresTests
{
    [PostgresFact]
    public async Task EachPath_ChangesTheSettingAndTheProfileSendsItUnderBothNames()
    {
        await using var app = await PostgresOrbitApp.StartAsync();
        var user = User.Create("Person", "person@example.com").Value;
        await using (var seed = app.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<OrbitDbContext>();
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

#pragma warning disable CS0618
        (await Send(app, user.Id, controller => controller.SetProactiveAiPreviousPath(new(false), CancellationToken.None)))
            .Should().BeOfType<NoContentResult>();
        (await Profile(app, user.Id)).Should().Be((false, false));
        (await Columns(app, user.Id)).Should().Be((false, true), "the previous path writes only the new column");

        (await Send(app, user.Id, controller => controller.SetProactiveAi(new(true), CancellationToken.None)))
            .Should().BeOfType<NoContentResult>();
        (await Profile(app, user.Id)).Should().Be((true, true));

        (await Send(app, user.Id, controller => controller.SetProactiveAi(new(false), CancellationToken.None)))
            .Should().BeOfType<NoContentResult>();
        (await Profile(app, user.Id)).Should().Be((false, false));
        (await Columns(app, user.Id)).Should().Be((false, true), "the new path writes only the new column");

        await app.ExecuteSqlAsync($"""UPDATE "Users" SET "ProactiveAstraEnabled" = FALSE WHERE "Id" = '{user.Id}'""");
        (await Send(app, user.Id, controller => controller.SetProactiveAiPreviousPath(new(true), CancellationToken.None)))
            .Should().BeOfType<NoContentResult>();
        (await Profile(app, user.Id)).Should().Be((true, true), "the profile reads only the new column");
#pragma warning restore CS0618
    }

    private static async Task<IActionResult> Send(PostgresOrbitApp app, Guid userId, Func<ProfileController, Task<IActionResult>> action)
    {
        await using var scope = app.CreateScope();
        var services = scope.ServiceProvider;
        var controller = new ProfileController(services.GetRequiredService<IMediator>(), NullLogger<ProfileController>.Instance,
            services.GetRequiredService<IUserDateService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
                }
            }
        };
        return await action(controller);
    }

    private static async Task<(bool Current, bool Previous)> Profile(PostgresOrbitApp app, Guid userId)
    {
        var result = await Send(app, userId, controller => controller.GetProfile(CancellationToken.None));
        var profile = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ProfileResponse>().Subject;
#pragma warning disable CS0618
        return (profile.ProactiveAiEnabled, profile.PreviousProactiveAiEnabled);
#pragma warning restore CS0618
    }

    private static Task<(bool New, bool Previous)> Columns(PostgresOrbitApp app, Guid userId) => app.ReadAsync(async db =>
    {
        var stored = await db.Database.SqlQueryRaw<string>("""
            SELECT concat_ws(',', "ProactiveAiEnabled", "ProactiveAstraEnabled") AS "Value" FROM "Users" WHERE "Id" = {0}
            """, userId).SingleAsync();
        var values = stored.Split(',').Select(value => value == "t").ToArray();
        return (values[0], values[1]);
    });
}
