using FluentAssertions;
using Orbit.Application.Chat;

namespace Orbit.Application.Tests.Chat;

public class HabitNearWordsTests
{
    [Theory]
    [InlineData("Meditar 10 minutos", "medtar")]
    [InlineData("Escovar os dentes", "escovr")]
    [InlineData("Hidratação", "hidrataçao")]
    public void Matches_FindsATypo(string title, string search) =>
        HabitNearWords.Matches(title, search).Should().BeTrue();

    [Theory]
    [InlineData("Alongamento", "yoga")]
    [InlineData("Beber água", "hidratação")]
    [InlineData("Ler 20 páginas", "livro")]
    [InlineData("Meditar", "hidratação")]
    [InlineData("Beber água", "")]
    [InlineData("Beber água", "hidratação corrida")]
    [InlineData("Ler", "banana")]
    public void Matches_RejectsAnotherWord_AlsoWithANearMeaning(string title, string search) =>
        HabitNearWords.Matches(title, search).Should().BeFalse();
}
