using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Application.Auth.Services;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public class PostgresEmailChallengeStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndependentProviders_SerializeCompetingConfirmationsAndShareTheAttemptBudget(bool correctCode)
    {
        using var database = new SqliteOrbitDbContextFactory(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sqlite"));
        using var first = Provider(database);
        using var second = Provider(database);
        using var issuer = first.CreateScope();
        var challenges = issuer.ServiceProvider.GetRequiredService<IEmailChallengeStore>();
        (await challenges.IssueAsync(EmailChallengeOperation.SignIn, "parallel@example.com", "123456")).IsSuccess.Should().BeTrue();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmations = Enumerable.Range(0, correctCode ? 2 : 10).Select(index => Task.Run(async () =>
        {
            await start.Task;
            using var scope = (index % 2 == 0 ? first : second).CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IEmailChallengeStore>()
                .ConfirmAsync(EmailChallengeOperation.SignIn, "parallel@example.com", correctCode ? "123456" : "000000");
        })).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(confirmations);
        using var reader = database.CreateContext();
        var row = await reader.EmailChallenges.AsNoTracking().SingleAsync();
        if (correctCode)
        {
            results.Count(result => result.IsSuccess).Should().Be(1);
            row.Consumed.Should().BeTrue();
            row.Attempts.Should().Be(0);
        }
        else
        {
            results.Should().OnlyContain(result => result.IsFailure);
            results.Count(result => result.ErrorCode == "INVALID_VERIFICATION_CODE").Should().Be(3);
            results.Count(result => result.ErrorCode == "CODE_EXPIRED").Should().Be(7, "the code is dead after its third wrong try");
            results.Select(result => result.ErrorFields!["attemptsLeft"]).Order().Should().Equal(0, 0, 0, 0, 0, 0, 0, 0, 1, 2);
            row.Attempts.Should().Be(3);
            row.CodeAttempts.Should().Be(3);
            var dead = await challenges.ConfirmAsync(EmailChallengeOperation.SignIn, "parallel@example.com", "123456");
            dead.ErrorCode.Should().Be("CODE_EXPIRED");
            dead.ErrorFields!["attemptsLeft"].Should().Be(0);
        }
    }

    private static ServiceProvider Provider(SqliteOrbitDbContextFactory database) => new ServiceCollection()
        .AddScoped(_ => database.CreateContext())
        .AddScoped<IUnitOfWork>(services => new UnitOfWork(services.GetRequiredService<OrbitDbContext>(), new DatabaseConnectionSettings()))
        .AddSingleton<TimeProvider>(TimeProvider.System)
        .AddSingleton(Options.Create(new JwtSettings { SecretKey = "unit-test-challenge-secret-at-least-32-bytes", Issuer = "test", Audience = "test" }))
        .AddScoped<IEmailChallengeStore, IndependentEmailChallengeStore>()
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    [Fact]
    public async Task SeparateContexts_KeepHashesCooldownAttemptsAndConsumption()
    {
        using var database = new SqliteOrbitDbContextFactory();
        const string email = "user@example.com";
        const string code = "123456";
        using (var issuer = database.CreateContext())
        {
            (await Store(issuer).IssueAsync(EmailChallengeOperation.SignIn, email, code)).IsSuccess.Should().BeTrue();
        }
        using (var verifier = database.CreateContext())
        {
            var store = Store(verifier);
            (await store.IssueAsync(EmailChallengeOperation.SignIn, email)).ErrorCode.Should().Be("CODE_REQUEST_COOLDOWN");
            var row = await verifier.EmailChallenges.AsNoTracking().SingleAsync();
            row.CodeHash.Should().HaveCount(32);
            row.CodeHash.Should().NotEqual(System.Text.Encoding.UTF8.GetBytes(code));
            (await store.ConfirmAsync(EmailChallengeOperation.SignIn, email, "000000")).IsFailure.Should().BeTrue();
        }
        using (var verifier = database.CreateContext())
        {
            (await verifier.EmailChallenges.SingleAsync()).Attempts.Should().Be(1);
            (await Store(verifier).ConfirmAsync(EmailChallengeOperation.SignIn, email, code)).IsSuccess.Should().BeTrue();
        }
        using (var verifier = database.CreateContext())
            (await Store(verifier).ConfirmAsync(EmailChallengeOperation.SignIn, email, code)).IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task FixedCode_SkipsSixtySecondCooldownWhileRandomCodeEnforcesExactBoundaryAndAttemptLockHolds()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var clock = new TestClock();
        const string fixedEmail = "smoke@useorbit.org";
        const string fixedCode = "428913";

        using (var first = database.CreateContext())
        {
            (await Store(first, clock).IssueAsync(EmailChallengeOperation.SignIn, fixedEmail, fixedCode)).IsSuccess.Should().BeTrue();
            (await Store(first, clock).ConfirmAsync(EmailChallengeOperation.SignIn, fixedEmail, fixedCode)).IsSuccess.Should().BeTrue();
        }

        clock.Advance(TimeSpan.FromSeconds(55));
        using (var second = database.CreateContext())
        {
            (await Store(second, clock).IssueAsync(EmailChallengeOperation.SignIn, fixedEmail, fixedCode)).IsSuccess.Should().BeTrue();
            (await Store(second, clock).ConfirmAsync(EmailChallengeOperation.SignIn, fixedEmail, fixedCode)).IsSuccess.Should().BeTrue();
        }

        using (var locked = database.CreateContext())
        {
            var store = Store(locked, clock);
            (await store.IssueAsync(EmailChallengeOperation.SignIn, fixedEmail, fixedCode)).IsSuccess.Should().BeTrue();
            for (var attempt = 0; attempt < 3; attempt++)
                (await store.ConfirmAsync(EmailChallengeOperation.SignIn, fixedEmail, "000000")).IsFailure.Should().BeTrue();
            (await store.ConfirmAsync(EmailChallengeOperation.SignIn, fixedEmail, fixedCode)).ErrorCode.Should().Be("CODE_EXPIRED");
            (await store.IssueAsync(EmailChallengeOperation.SignIn, fixedEmail, fixedCode)).IsSuccess.Should().BeTrue();
            (await store.ConfirmAsync(EmailChallengeOperation.SignIn, fixedEmail, fixedCode)).IsSuccess.Should().BeTrue();
        }

        const string emailedUser = "person@example.com";
        using (var firstEmail = database.CreateContext())
            (await Store(firstEmail, clock).IssueAsync(EmailChallengeOperation.SignIn, emailedUser)).IsSuccess.Should().BeTrue();

        clock.Advance(TimeSpan.FromSeconds(59));
        using (var beforeBoundary = database.CreateContext())
            (await Store(beforeBoundary, clock).IssueAsync(EmailChallengeOperation.SignIn, emailedUser)).ErrorCode.Should().Be("CODE_REQUEST_COOLDOWN");

        clock.Advance(TimeSpan.FromSeconds(1));
        using (var atBoundary = database.CreateContext())
            (await Store(atBoundary, clock).IssueAsync(EmailChallengeOperation.SignIn, emailedUser)).IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(EmailChallengeOperation.SignIn)]
    [InlineData(EmailChallengeOperation.AccountDeletion)]
    [InlineData(EmailChallengeOperation.ApiKeyManagement)]
    public async Task ThirdWrongTry_KillsTheCodeAndTheNewCodeOfTheNextMinuteSignsIn(EmailChallengeOperation operation)
    {
        using var database = new SqliteOrbitDbContextFactory();
        var clock = new TestClock();
        const string email = "person@example.com";
        string first;
        using (var issuer = database.CreateContext())
            first = (await Store(issuer, clock).IssueAsync(operation, email)).Value;

        foreach (var attemptsLeft in new[] { 2, 1, 0 })
        {
            using var verifier = database.CreateContext();
            var wrong = await Store(verifier, clock).ConfirmAsync(operation, email, first == "000000" ? "111111" : "000000");
            wrong.ErrorCode.Should().Be("INVALID_VERIFICATION_CODE");
            wrong.ErrorFields!["attemptsLeft"].Should().Be(attemptsLeft);
            wrong.ErrorFields.Should().NotContainKey("retryAfterSeconds");
        }
        using (var verifier = database.CreateContext())
        {
            var dead = await Store(verifier, clock).ConfirmAsync(operation, email, first);
            dead.ErrorCode.Should().Be("CODE_EXPIRED", "the installed phone apps show a dead code with the way to a new code");
            dead.ErrorFields!["attemptsLeft"].Should().Be(0);
        }

        clock.Advance(TimeSpan.FromSeconds(59));
        using (var issuer = database.CreateContext())
            (await Store(issuer, clock).IssueAsync(operation, email)).ErrorCode.Should().Be("CODE_REQUEST_COOLDOWN");
        clock.Advance(TimeSpan.FromSeconds(1));
        string second;
        using (var issuer = database.CreateContext())
            second = (await Store(issuer, clock).IssueAsync(operation, email)).Value;
        using (var verifier = database.CreateContext())
            (await Store(verifier, clock).ConfirmAsync(operation, email, second)).IsSuccess.Should().BeTrue();
        using var reader = database.CreateContext();
        var row = await reader.EmailChallenges.AsNoTracking().SingleAsync();
        row.Attempts.Should().Be(0, "a correct code clears the tries of the hour");
        row.CodeAttempts.Should().Be(0);
    }

    [Fact]
    public async Task TenthWrongTryInOneHour_StopsCodesAndNewCodesForTheRestOfThatHour()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var clock = new TestClock();
        const string email = "person@example.com";
        const string code = "123456";
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var context = database.CreateContext();
            var store = Store(context, clock);
            if (attempt % 3 == 1)
                (await store.IssueAsync(EmailChallengeOperation.SignIn, email, code)).IsSuccess.Should().BeTrue();
            var wrong = await store.ConfirmAsync(EmailChallengeOperation.SignIn, email, "000000");
            wrong.ErrorCode.Should().Be(attempt == 10 ? "TOO_MANY_ATTEMPTS" : "INVALID_VERIFICATION_CODE");
            clock.Advance(TimeSpan.FromMinutes(2));
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        using (var context = database.CreateContext())
        {
            var store = Store(context, clock);
            var refused = await store.IssueAsync(EmailChallengeOperation.SignIn, email);
            refused.ErrorCode.Should().Be("TOO_MANY_ATTEMPTS", "no code and no email goes out while the address is stopped");
            refused.ErrorFields!["retryAfterSeconds"].Should().Be((60 - 21) * 60);
            var locked = await store.ConfirmAsync(EmailChallengeOperation.SignIn, email, code);
            locked.ErrorCode.Should().Be("TOO_MANY_ATTEMPTS");
            locked.ErrorFields!["retryAfterSeconds"].Should().Be((60 - 21) * 60);
            (await store.IssueAsync(EmailChallengeOperation.AccountDeletion, email)).IsSuccess.Should().BeTrue("each operation keeps its own count");
        }

        clock.Advance(TimeSpan.FromMinutes(39));
        string fresh;
        using (var context = database.CreateContext())
            fresh = (await Store(context, clock).IssueAsync(EmailChallengeOperation.SignIn, email)).Value;
        using (var context = database.CreateContext())
            (await Store(context, clock).ConfirmAsync(EmailChallengeOperation.SignIn, email, fresh)).IsSuccess
                .Should().BeTrue("the hour of the first wrong try ended");
    }

    [Fact]
    public async Task ExpiredCodeRow_StaysUntilTheHourOfItsWrongTriesEnds()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var clock = new TestClock();
        using (var context = database.CreateContext())
        {
            var store = Store(context, clock);
            await store.IssueAsync(EmailChallengeOperation.SignIn, "person@example.com", "123456");
            await store.ConfirmAsync(EmailChallengeOperation.SignIn, "person@example.com", "000000");
        }
        var services = new ServiceCollection().AddScoped(_ => database.CreateContext()).BuildServiceProvider();
        var cleanup = new AuthStateCleanupService(services.GetRequiredService<IServiceScopeFactory>(), clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthStateCleanupService>.Instance);

        clock.Advance(TimeSpan.FromMinutes(59));
        await cleanup.RunAsync(CancellationToken.None);
        using (var reader = database.CreateContext())
            (await reader.EmailChallenges.CountAsync()).Should().Be(1);
        clock.Advance(TimeSpan.FromMinutes(2));
        await cleanup.RunAsync(CancellationToken.None);
        using (var reader = database.CreateContext())
            (await reader.EmailChallenges.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Grant_ConditionalDeleteSpendsItOnceAcrossContexts()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var userId = Guid.NewGuid();
        using (var issuer = database.CreateContext())
            await Store(issuer).AuthorizeOnceAsync(EmailChallengeOperation.ApiKeyManagement, userId, TimeSpan.FromMinutes(5));
        using (var reader = database.CreateContext())
        {
            var store = Store(reader);
            (await store.HasAuthorizationAsync(EmailChallengeOperation.ApiKeyManagement, userId)).Should().BeTrue();
            (await store.TryConsumeAuthorizationAsync(EmailChallengeOperation.ApiKeyManagement, userId)).Should().BeTrue();
        }
        using var next = database.CreateContext();
        (await Store(next).TryConsumeAuthorizationAsync(EmailChallengeOperation.ApiKeyManagement, userId)).Should().BeFalse();
    }

    private static Orbit.Infrastructure.Services.PostgresEmailChallengeStore Store(OrbitDbContext db, TimeProvider? clock = null) => new(
        db, new UnitOfWork(db, new DatabaseConnectionSettings()),
        Options.Create(new JwtSettings { SecretKey = "unit-test-challenge-secret-at-least-32-bytes", Issuer = "test", Audience = "test" }), clock ?? TimeProvider.System);
    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _nowAtUtc = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _nowAtUtc;
        public void Advance(TimeSpan duration) => _nowAtUtc = _nowAtUtc.Add(duration);
    }
}
