using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    private static void AssertPreparationGuidance(AiToolRequest request)
    {
        request.SystemPrompt.Should().Contain("A 24-hour restriction is a bounded daily commitment")
            .And.Contain("frequency_unit=Day, frequency_quantity=1, due_date=D-1, end_date=D")
            .And.Contain("frequency_unit=OneTime, due_date=D, due_end_time=T")
            .And.Contain("Do not copy a preceding preparation's start date into a deadline-only item");
        request.SystemPrompt.Should().Contain("each offset governs the action written immediately after it")
            .And.Contain("up to the next offset or the next action without an offset")
            .And.Contain("Never make an offset its own item or move it to another action")
            .And.Contain("Keep the person's own verb, such as stop, don't go, parar com or não ir, rather than a synonym");
        var declarations = request.ToolDeclarations.Select(value => JsonSerializer.SerializeToElement(value))
            .Where(value => value.GetProperty("name").GetString() is "create_habit" or "bulk_create_habits").ToArray();
        declarations.Should().HaveCount(2);
        foreach (var declaration in declarations)
        {
            var schema = declaration.GetProperty("parameters");
            if (schema.GetProperty("properties").TryGetProperty("habits", out var habits))
                schema = habits.GetProperty("items");
            for (var depth = 0; depth < AppConstants.MaxHabitDepth; depth++)
            {
                var fields = schema.GetProperty("properties");
                fields.GetProperty("frequency_unit").GetProperty("description").GetString().Should()
                    .Contain("24-hour restriction").And.Contain("frequency_quantity=1");
                fields.GetProperty("due_date").GetProperty("description").GetString().Should()
                    .Contain("deadline-only item uses the event date");
                fields.GetProperty("end_date").GetProperty("description").GetString().Should()
                    .Contain("24-hour restriction").And.Contain("never null");
                fields.GetProperty("due_end_time").GetProperty("description").GetString().Should()
                    .Contain("deadline-only item that ends at an event uses that event's clock time")
                    .And.Contain("restriction starting before the event keeps its own start due_date");
                if (depth < AppConstants.MaxHabitDepth - 1)
                    schema = fields.GetProperty("sub_habits").GetProperty("items");
            }
        }
    }
}
