using FluentAssertions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public sealed class DisposableEmailSignInTests : IDisposable
{
    private const string Email = "person@x.mailinator.com";
    private readonly SqliteOrbitDbContextFactory _database = new();
    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();

    [Theory]
    [InlineData("send-code"), InlineData("verify-code"), InlineData("google"), InlineData("apple")]
    public async Task NewAccount_OnListedDomain_IsRefused(string method)
    {
        var result = await SignInAsync(method);

        result.ErrorCode.Should().Be(ErrorCodes.DisposableEmail);
        (await _database.Context.Users.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        _jobs.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("send-code"), InlineData("verify-code"), InlineData("google"), InlineData("apple")]
    public async Task ExistingAccount_OnListedDomain_SignsIn(string method)
    {
        _database.Context.Users.Add(User.Create("Existing", Email).Value);
        await _database.Context.SaveChangesAsync();

        var result = await SignInAsync(method);

        result.IsSuccess.Should().BeTrue(result.Error);
    }

    public void Dispose() => _database.Dispose();

    private async Task<Result> SignInAsync(string method)
    {
        using var context = _database.CreateContext();
        var list = new DisposableEmailDomainList(Substitute.For<IHttpClientFactory>(), NullLogger<DisposableEmailDomainList>.Instance);
        var users = new AuthUserStore(context, list);
        var work = new UnitOfWork(context, new DatabaseConnectionSettings());
        var sessions = Substitute.For<IAuthSessionService>();
        sessions.CreateSessionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new SessionTokens("access", "refresh")));
        var signupJobs = Substitute.For<ISignupJobDispatcher>();
        var reactivation = new AccountReactivation(Substitute.For<IGenericRepository<OwedSubscriptionCancellation>>());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var challenges = ChallengeTestDatabase.For(cache);
        switch (method)
        {
            case "send-code":
                return await new SendCodeCommandHandler(challenges.Store(), ChallengeTestDatabase.Environment(), _jobs, users)
                    .Handle(new SendCodeCommand(Email), CancellationToken.None);
            case "verify-code":
                challenges.Seed($"verify:{Email}", "123456");
                return await new VerifyCodeCommandHandler(challenges.Store(), users, work, sessions, signupJobs, _jobs, reactivation)
                    .Handle(new VerifyCodeCommand(Email, "123456"), CancellationToken.None);
            case "google":
                return await new GoogleSignInFlow(users, work, sessions, signupJobs, _jobs, reactivation)
                    .CompleteAsync(Email, "Person", "en", null, null, null, CancellationToken.None);
            default:
                return await new AppleSignInFlow(new GenericRepository<User>(context), users, work, sessions, signupJobs, _jobs, reactivation)
                    .CompleteAsync(new AppleIdentity("subject", Email, true, "refresh", "client"), null, "en", null, CancellationToken.None);
        }
    }
}
