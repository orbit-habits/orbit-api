using System.Data.Common;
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
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Auth.Models;
using Orbit.Application.Auth.Services;
using Orbit.Application.Auth.Validators;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
using Orbit.Domain.Models;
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
        database = new SqliteOrbitDbContextFactory(collector, new AccountEventTransactionInterceptor(collector),
            new PauseRankingRead(this));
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
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task KeyCreationAuthenticatedBeforeLogout_CannotIssueAKeyOrSpendTheKeptDevicesApproval(
        bool keepCurrent, bool requireApproval)
    {
        const string path = "/api/api-keys";
        var db = database.Context;
        user.GrantLifetimePro();
        var stepUp = await db.AppConfigs.SingleAsync(c => c.Key == AppConfigKeys.RequireApiKeyCreationStepUp);
        stepUp.SetValue(requireApproval.ToString());
        await db.SaveChangesAsync();
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(phone, laptop);
        var body = new ApiKeysController.CreateApiKeyRequest("Personal");
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Pause-After-Authentication", "true");
        var pending = phone.SendAsync(request);
        try
        {
            await authenticated.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await SignOutAsync(laptop, keepCurrent);
            (await phone.GetAsync("/api/profile")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            if (requireApproval)
            {
                (await laptop.PostAsJsonAsync(path, body)).StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
                await using var scope = app.Services.CreateAsyncScope();
                var challenges = scope.ServiceProvider.GetRequiredService<IEmailChallengeStore>();
                (await challenges.IssueAsync(EmailChallengeOperation.ApiKeyManagement, user.Email, "123456")).IsSuccess.Should().BeTrue();
                (await laptop.PostAsJsonAsync(path + "/creation-challenge/confirm", new { code = "123456" })).EnsureSuccessStatusCode();
            }
        }
        finally
        {
            resume.SetResult();
        }

        using var stale = await pending;
        stale.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await db.ApiKeys.AnyAsync()).Should().BeFalse();
        if (!keepCurrent) return;

        using var created = await laptop.PostAsJsonAsync(path, body);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var key = await created.Content.ReadFromJsonAsync<CreateApiKeyResponse>();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key!.Key);
        (await client.GetStringAsync("/mcp")).Should().Be(user.Id.ToString());
        if (requireApproval)
            (await laptop.PostAsJsonAsync(path, body)).StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingDesktopCode_CannotStartAnotherSessionAfterLogout(bool keepCurrent)
    {
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        var refreshToken = await SignInBothDevicesAsync(phone, laptop);
        using var issued = await phone.PostAsJsonAsync("/api/auth/desktop/handoff", DesktopRequest);
        var handoff = await issued.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<DesktopHandoffResponse>();
        await SignOutAsync(laptop, keepCurrent);
        (await phone.GetAsync("/api/profile")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await phone.PostAsJsonAsync("/api/auth/refresh", new { refreshToken })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var desktop = app.GetTestClient();
        using var exchange = await desktop.PostAsJsonAsync("/api/auth/desktop/exchange", new AuthController.DesktopExchangeRequest(
            handoff!.Code, DesktopRequest.State, "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk", DesktopRequest.RedirectUri));
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        exchange.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await database.Context.UserSessions.CountAsync(s => s.RevokedAtUtc == null)).Should().Be(keepCurrent ? 1 : 0);
    }

    private static readonly AuthController.DesktopHandoffRequest DesktopRequest = new("phone",
        "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", "S256", "org.useorbit.desktop://auth/callback");

    [Fact]
    public async Task HandoffAuthenticatedBeforeLogout_CannotIssueANewDesktopCode()
    {
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(phone, laptop);
        const string path = "/api/auth/desktop/handoff";
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(DesktopRequest) };
        request.Headers.Add("Pause-After-Authentication", "true");
        var pending = phone.SendAsync(request);
        try
        {
            await authenticated.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await SignOutAsync(laptop, true);
        }
        finally
        {
            resume.SetResult();
        }
        using var stale = await pending;
        stale.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await database.Context.DesktopHandoffs.AnyAsync()).Should().BeFalse();
        (await laptop.PostAsJsonAsync(path, DesktopRequest)).EnsureSuccessStatusCode();
    }

    private static async Task SignOutAsync(HttpClient laptop, bool keepCurrent)
    {
        using var response = keepCurrent
            ? await laptop.PostAsJsonAsync("/api/auth/logout-all", new { keepCurrentSession = true })
            : await laptop.PostAsync("/api/auth/logout-all", null);
        response.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviousReminder_CannotLogAHabitOrReadNewGoalAfterLogout(bool keepCurrent)
    {
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(phone, laptop);
        (await phone.PostAsJsonAsync("/api/notifications/subscribe",
            new NotificationController.SubscribeRequest("lost", "fcm", "secret"))).EnsureSuccessStatusCode();
        var now = DateTime.UtcNow;
        var date = DateOnly.FromDateTime(now);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, user.Id, "Water",
            FrequencyUnit.Day, 1, date.AddDays(-1), ReminderEnabled: true, RepeatReminder: new(480))).Value;
        var due = now.AddMinutes(-5);
        var reminder = SentReminder.CreateRepeat(habit.Id, date, due, due.AddHours(8), due.AddHours(-8));
        var tokens = app.Services.GetRequiredService<IReminderActionTokenService>();
        var token = tokens.Sign(new(user.Id, habit.Id, reminder.Id, due, due.AddHours(8)));
        reminder.PreparePush(user.Id, habit.Title, "Drink water", new Dictionary<string, string> { ["doneToken"] = token });
        reminder.MarkPushSent(now);
        database.Context.AddRange(habit, reminder);
        await database.Context.SaveChangesAsync();

        await SignOutAsync(laptop, keepCurrent);
        (await phone.GetAsync("/api/profile")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await database.Context.PushSubscriptions.AnyAsync()).Should().BeFalse();
        var goal = Goal.Create(user.Id, "Private goal", 42, "times").Value;
        goal.AddHabit(habit);
        database.Context.Goals.Add(goal);
        await database.Context.SaveChangesAsync();
        using var anonymous = app.GetTestClient();
        using var result = await anonymous.PostAsJsonAsync("/api/reminders/done", new { token });

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        result.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await result.Content.ReadAsStringAsync()).Should().Contain("INVALID_REMINDER_ACTION").And.NotContain(goal.Title);
        (await database.Context.HabitLogs.AnyAsync()).Should().BeFalse();
        (await database.Context.Goals.AsNoTracking().SingleAsync()).CurrentValue.Should().Be(0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ExportInProgress_CannotDownloadNewGoalsAfterLogout(bool keepCurrent, bool deploying)
    {
        const string path = "/api/profile/export";
        var start = new DateOnly(2025, 1, 1);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Read",
            FrequencyUnit.Day, 1, start)).Value;
        database.Context.Habits.Add(habit);
        for (var day = 0; day < 300; day++)
            database.Context.HabitLogs.Add(habit.Log(start.AddDays(day), new string('x', 950)).Value);
        await database.Context.SaveChangesAsync();

        await using var previous = await StartPreviousHostAsync(deploying);
        using var phone = (previous ?? app).GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(phone, laptop);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var download = await phone.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        download.EnsureSuccessStatusCode();
        await using var stream = await download.Content.ReadAsStreamAsync(ct);
        var prefix = new byte[100];
        await stream.ReadExactlyAsync(prefix, ct);
        System.Text.Encoding.UTF8.GetString(prefix).Should().Contain("exportedAtUtc");
        using var keptDownload = keepCurrent ? await laptop.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct) : null;

        previous?.Lifetime.StopApplication();
        await SignOutAsync(laptop, keepCurrent);
        (await RetryAsync(phone, HttpMethod.Get, path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var goal = Goal.Create(user.Id, "Private goal after logout", 42, "times").Value;
        database.Context.Goals.Add(goal);
        await database.Context.SaveChangesAsync();

        using var remaining = new MemoryStream();
        var interrupted = false;
        try
        {
            await stream.CopyToAsync(remaining, ct);
        }
        catch (IOException)
        {
            interrupted = true;
        }

        var received = System.Text.Encoding.UTF8.GetString(remaining.ToArray());
        received.Contains(goal.Title, StringComparison.Ordinal).Should().BeFalse();
        interrupted.Should().BeTrue();
        if (keptDownload is not null)
        {
            var export = await keptDownload.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(ct);
            export.GetProperty("habits")[0].GetProperty("logs").GetArrayLength().Should().Be(300);
            (await laptop.GetStringAsync(path, ct)).Should().Contain(goal.Title);
        }
    }

    private sealed class PauseRankingRead(LogoutAllInFlightTests fixture) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("WITH eligible AS MATERIALIZED", StringComparison.Ordinal)
                && fixture.authenticated.TrySetResult())
                await fixture.resume.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    [Theory]
    [InlineData("device", false, false)]
    [InlineData("oauth", false, false)]
    [InlineData("device", true, false)]
    [InlineData("oauth", true, false)]
    [InlineData("personal", true, false)]
    [InlineData("current", true, false)]
    [InlineData("device", true, true)]
    [InlineData("device", false, true)]
    [InlineData("oauth", true, true)]
    [InlineData("personal", true, true)]
    [InlineData("current", true, true)]
    public async Task PendingRanking_OnlyRetainedAccessCanReadNewHabits(string credential, bool duringQuery, bool deploying)
    {
        await using var previous = await StartPreviousHostAsync(deploying);
        using var client = (previous ?? app).GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(client, laptop);
        if (credential is "oauth" or "personal")
            await AuthorizeChatAsync(client, credential == "oauth", readHabits: true);

        if (credential == "current") client.DefaultRequestHeaders.Authorization = laptop.DefaultRequestHeaders.Authorization;
        var revoked = credential is "device" or "oauth";
        var date = new DateOnly(2026, 11, 12);
        var query = new HabitRankingRequest(date, date.AddDays(1));
        const string path = "/api/chat/habit-ranking/query";
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(query) };
        if (!duringQuery)
            request.Headers.Add("Pause-After-Authentication", "true");
        const string title = "Private habit after sign-out";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = client.SendAsync(request, timeout.Token);
        try
        {
            await authenticated.Task.WaitAsync(timeout.Token);
            previous?.Lifetime.StopApplication();
            await SignOutAsync(laptop, true);
            if (revoked)
                (await RetryAsync(client, HttpMethod.Post, path, JsonContent.Create(query))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, title,
                FrequencyUnit.Day, 1, date)).Value;
            database.Context.AddRange(habit, habit.Log(date).Value);
            await database.Context.SaveChangesAsync();
        }
        finally
        {
            resume.SetResult();
        }

        using var response = await pending;
        using var retained = await laptop.PostAsJsonAsync(path, query);
        (await retained.EnsureSuccessStatusCode().Content.ReadAsStringAsync()).Should().Contain(title);
        var body = await response.Content.ReadAsStringAsync();
        if (revoked)
        {
            using var assertions = new FluentAssertions.Execution.AssertionScope();
            body.Should().NotContain(title);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        else
        {
            response.EnsureSuccessStatusCode();
            body.Should().Contain(title);
        }
    }

    [Theory]
    [InlineData("device", false)]
    [InlineData("oauth", false)]
    [InlineData("personal", false)]
    [InlineData("device", true)]
    [InlineData("oauth", true)]
    [InlineData("personal", true)]
    public async Task PendingMcpResponse_OnlyPersonalKeysRemainConnected(string credential, bool deploying)
    {
        await using var previous = await StartPreviousHostAsync(deploying);
        using var client = (previous ?? app).GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(client, laptop);
        if (credential != "device")
            await AuthorizeChatAsync(client, credential == "oauth", readHabits: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        request.Headers.Add("Pause-After-Authentication", "true");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = deploying
            ? client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            : client.SendAsync(request, timeout.Token);
        try
        {
            await authenticated.Task.WaitAsync(timeout.Token);
            previous?.Lifetime.StopApplication();
            await SignOutAsync(laptop, true);
        }
        finally
        {
            resume.SetResult();
        }

        if (credential == "personal")
        {
            using var response = await pending;
            (await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync()).Should().Be(user.Id.ToString());
        }
        else
        {
            (await RetryAsync(client, HttpMethod.Get, "/mcp")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            if (deploying)
            {
                using var response = await pending;
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var firstByte = new byte[1];
                await FluentActions.Awaiting(() => stream.ReadExactlyAsync(firstByte, timeout.Token).AsTask())
                    .Should().ThrowAsync<IOException>();
            }
            else
            {
                await FluentActions.Awaiting(() => pending).Should().ThrowAsync<TaskCanceledException>();
            }
            timeout.IsCancellationRequested.Should().BeFalse();
        }
    }

    private async Task AuthorizeChatAsync(HttpClient client, bool oauth, bool readHabits = false)
    {
        user.GrantLifetimePro();
        var (key, raw) = ApiKey.Create(user.Id, "Chat",
            readHabits ? [AgentScopes.ChatInteract, AgentScopes.ReadHabits] : [AgentScopes.ChatInteract],
            oauthFamilyId: oauth ? Guid.NewGuid() : null).Value;
        database.Context.ApiKeys.Add(key);
        await database.Context.SaveChangesAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", raw);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task OpenChatAfterLogout_OnlyPersonalKeysReceiveTheReply(bool oauth, bool keepCurrent, bool deploying)
    {
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(phone, laptop);
        await using var previous = await StartPreviousHostAsync(deploying);
        using var client = (previous ?? app).GetTestClient();
        await AuthorizeChatAsync(client, oauth);
        const string path = "/api/chat/stream";
        const string key = "open-chat";
        var command = new ProcessUserChatCommand(user.Id, "Show my habits",
            AuthMethod: oauth ? AgentAuthMethod.OAuth : AgentAuthMethod.ApiKey, GrantedScopes: [AgentScopes.ChatInteract]);
        var turn = ChatTurn.Create(user.Id, ChatTurnIdentity.HashKey(key),
            ChatTurnIdentity.Fingerprint(command), DateTime.UtcNow.AddMinutes(2));
        database.Context.ChatTurns.Add(turn);
        await database.Context.SaveChangesAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new MultipartFormDataContent { { new StringContent(command.Message), "message" } }
        };
        request.Headers.Add("Idempotency-Key", key);
        using var open = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await using var stream = await open.EnsureSuccessStatusCode().Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        (await reader.ReadLineAsync(ct)).Should().Contain(turn.Id.ToString()).And.Contain("running");
        previous?.Lifetime.StopApplication();
        await SignOutAsync(laptop, keepCurrent);
        if (oauth)
            (await RetryAsync(client, HttpMethod.Post, path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        else
        {
            using var retained = await RetryAsync(client, HttpMethod.Get, "/mcp");
            (await retained.EnsureSuccessStatusCode().Content.ReadAsStringAsync(ct)).Should().Be(user.Id.ToString());
        }

        const string reply = "Private reply after logout";
        turn.Complete(JsonSerializer.Serialize(new { type = "final", reply }));
        await database.Context.SaveChangesAsync(ct);
        if (!oauth)
        {
            (await reader.ReadToEndAsync(ct)).Should().Contain(reply);
            return;
        }

        var received = new List<string>();
        async Task ReadUntilClosed()
        {
            while (await reader.ReadLineAsync(ct) is { } line)
                received.Add(line);
        }
        await FluentActions.Awaiting(ReadUntilClosed).Should().ThrowAsync<IOException>();
        received.Should().NotContain(line => line.Contains(reply, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/api/profile/export", false)]
    [InlineData("/api/chat/stream", false)]
    [InlineData("/api/chat/stream", true)]
    public async Task StreamAuthenticatedBeforeLogout_CannotStartAfterSignOut(string path, bool oauth)
    {
        using var phone = app.GetTestClient();
        using var laptop = app.GetTestClient();
        await SignInBothDevicesAsync(phone, laptop);
        if (oauth)
            await AuthorizeChatAsync(phone, true);
        using var request = new HttpRequestMessage(path == "/api/profile/export" ? HttpMethod.Get : HttpMethod.Post, path);
        request.Headers.Add("Pause-After-Authentication", "true");
        var pending = phone.SendAsync(request);
        try
        {
            await authenticated.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await SignOutAsync(laptop, true);
        }
        finally
        {
            resume.SetResult();
        }

        using var response = await pending;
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

    private async Task<WebApplication?> StartPreviousHostAsync(bool deploying)
    {
        if (!deploying) return null;
        var previous = CreateApi();
        await previous.StartAsync();
        return previous;
    }

    private async Task<HttpResponseMessage> RetryAsync(HttpClient device, HttpMethod method, string path, HttpContent? content = null)
    {
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = device.DefaultRequestHeaders.Authorization;
        using var request = new HttpRequestMessage(method, path) { Content = content };
        return await client.SendAsync(request);
    }

    private WebApplication CreateApi(AuthValidationCache? cache = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration["Jwt:SecretKey"] = new string('s', 48);
        builder.Configuration["Jwt:Issuer"] = "test";
        builder.Configuration["Jwt:Audience"] = "test";
        builder.Configuration["Jwt:ExpiryMinutes"] = "15";
        builder.Configuration["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=test;Username=test";
        builder.AddOrbitDatabase().AddOrbitAuthentication();
        var services = builder.Services;
        services.AddHttpContextAccessor();
        services.AddOrbitShutdownDrain();
        services.AddSingleton<IImageValidationService, ImageValidationService>();
        services.AddSingleton<IEncryptionService, EncryptionService>();
        services.AddSingleton<IProductAnalytics, NoOpProductAnalytics>();
        services.AddSingleton<IHabitRankingTokenService, HabitRankingTokenService>();
        services.AddDistributedMemoryCache();
        services.AddScoped<IDesktopHandoffStore, DesktopHandoffStore>();
        services.AddSingleton<IReminderActionTokenService, ReminderActionTokenService>();
        services.AddScoped<LogHabitRepositories>();
        services.AddScoped<LogHabitServices>();
        services.AddControllers().AddApplicationPart(typeof(NotificationController).Assembly);
        services.AddApiVersioning(options =>
        {
            options.DefaultApiVersion = new ApiVersion(1, 0);
            options.AssumeDefaultVersionWhenUnspecified = true;
            options.ApiVersionReader = new HeaderApiVersionReader("api-version");
        }).AddMvc();
        services.AddScoped(_ => database.CreateContext());
        services.AddScoped<IAgentAuditService, AgentAuditService>();
        services.AddSingleton<IDistributedRateLimitService>(new DistributedRateLimitService(rates, TimeProvider.System));
        services.AddSingleton<BffClientIpResolver>();
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<SubscribePushCommand>());
        services.AddHttpClient();
        services.AddSingleton<IDisposableEmailDomains, DisposableEmailDomainList>();
        services.AddScoped<IEmailChallengeStore, PostgresEmailChallengeStore>();
        services.AddSingleton<IBackgroundJobClient, PostgresOrbitApp.RecordingJobClient>();
        services.AddScoped<IOAuthStateStore, OAuthStateStore>();
        services.AddScoped<OAuthAuthorizationStore>();
        services.AddScoped<IValidator<OAuthClientMetadataDocument>, OAuthClientMetadataDocumentValidator>();
        services.AddScoped<IOAuthClientMetadataService, OAuthClientMetadataService>();
        services.AddScoped<IApiKeyUsageTracker, ApiKeyUsageTracker>();
        if (cache is not null)
        {
            services.AddSingleton(cache);
            services.AddSingleton<IAccountEventBus>(bus);
        }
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
