using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Asp.Versioning;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orbit.Api.Controllers;
using Orbit.Api.Extensions;
using Orbit.Api.RateLimiting;
using Orbit.Application.Notifications.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Authentication;

public class PushRegistrationLogoutTests
{
    [Theory]
    [InlineData("fcm", true)]
    [InlineData("apns", true)]
    [InlineData("fcm", false)]
    public async Task RegistrationAuthenticatedBeforeLogout_CannotRestoreRevokedDevice(string transport, bool keepCurrent)
    {
        using var database = new SqliteOrbitDbContextFactory();
        await using var rates = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var user = User.Create("User", "lost-phone@orbit.test").Value;
        database.Context.Users.Add(user);
        await database.Context.SaveChangesAsync();

        var authenticated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = CreateApi(database, rates);
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.ContainsKey("Pause-Registration"))
            {
                authenticated.SetResult();
                await resume.Task.WaitAsync(context.RequestAborted);
            }
            await next(context);
        });
        app.MapControllers();
        await app.StartAsync();

        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<IAuthSessionService>();
        var current = (await sessions.CreateSessionAsync(user.Id, user.Email)).Value;
        var lost = (await sessions.CreateSessionAsync(user.Id, user.Email)).Value;
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", lost.AccessToken);
        laptop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);
        const string subscribe = "/api/notifications/subscribe";
        var body = new NotificationController.SubscribeRequest("lost", transport, "secret");
        (await phone.PostAsJsonAsync(subscribe, body)).EnsureSuccessStatusCode();
        (await laptop.PostAsJsonAsync(subscribe, body with { Endpoint = "current" })).EnsureSuccessStatusCode();

        using var request = new HttpRequestMessage(HttpMethod.Post, subscribe) { Content = JsonContent.Create(body) };
        request.Headers.Add("Pause-Registration", "true");
        var pending = phone.SendAsync(request);
        try
        {
            await authenticated.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var logout = keepCurrent
                ? await laptop.PostAsJsonAsync("/api/auth/logout-all", new { keepCurrentSession = true, keepPushEndpoint = "current" })
                : await laptop.PostAsync("/api/auth/logout-all", null);
            logout.EnsureSuccessStatusCode();
            (await database.Context.PushSubscriptions.AnyAsync(p => p.Endpoint == "lost")).Should().BeFalse();
            (await phone.GetAsync("/api/profile")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await phone.PostAsJsonAsync("/api/auth/refresh", new { lost.RefreshToken })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        finally
        {
            resume.SetResult();
        }

        using var response = await pending;
        var endpoints = await database.Context.PushSubscriptions.Select(p => p.Endpoint).ToListAsync();
        endpoints.Should().BeEquivalentTo(keepCurrent ? new[] { "current" } : Array.Empty<string>());
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        if (keepCurrent)
            (await laptop.PostAsJsonAsync(subscribe, body with { Endpoint = "current" })).EnsureSuccessStatusCode();
    }

    private static WebApplication CreateApi(SqliteOrbitDbContextFactory database, OrbitDbContext rates)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration["Jwt:SecretKey"] = new string('s', 48);
        builder.Configuration["Jwt:Issuer"] = "test";
        builder.Configuration["Jwt:Audience"] = "test";
        builder.Configuration["Jwt:ExpiryMinutes"] = "15";
        builder.AddOrbitAuthentication();
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.AddControllers().AddApplicationPart(typeof(NotificationController).Assembly);
        services.AddApiVersioning(options =>
        {
            options.DefaultApiVersion = new ApiVersion(1, 0);
            options.AssumeDefaultVersionWhenUnspecified = true;
            options.ApiVersionReader = new HeaderApiVersionReader("api-version");
        }).AddMvc();
        services.AddScoped(_ => database.CreateContext());
        services.AddScoped(typeof(IGenericRepository<>), typeof(GenericRepository<>));
        services.AddSingleton(new DatabaseConnectionSettings());
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<IAuthSessionService, AuthSessionService>();
        services.AddScoped<ITokenService, JwtTokenService>();
        services.AddScoped<IAgentAuditService, AgentAuditService>();
        services.AddSingleton<IDistributedRateLimitService>(new DistributedRateLimitService(rates, TimeProvider.System));
        services.AddSingleton<BffClientIpResolver>();
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<SubscribePushCommand>());
        return builder.Build();
    }
}
