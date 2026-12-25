using System.Linq.Expressions;
using FluentAssertions;
using NSubstitute;
using Microsoft.Extensions.Logging;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    private Habit[] SetupExistingParents(string language)
    {
        SetupPortugueseAccount();
        var user = User.Create("Test", "parents@example.com").Value;
        user.SetLanguage(language);
        SetupUserAndPayGate(user);
        var parents = new[] { CreateHabit("Post Lunch"), CreateHabit("Before Bed") };
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => parents.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => parents.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        return parents;
    }
}
