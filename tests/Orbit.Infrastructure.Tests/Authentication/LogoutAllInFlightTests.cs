using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Asp.Versioning;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orbit.Api.Controllers;
using Orbit.Api.Extensions;
using Orbit.Api.RateLimiting;
using Orbit.Application.Notifications.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Events;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Events;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Authentication;

public sealed class LogoutAllInFlightTests : IAsyncLifetime
{
    private readonly InMemoryAccountEventBus bus = new();
    private readonly MemoryCache memory = new(new MemoryCacheOptions());
    private readonly OrbitDbContext rates = new(new DbContextOptionsBuilder<OrbitDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly User user = User.Create("User", "lost-phone@orbit.test").Value;
    private readonly TaskCompletionSource authenticated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SqliteOrbitDbContextFactory database;
    private readonly WebApplication app;

    public LogoutAllInFlightTests()
    {
        var cache = new AuthValidationCache(memory, Options.Create(new AuthCacheSettings()), TimeProvider.System);
        var collector = new AccountEventCollector(bus, new HttpContextAccessor(), cache);
        database = new SqliteOrbitDbContextFactory(collector, new AccountEventTransactionInterceptor(collector));
        app = CreateApi(cache);
    }

    public async Task InitializeAsync()
    {
        database.Context.Users.Add(user);
        await database.Context.SaveChangesAsync();
        await app.StartAsync();
    }

    private async Task<string> SignInBothDevicesAsync(HttpClient phone, HttpClient laptop)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<IAuthSessionService>();
        var current = (await sessions.CreateSessionAsync(user.Id, user.Email)).Value;
        var lost = (await sessions.CreateSessionAsync(user.Id, user.Email)).Value;
        phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", lost.AccessToken);
        laptop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);
        return lost.RefreshToken;
    }

    public async Task DisposeAsync()
    {
        await app.DisposeAsync();
        database.Dispose();
        await rates.DisposeAsync();
        bus.Dispose();
        memory.Dispose();
    }

    [Theory]
    [InlineData("fcm", true)]
    [InlineData("apns", true)]
    [InlineData("fcm", false)]
    public async Task RegistrationAuthenticatedBeforeLogout_CannotRestoreRevokedDevice(string transport, bool keepCurrent)
    {
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        var lostRefreshToken = await SignInBothDevicesAsync(phone, laptop);
        const string subscribe = "/api/notifications/subscribe";
        var body = new NotificationController.SubscribeRequest("lost", transport, "secret");
        (await phone.PostAsJsonAsync(subscribe, body)).EnsureSuccessStatusCode();
        (await laptop.PostAsJsonAsync(subscribe, body with { Endpoint = "current" })).EnsureSuccessStatusCode();

        using var request = new HttpRequestMessage(HttpMethod.Post, subscribe) { Content = JsonContent.Create(body) };
        request.Headers.Add("Pause-After-Authentication", "true");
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
            (await phone.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = lostRefreshToken })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamAuthenticatedBeforeLogout_CannotReadNewCheckIns(bool useTicket)
    {
        var date = new DateOnly(2026, 1, 1);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, user.Id, "Walk", null, null, date)).Value;
        database.Context.Habits.Add(habit);
        await database.Context.SaveChangesAsync();

        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(phone, laptop);
        const string events = "/api/events";
        var path = events;
        if (useTicket)
        {
            using var issued = await phone.PostAsync(events + "/ticket", null);
            var ticket = await issued.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<EventTicketResponse>();
            path += "?ticket=" + ticket!.Ticket;
        }

        using var retained = await laptop.GetAsync(events, HttpCompletionOption.ResponseHeadersRead);
        retained.EnsureSuccessStatusCode();
        using var open = await phone.GetAsync(events, HttpCompletionOption.ResponseHeadersRead);
        open.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Pause-After-Authentication", "true");
        var pending = phone.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await authenticated.Task.WaitAsync(timeout.Token);
            using var logout = await laptop.PostAsJsonAsync("/api/auth/logout-all", new { keepCurrentSession = true });
            logout.EnsureSuccessStatusCode();
            (await phone.GetAsync("/api/profile")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await open.Content.ReadAsStringAsync(timeout.Token)).Should().Contain("event: ready").And.NotContain("habitLog");
        }
        finally
        {
            resume.SetResult();
        }

        using var response = await pending.WaitAsync(timeout.Token);
        database.Context.HabitLogs.Add(habit.Log(date).Value);
        await database.Context.SaveChangesAsync();
        (await ReadCheckIn(retained, timeout.Token)).Should().Contain(habit.Id.ToString()).And.Contain("2026-01-01");
        if (response.IsSuccessStatusCode)
            (await ReadCheckIn(response, timeout.Token)).Should().NotContain(habit.Id.ToString());
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<string> ReadCheckIn(HttpResponseMessage response, CancellationToken token)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        while (await reader.ReadLineAsync(token) is { } line)
            if (line.Contains("habitLog", StringComparison.Ordinal))
                return line;
        return string.Empty;
    }

    private WebApplication CreateApi(AuthValidationCache cache)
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
        services.AddSingleton(cache);
        services.AddSingleton<IAccountEventBus>(bus);
        services.AddScoped<EventTicketService>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            if (context.Request.Headers.ContainsKey("Pause-After-Authentication"))
            {
                authenticated.SetResult();
                await resume.Task.WaitAsync(context.RequestAborted);
            }
            await next(context);
        });
        app.MapControllers();
        return app;
    }
}
