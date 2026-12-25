using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;

namespace Orbit.Application.Tests.Chat;

public class ModerationTextTests
{
    [Fact]
    public void Of_KeepsTheAccentsOfThePerson() =>
        ModerationText.Of(["oi", null, " ", "quero aprender violão"]).Should().Be("oi\nquero aprender violão");

    [Fact]
    public void Of_ReadsEachTextOfAnObject() =>
        ModerationText.Of(JsonSerializer.SerializeToElement(new { Title = "Violão", Days = 3, Steps = new[] { new { Text = "Afinação" } } }), "mais fácil")
            .Should().Be("Violão\nAfinação\nmais fácil");
}
