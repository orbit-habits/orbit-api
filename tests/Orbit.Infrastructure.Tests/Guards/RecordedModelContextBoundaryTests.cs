using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Orbit.Domain.Entities;

namespace Orbit.Infrastructure.Tests.Guards;

public sealed class RecordedModelContextBoundaryTests
{
    [Fact]
    public void RecordedModelContext_EnforcesApplicationCompileBoundary()
    {
        var domain = typeof(ConversationTurn).Assembly;
        var type = domain.GetType("Orbit.Domain.Models.RecordedModelContext");
        type.Should().NotBeNull();
        type!.IsPublic.Should().BeTrue();
        type.IsSealed.Should().BeTrue();
        type.GetMethod(nameof(ToString), Type.EmptyTypes)!.DeclaringType.Should().Be(typeof(object));
        type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(member => member.DeclaringType != typeof(object) && ReturnsString(member))
            .Should().BeEmpty();

        var column = typeof(ConversationTurn).GetProperty("ModelContextJson",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        column.Should().NotBeNull();
        column!.GetMethod!.IsPublic.Should().BeFalse();
        column.SetMethod!.IsPublic.Should().BeFalse();

        domain.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(attribute => new AssemblyName(attribute.AssemblyName).Name)
            .Should().NotContain("Orbit.Application");
    }

    private static bool ReturnsString(MemberInfo member) => (member switch
    {
        PropertyInfo property => property.PropertyType,
        FieldInfo field => field.FieldType,
        MethodInfo method => method.ReturnType,
        _ => typeof(void)
    }) is var t && (t == typeof(string) || t == typeof(Task<string>) || t == typeof(ValueTask<string>));
}
