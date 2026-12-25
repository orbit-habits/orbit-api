using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Orbit.Domain.Entities;

namespace Orbit.Infrastructure.Tests.Guards;

public sealed class RecordedModelContextBoundaryTests
{
    [Fact]
    public void ModelContextColumn_IsOutOfReachOfTheApplication()
    {
        var domain = typeof(ConversationTurn).Assembly;
        var column = typeof(ConversationTurn).GetProperty("ModelContextJson",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        column.Should().NotBeNull();
        column!.GetMethod!.IsPublic.Should().BeFalse();
        column.SetMethod!.IsPublic.Should().BeFalse();

        domain.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => new AssemblyName(attribute.AssemblyName).Name)
            .Should().NotContain("Orbit.Application");
    }
}
