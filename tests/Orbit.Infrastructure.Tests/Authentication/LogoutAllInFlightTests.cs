using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Asp.Versioning;
using FluentValidation;
using Hangfire;
using Microsoft.AspNetCore.WebUtilities;
using Orbit.Api.Mcp;
using Orbit.Api.OAuth;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Models;
using Orbit.Application.Auth.Services;
using Orbit.Application.Auth.Validators;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogoutAuthenticatedBeforeRevocation_CannotSignOutTheKeptDevice(bool keepPhone)
    {
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(phone, laptop);
        const string ticket = "/api/events/ticket";
        (await laptop.PostAsync(ticket, null)).EnsureSuccessStatusCode();
        var subscription = new NotificationController.SubscribeRequest("laptop", "fcm", "secret");
        (await laptop.PostAsJsonAsync("/api/notifications/subscribe", subscription)).EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout-all");
        if (keepPhone)
            request.Content = JsonContent.Create(new { keepCurrentSession = true });
        request.Headers.Add("Pause-After-Authentication", "true");
        var pending = phone.SendAsync(request);
        try
        {
            await authenticated.Task.WaitAsync(TimeSpan.FromSeconds(30));
            (await laptop.PostAsJsonAsync("/api/auth/logout-all",
                new { keepCurrentSession = true, keepPushEndpoint = "laptop" })).EnsureSuccessStatusCode();
            (await phone.PostAsync(ticket, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        finally
        {
            resume.SetResult();
        }

        using var stale = await pending;
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        stale.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await laptop.PostAsync(ticket, null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await database.Context.UserSessions.CountAsync(s => s.RevokedAtUtc == null)).Should().Be(1);
        (await database.Context.PushSubscriptions.Select(p => p.Endpoint).ToListAsync()).Should().Equal("laptop");
    }

    [Theory]
    [InlineData("consent")]
    [InlineData("code")]
    [InlineData("legacy-code")]
    [InlineData("connected")]
    public async Task LogoutInvalidatesMcpAccessAtEveryStage(string stage)
    {
        const string redirect = "https://client.example/callback";
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
        var client = OAuthClient.Create("Test app", [redirect]);
        user.GrantLifetimePro();
        database.Context.OAuthClients.Add(client);
        await database.Context.SaveChangesAsync();
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<IAuthSessionService>();
        var current = (await sessions.CreateSessionAsync(user.Id, user.Email)).Value;
        laptop.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);

        async Task SignOut()
        {
            (await laptop.PostAsJsonAsync("/api/auth/logout-all", new { keepCurrentSession = true })).EnsureSuccessStatusCode();
            (await database.Context.UserSessions.CountAsync(s => s.RevokedAtUtc == null)).Should().Be(1);
            (await laptop.PostAsync("/api/events/ticket", null)).EnsureSuccessStatusCode();
        }

        if (stage == "connected")
        {
            (await sessions.CreateSessionAsync(user.Id, user.Email)).IsSuccess.Should().BeTrue();
            await SignOut();
        }

        var challenges = scope.ServiceProvider.GetRequiredService<IEmailChallengeStore>();
        (await challenges.IssueAsync(EmailChallengeOperation.SignIn, user.Email, "123456")).IsSuccess.Should().BeTrue();
        using var page = await phone.GetAsync($"/oauth/authorize?client_id={client.Id}&redirect_uri={redirect}&response_type=code&state=phone&code_challenge={challenge}&code_challenge_method=S256");
        page.EnsureSuccessStatusCode();
        phone.DefaultRequestHeaders.Add("Cookie", page.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        using var verified = await phone.PostAsJsonAsync("/oauth/verify-code",
            new OAuthController.VerifyCodeRequest(user.Email, "123456", "phone", challenge, redirect, client.Id.ToString()));
        var url = (await verified.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("redirectUrl").GetString()!;
        (await phone.GetAsync(url)).EnsureSuccessStatusCode();
        var ticket = QueryHelpers.ParseQuery(new Uri(phone.BaseAddress!, url).Query)["ticket"].ToString();
        (await database.Context.UserSessions.CountAsync(s => s.RevokedAtUtc == null)).Should().Be(2);

        if (stage == "consent") await SignOut();
        using var grant = await phone.PostAsync("/oauth/consent", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["ticket"] = ticket, ["access"] = "requested" }));
        if (stage == "consent")
        {
            grant.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            grant.Headers.Location.Should().BeNull();
            return;
        }
        grant.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var code = QueryHelpers.ParseQuery(grant.Headers.Location!.Query)["code"].ToString();
        if (stage == "legacy-code")
        {
            var store = scope.ServiceProvider.GetRequiredService<OAuthAuthorizationStore>();
            code = store.CreateCode(user.Id, challenge, redirect, client.Id.ToString());
        }
        if (stage is "code" or "legacy-code") await SignOut();
        using var exchange = await phone.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = client.Id.ToString(),
            ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier,
            ["code"] = code
        }));
        if (stage is "code" or "legacy-code")
        {
            exchange.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await exchange.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
            return;
        }

        var token = (await exchange.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString();
        phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await phone.GetStringAsync("/mcp")).Should().Be(user.Id.ToString());
        await SignOut();
        (await phone.GetAsync("/mcp")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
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
        services.AddSingleton(TimeProvider.System);
        services.AddMemoryCache();
        services.AddHttpClient();
        services.AddSingleton<IDisposableEmailDomains, DisposableEmailDomainList>();
        services.AddScoped<IAuthUserStore, AuthUserStore>();
        services.AddScoped<IEmailChallengeStore, PostgresEmailChallengeStore>();
        services.AddScoped<AccountReactivation>();
        services.AddSingleton<IBackgroundJobClient, PostgresOrbitApp.RecordingJobClient>();
        services.AddScoped<ISignupJobDispatcher, SignupJobDispatcher>();
        services.AddScoped<IOAuthStateStore, OAuthStateStore>();
        services.AddScoped<OAuthAuthorizationStore>();
        services.AddScoped<IValidator<OAuthClientMetadataDocument>, OAuthClientMetadataDocumentValidator>();
        services.AddScoped<IOAuthClientMetadataService, OAuthClientMetadataService>();
        services.AddScoped<IApiKeyAuthenticationStore, ApiKeyAuthenticationStore>();
        services.AddScoped<IApiKeyUsageTracker, ApiKeyUsageTracker>();
        services.AddSingleton(cache);
        services.AddSingleton<IAccountEventBus>(bus);
        services.AddScoped<EventTicketService>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        McpHttpGate.Use(app);
        app.MapGet("/mcp", (HttpContext context) => context.GetUserId().ToString());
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
