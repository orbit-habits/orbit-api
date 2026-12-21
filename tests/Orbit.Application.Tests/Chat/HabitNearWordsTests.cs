using FluentAssertions;
using Orbit.Application.Chat;

namespace Orbit.Application.Tests.Chat;

public class HabitNearWordsTests
{
    [Theory]
    [InlineData("Beber água", "hidratação")]
    [InlineData("Beber água", "Hidratacao")]
    [InlineData("Drink water", "hydration")]
    [InlineData("Treino de pernas", "exercício")]
    [InlineData("Meditar 10 minutos", "meditaçao")]
    [InlineData("Escovar os dentes", "escovr")]
    [InlineData("Ler 20 páginas", "livro")]
    public void Matches_FindsNearWords(string title, string search) =>
        HabitNearWords.Matches(title, search).Should().BeTrue();

    [Theory]
    [InlineData("Beber água", "exercício")]
    [InlineData("Meditar", "hidratação")]
    [InlineData("Beber água", "")]
    [InlineData("Beber água", "hidratação corrida")]
    [InlineData("Ler", "banana")]
    public void Matches_RejectsUnrelatedWords(string title, string search) =>
        HabitNearWords.Matches(title, search).Should().BeFalse();

    [Fact]
    public void StrictMatcher_StillFindsNothingForNearWords() =>
        HabitNameMatcher.Matches("Beber água", "hidratação").Should().BeFalse();
}
