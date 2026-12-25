using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Behaviors;
using Orbit.Application.Referrals.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Commands;

/// <summary>The app asks for the code while the jobs of the signup still write the same user row.</summary>
public class ReferralCodeConcurrencyTests
{
    [Fact]
    public async Task ReferralCode_WhileSignupWritesTheUser_SavesOneTimeAndKeepsBothWrites()
    {
        await using var database = new UserRowConcurrencyHarness(user => user.SetTimeZone("America/Sao_Paulo"));
        var user = User.Create("Referral user", "referral@example.com").Value;
        await database.SeedAsync(user);

        var result = await SendAsync(database, user.Id);

        result.IsSuccess.Should().BeTrue();
        database.SaveAttempts.Should().Be(1);
        database.ConcurrentWrites.Should().Be(1);
        await using var verify = database.CreateContext();
        var saved = await verify.Users.SingleAsync();
        saved.ReferralCode.Should().Be(result.Value);
        saved.TimeZone.Should().Be("America/Sao_Paulo");
    }

    [Fact]
    public async Task ReferralCode_WhenAnotherRequestCreatedItFirst_ReturnsThatCode()
    {
        await using var database = new UserRowConcurrencyHarness(user => user.SetReferralCode("OTHERONE"));
        var user = User.Create("Referral user", "referral@example.com").Value;
        await database.SeedAsync(user);

        var result = await SendAsync(database, user.Id);

        result.Value.Should().Be("OTHERONE");
        database.SaveAttempts.Should().Be(0);
        await using var verify = database.CreateContext();
        (await verify.Users.SingleAsync()).ReferralCode.Should().Be("OTHERONE");
    }

    private static Task<Result<string>> SendAsync(UserRowConcurrencyHarness database, Guid userId)
    {
        var handler = new GetOrCreateReferralCodeCommandHandler(new GenericRepository<User>(database.Context), database.Work);
        var command = new GetOrCreateReferralCodeCommand(userId);
        return new ConcurrencyRetryBehavior<GetOrCreateReferralCodeCommand, Result<string>>(database.Work)
            .Handle(command, ct => handler.Handle(command, ct), default);
    }
}
