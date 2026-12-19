using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// A refused call goes back to the model with the field that is wrong and the shape that the server takes
/// (thomasluizon/orbit-tickets#2877).
/// </summary>
public class ChangeListRefusalRepairTests
{
    [Fact]
    public async Task ErrorOf_AWeeklyCallWithChosenWeekdaysNamesDaysAndTheShapeToSend()
    {
        var error = await RefusalOfAsync("""
            {"habits":[{"title":"Lixo","frequency_unit":"Week","frequency_quantity":3,"days":["Monday","Wednesday","Friday"]}]}
            """);

        error.Code.Should().Be(DomainErrors.DaysRequireQuantityOne.Code);
        error.Path.Should().Be("days");
        error.Message.Should().Contain("frequency_unit=Day, frequency_quantity=1")
            .And.Contain(HabitModelInstructions.WeekdayShape);
    }

    [Fact]
    public async Task ErrorOf_AWrongNestedFieldIsNamedByItsLeafPathAndForm()
    {
        var error = await RefusalOfAsync("""
            {"habits":[{"title":"Lixo","frequency_unit":"Day","frequency_quantity":1,"days":["Seg"],"due_time":"17h"}]}
            """);

        error.Code.Should().Be(ChangeListCompiler.InvalidArguments);
        error.Path.Should().Be("habits[0].days[0]");
        error.Message.Should().Contain("habits[0].days[0] takes Sunday, Monday")
            .And.Contain("habits[0].due_time takes HH:mm");
    }

    private static async Task<ChangeError> RefusalOfAsync(string arguments)
    {
        using var pipeline = new ChatToolPipeline();
        using var document = JsonDocument.Parse(arguments);
        var check = await new BulkCreateHabitsTool(pipeline.Mediator)
            .CheckArgumentsAsync(document.RootElement, pipeline.User.Id, CancellationToken.None);
        check.IsFailure.Should().BeTrue();
        return ChangeListCompiler.ErrorOf("lixo", null, new AiToolCallResult("bulk_create_habits", "lixo", false, null, null,
            check.Error), check.ErrorCode);
    }
}
