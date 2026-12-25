using FluentAssertions;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Tests.Commands.Habits;

public class HabitCopyIdempotencyTests
{
    [Theory]
    [InlineData(typeof(CreateSubHabitCommand))]
    [InlineData(typeof(DuplicateHabitCommand))]
    public void ACommandThatThePhoneQueues_AnswersAReplayFromTheLedger(Type command) =>
        command.Should().Implement<IIdempotentCommand>();
}
