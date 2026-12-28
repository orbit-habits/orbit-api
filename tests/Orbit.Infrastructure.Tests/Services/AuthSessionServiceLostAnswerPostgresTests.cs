using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>
/// A renewal whose answer never reached the device keeps the session, and a token older than the predecessor still ends it.
/// Each call opens its own context, as each HTTP request of the API does.
/// </summary>
public class AuthSessionServiceLostAnswerPostgresTests
{
    private const string SignInToken = "sign-in-refresh-token";

    [PostgresFact]
    public Task OneLostAnswer_TheSessionStaysAlive() => PostgresTestDatabase.WithDatabase(async database =>
    {
        var connection = database.Database.GetConnectionString()!;
        var (userId, sessionId) = await SeedAsync(connection);

        var lost = await RefreshAsync(connection, SignInToken);
        lost.IsSuccess.Should().BeTrue();

        var recovered = await RefreshAsync(connection, SignInToken);
        recovered.IsSuccess.Should().BeTrue();
        recovered.Value.RefreshToken.Should().NotBe(lost.Value.RefreshToken);

        (await IsActiveAsync(connection, sessionId, userId)).Should().BeTrue();
        (await RefreshAsync(connection, recovered.Value.RefreshToken)).IsSuccess.Should().BeTrue();
        (await IsActiveAsync(connection, sessionId, userId)).Should().BeTrue();
    });

    [PostgresFact]
    public Task ThreeLostAnswersInARow_TheSessionStaysAlive() => PostgresTestDatabase.WithDatabase(async database =>
    {
        var connection = database.Database.GetConnectionString()!;
        var (userId, sessionId) = await SeedAsync(connection);

        for (var lostAnswer = 1; lostAnswer <= 3; lostAnswer++)
            (await RefreshAsync(connection, SignInToken)).IsSuccess.Should().BeTrue($"lost answer {lostAnswer} is a renewal the server made");

        var received = await RefreshAsync(connection, SignInToken);
        received.IsSuccess.Should().BeTrue();
        (await RefreshAsync(connection, received.Value.RefreshToken)).IsSuccess.Should().BeTrue();
        (await IsActiveAsync(connection, sessionId, userId)).Should().BeTrue();
    });

    [PostgresFact]
    public Task TokenOlderThanThePredecessor_EndsTheSession() => PostgresTestDatabase.WithDatabase(async database =>
    {
        var connection = database.Database.GetConnectionString()!;
        var (userId, sessionId) = await SeedAsync(connection);
        var second = await RefreshAsync(connection, SignInToken);
        var third = await RefreshAsync(connection, second.Value.RefreshToken);
        third.IsSuccess.Should().BeTrue();

        var reuse = await RefreshAsync(connection, SignInToken);

        reuse.ErrorCode.Should().Be("INVALID_SESSION");
        (await IsActiveAsync(connection, sessionId, userId)).Should().BeFalse();
        (await RefreshAsync(connection, third.Value.RefreshToken)).ErrorCode.Should().Be("INVALID_SESSION");
    });

    [PostgresFact]
    public Task TokenThatWasNeverReceived_EndsTheSessionAfterARecovery() => PostgresTestDatabase.WithDatabase(async database =>
    {
        var connection = database.Database.GetConnectionString()!;
        var (userId, sessionId) = await SeedAsync(connection);
        var neverReceived = await RefreshAsync(connection, SignInToken);
        var recovered = await RefreshAsync(connection, SignInToken);
        recovered.IsSuccess.Should().BeTrue();

        var reuse = await RefreshAsync(connection, neverReceived.Value.RefreshToken);

        reuse.ErrorCode.Should().Be("INVALID_SESSION");
        (await IsActiveAsync(connection, sessionId, userId)).Should().BeFalse();
        (await RefreshAsync(connection, recovered.Value.RefreshToken)).ErrorCode.Should().Be("INVALID_SESSION");
        (await RefreshAsync(connection, SignInToken)).ErrorCode.Should().Be("INVALID_SESSION");
    });

    [PostgresFact]
    public Task PredecessorAfterSignOut_IsRefused() => PostgresTestDatabase.WithDatabase(async database =>
    {
        var connection = database.Database.GetConnectionString()!;
        var (userId, sessionId) = await SeedAsync(connection);
        var lost = await RefreshAsync(connection, SignInToken);
        lost.IsSuccess.Should().BeTrue();

        await using (var context = Context(connection))
            (await Service(context).RevokeSessionAsync(lost.Value.RefreshToken)).IsSuccess.Should().BeTrue();

        (await RefreshAsync(connection, SignInToken)).ErrorCode.Should().Be("INVALID_SESSION");
        (await IsActiveAsync(connection, sessionId, userId)).Should().BeFalse();
    });

    [PostgresFact]
    public Task PredecessorAfterEverySessionEnds_IsRefused() => PostgresTestDatabase.WithDatabase(async database =>
    {
        var connection = database.Database.GetConnectionString()!;
        var (userId, sessionId) = await SeedAsync(connection);
        (await RefreshAsync(connection, SignInToken)).IsSuccess.Should().BeTrue();

        await using (var context = Context(connection))
            (await Service(context).RevokeAllSessionsAsync(userId)).IsSuccess.Should().BeTrue();

        (await RefreshAsync(connection, SignInToken)).ErrorCode.Should().Be("INVALID_SESSION");
        (await IsActiveAsync(connection, sessionId, userId)).Should().BeFalse();
    });

    [PostgresFact]
    public Task TwoRenewalsWithOneTokenInTheSameWrite_TheLoserGetsAConflictAndTheSessionStaysAlive() => PostgresTestDatabase.WithDatabase(async database =>
    {
        var connection = database.Database.GetConnectionString()!;
        var (userId, sessionId) = await SeedAsync(connection);
        Result<SessionTokens>? winner = null;
        var racer = new BeforeFirstSave(async () => winner = await RefreshAsync(connection, SignInToken));

        Result<SessionTokens> loser;
        await using (var context = Context(connection, racer))
            loser = await Service(context).RefreshSessionAsync(SignInToken);

        winner!.IsSuccess.Should().BeTrue();
        loser.IsFailure.Should().BeTrue();
        loser.ErrorCode.Should().Be("CONCURRENT_UPDATE_CONFLICT");
        (await IsActiveAsync(connection, sessionId, userId)).Should().BeTrue();
        (await RefreshAsync(connection, winner.Value.RefreshToken)).IsSuccess.Should().BeTrue();
        (await IsActiveAsync(connection, sessionId, userId)).Should().BeTrue();
    });

    private static async Task<(Guid UserId, Guid SessionId)> SeedAsync(string connection)
    {
        var user = User.Create("Alex", $"{Guid.NewGuid():N}@example.com").Value;
        var session = UserSession.Create(user.Id, Hash(SignInToken), DateTime.UtcNow.AddDays(90)).Value;
        await using var context = Context(connection);
        context.Users.Add(user);
        context.UserSessions.Add(session);
        await context.SaveChangesAsync();
        return (user.Id, session.Id);
    }

    private static async Task<Result<SessionTokens>> RefreshAsync(string connection, string refreshToken)
    {
        await using var context = Context(connection);
        return await Service(context).RefreshSessionAsync(refreshToken);
    }

    private static async Task<bool> IsActiveAsync(string connection, Guid sessionId, Guid userId)
    {
        await using var context = Context(connection);
        return await Service(context).IsSessionActiveAsync(sessionId, userId);
    }

    private static OrbitDbContext Context(string connection, ISaveChangesInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<OrbitDbContext>().UseNpgsql(connection);
        if (interceptor is not null)
            builder.AddInterceptors(interceptor);
        return new OrbitDbContext(builder.Options);
    }

    private static AuthSessionService Service(OrbitDbContext context)
    {
        var tokenService = Substitute.For<ITokenService>();
        tokenService.GenerateToken(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<Guid>()).Returns("access-token");
        return new AuthSessionService(
            new GenericRepository<UserSession>(context),
            new GenericRepository<UserSessionRefreshToken>(context),
            new GenericRepository<User>(context),
            tokenService,
            new UnitOfWork(context, new DatabaseConnectionSettings()),
            Options.Create(new JwtSettings
            {
                SecretKey = "test-secret-key-that-is-at-least-32-bytes-long-for-hmac",
                Issuer = "test-issuer",
                Audience = "test-audience",
                RefreshExpiryDays = 90
            }));
    }

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private sealed class BeforeFirstSave(Func<Task> race) : SaveChangesInterceptor
    {
        private bool _raced;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_raced)
            {
                _raced = true;
                await race();
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
