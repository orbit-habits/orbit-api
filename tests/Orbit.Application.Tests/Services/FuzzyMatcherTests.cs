using FluentAssertions;
using Orbit.Application.Habits.Services;

namespace Orbit.Application.Tests.Services;

public class FuzzyMatcherTests
{
    [Theory]
    [InlineData("Daily Exercise", "EXERCISE", true)]
    [InlineData("Read a book", "R", true)]
    [InlineData("Read a book", "ea", true)]
    [InlineData("Read a book", "eb", false)]
    [InlineData("Correr o diário", "corer", true)]
    [InlineData("Correr o diário", "diario", true)]
    [InlineData("Ler poesia", "lé", false)]
    [InlineData("Ler poesia", "ler poezia", true)]
    [InlineData("Ler poesia", "poesia ler", true)]
    [InlineData("Ler poesia", "ler livro", false)]
    [InlineData("exercitation", "excitation", true)]
    [InlineData("Walk slowly", "wolk", true)]
    [InlineData("Walk, slowly", "wolk", false)]
    [InlineData("Walk slowly", "   ", false)]
    public void FuzzyContains_MatchesDeviceFilter(string text, string term, bool expected)
    {
        FuzzyMatcher.FuzzyContains(text, term).Should().Be(expected);
    }

    [Fact]
    public void LevenshteinDistance_SingleDeletion_ReturnsOne()
    {
        FuzzyMatcher.LevenshteinDistance("hello", "helo").Should().Be(1);
    }

    [Fact]
    public void LevenshteinDistance_TwoEdits_ReturnsTwo()
    {
        FuzzyMatcher.LevenshteinDistance("kitten", "sitten").Should().Be(1);
        FuzzyMatcher.LevenshteinDistance("kitten", "sitting").Should().Be(3);
    }

    [Fact]
    public void LevenshteinDistance_EmptyFirst_ReturnsSecondLength()
    {
        FuzzyMatcher.LevenshteinDistance("", "hello").Should().Be(5);
    }

    [Fact]
    public void LevenshteinDistance_CaseInsensitive()
    {
        FuzzyMatcher.LevenshteinDistance("Hello", "hello").Should().Be(0);
        FuzzyMatcher.LevenshteinDistance("HELLO", "hello").Should().Be(0);
    }

    [Fact]
    public void FuzzyContains_ExactMatch_CaseInsensitive_ReturnsTrue()
    {
        FuzzyMatcher.FuzzyContains("Daily Exercise", "exercise").Should().BeTrue();
        FuzzyMatcher.FuzzyContains("daily exercise", "EXERCISE").Should().BeTrue();
    }

    [Fact]
    public void FuzzyContains_WhitespaceTerm_ReturnsFalse()
    {
        FuzzyMatcher.FuzzyContains("Daily exercise", "   ").Should().BeFalse();
    }

    [Fact]
    public void FuzzyContains_ShortTerm_ExactOnly()
    {
        FuzzyMatcher.FuzzyContains("go running", "go").Should().BeTrue();
        FuzzyMatcher.FuzzyContains("go running", "ge").Should().BeFalse();
    }

    [Fact]
    public void FuzzyContains_MultiWordSearch_OneWordMissing_ReturnsFalse()
    {
        FuzzyMatcher.FuzzyContains("Daily exercise routine", "daily cooking").Should().BeFalse();
    }

    [Fact]
    public void FuzzyContains_MultiWordSearch_AllFuzzy_ReturnsTrue()
    {
        FuzzyMatcher.FuzzyContains("Daily exercise routine", "daly exrcise").Should().BeTrue();
    }

    [Fact]
    public void FuzzyContains_LongSearchWord_ThreeEdits_ReturnsFalse()
    {
        FuzzyMatcher.FuzzyContains("Daily exercise", "exarzize").Should().BeFalse();
    }

    [Fact]
    public void FuzzyContains_ShortWord_OneEdit_ReturnsTrue()
    {
        FuzzyMatcher.FuzzyContains("go run now", "ren").Should().BeTrue();
    }

    [Theory]
    [InlineData("Read a book", "read", true)]
    [InlineData("Morning meditation", "meditaton", true)]
    [InlineData("Exercise daily", "exercis", true)]
    [InlineData("Walk the dog", "walking", false)]
    [InlineData("Drink water", "drink", true)]
    public void FuzzyContains_VariousScenarios(string text, string term, bool expected)
    {
        FuzzyMatcher.FuzzyContains(text, term).Should().Be(expected);
    }

    [Fact]
    public void FuzzyContains_MultipleSpacesInTerm_SplitCorrectly()
    {
        FuzzyMatcher.FuzzyContains("Daily morning exercise", "daily   exercise").Should().BeTrue();
    }

    [Fact]
    public void FuzzyContains_ExactSubstring_MiddleOfWord()
    {
        FuzzyMatcher.FuzzyContains("unexercised", "exercise").Should().BeTrue();
    }
}
