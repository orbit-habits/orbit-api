using System.Reflection;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Habits.Services;

public sealed class AppListOrderTakesWholeAccountTests
{
    [Fact]
    public void RankingMethodsAndSameTitlePlaces_TakeNoHabitSequenceOtherThanAccountHabits()
    {
        var accountHabits = typeof(HabitAppListOrder).Assembly.GetType("Orbit.Application.Habits.Services.AccountHabits");
        var rankingMethods = typeof(HabitAppListOrder)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.Name != nameof(HabitAppListOrder.Level))
            .ToArray();
        var constructors = typeof(SameTitlePlaces)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance);

        rankingMethods.Select(method => method.Name).Should()
            .Contain([nameof(HabitAppListOrder.Order), nameof(HabitAppListOrder.SameTitleGroup)]);
        constructors.Should().NotBeEmpty();

        var offending = rankingMethods.Cast<MethodBase>().Concat(constructors)
            .SelectMany(member => member.GetParameters()
                .Where(parameter => parameter.ParameterType != accountHabits
                    && typeof(IEnumerable<Habit>).IsAssignableFrom(parameter.ParameterType))
                .Select(parameter => $"{member.DeclaringType!.Name}.{member.Name}({parameter.ParameterType.Name} {parameter.Name})"))
            .ToArray();

        offending.Should().BeEmpty();
        accountHabits.Should().NotBeNull();
        accountHabits!.IsSealed.Should().BeTrue();
        accountHabits.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Should().BeEmpty();
        var factories = accountHabits.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == accountHabits)
            .ToArray();
        factories.Select(method => method.Name).Should().Equal("Of");
        factories[0].GetParameters().Select(parameter => parameter.ParameterType).Should().Equal(typeof(IReadOnlyList<Habit>));
    }
}
