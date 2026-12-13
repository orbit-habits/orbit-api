using FluentAssertions;

namespace Orbit.Application.Tests.Guards;

/// <summary>
/// The class <c>shortened-label-title-match</c> (thomasluizon/orbit-tickets#2749). The server cuts the habit title of a card
/// option label, so a full-title match against assistant or card text answers "no" for a long title. Each full-title match
/// reads person text, or goes through <c>CardLabel.Mentions</c>, which knows the cut.
/// </summary>
public sealed class CardLabelTitleMatchGuardTests
{
    private const string CardLabelFile = "CardLabel.cs";

    private const string Failure =
        "A full-title match runs against text that can hold a card label that the server shortened. "
        + "Use CardLabel.Mentions for assistant or card text.";

    /// <summary>The first arguments that hold typed text, or heading text taken from user turns only.</summary>
    private static readonly string[] PersonText = ["message", "request.Message", "scope.Message", "heading.Body"];

    private static readonly string[] TitleMatchers =
        ["HabitNameMatcher.MentionsTitle(", "HabitNameMatcher.NamesTitleAfter(", "HabitSetRequestScope.Names"];

    [Fact]
    public void CardLabelTitleMatch_NoSourceFileMatchesAFullTitleAgainstCardText()
    {
        var source = Path.Combine(RepositoryRoot(), "src");
        var separator = Path.DirectorySeparatorChar;
        var violations = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{separator}obj{separator}") && !path.Contains($"{separator}bin{separator}"))
            .SelectMany(path => Scan(Path.GetFileName(path), File.ReadAllText(path), Path.GetRelativePath(source, path)));

        violations.Should().BeEmpty(Failure);
    }

    [Fact]
    public void CardLabelTitleMatch_ACopyOfTheLastQuestionMatchIsReportedAndItsFixPasses()
    {
        const string line = "        || question is not null && HabitNameMatcher.MentionsTitle(question, group[0].Title);";

        Scan("ProcessUserChatCommand.ChangePlanAsk.cs", line, "copy").Should().ContainSingle().Which.Should().Contain("copy:1");
        Scan("ProcessUserChatCommand.ChangePlanAsk.cs", line.Replace("HabitNameMatcher.MentionsTitle", "CardLabel.Mentions"), "copy")
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("HabitNameMatcher.MentionsTitle(request.Message, habit.Title)", false)]
    [InlineData("HabitNameMatcher.NamesTitleAfter(message, @\"\\b(no|na)\\s+\", habit.Title)", false)]
    [InlineData("HabitSetRequestScope.NamesSeveral(scope.Message, title)", false)]
    [InlineData("HabitNameMatcher.MentionsTitle(heading.Body, title)", false)]
    [InlineData("HabitNameMatcher.MentionsTitle(Join(question, last), title)", true)]
    [InlineData("HabitNameMatcher.NamesTitleAfter(option.Label, lead, title)", true)]
    [InlineData("HabitSetRequestScope.NamesSeveralMembers(card.Prompt, title)", true)]
    public void CardLabelTitleMatch_OnlyPersonTextIsAllowed(string call, bool reported) =>
        Scan("Any.cs", $"var named = {call};", "copy").Any().Should().Be(reported);

    [Theory]
    [InlineData("label")]
    [InlineData("option.Label")]
    public void CardLabelTitleMatch_AKeyOfALabelIsReportedOutsideCardLabel(string argument)
    {
        var line = $"var same = HabitNameMatcher.TitleKey({argument}) == HabitNameMatcher.TitleKey(habit.Title);";

        Scan("Ask.cs", line, "copy").Should().ContainSingle();
        Scan(CardLabelFile, line, "copy").Should().BeEmpty();
        Scan(CardLabelFile, "HabitNameMatcher.MentionsTitle(text, title)", "copy").Should().BeEmpty();
    }

    /// <summary>The violations of one source file, each as <c>path:line: first argument</c>.</summary>
    private static IEnumerable<string> Scan(string fileName, string source, string displayPath)
    {
        if (fileName == CardLabelFile)
            yield break;
        var lines = source.Split('\n');
        var offset = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var start = offset;
            offset += lines[index].Length + 1;
            if (lines[index].TrimStart().StartsWith("//", StringComparison.Ordinal))
                continue;
            foreach (var matcher in TitleMatchers.Append("TitleKey("))
                for (var at = lines[index].IndexOf(matcher, StringComparison.Ordinal); at >= 0;
                    at = lines[index].IndexOf(matcher, at + 1, StringComparison.Ordinal))
                {
                    var argument = FirstArgument(source, start + at + matcher.Length);
                    var reported = matcher == "TitleKey("
                        ? argument == "label" || argument.EndsWith(".Label", StringComparison.Ordinal)
                        : !PersonText.Contains(argument);
                    if (reported)
                        yield return $"{displayPath}:{index + 1}: {matcher.TrimEnd('(')} reads '{argument}'";
                }
        }
    }

    /// <summary>The first argument of the call whose opening parenthesis is at or after <paramref name="position"/> - 1.</summary>
    private static string FirstArgument(string source, int position)
    {
        var open = source.IndexOf('(', position - 1);
        var depth = 0;
        for (var index = open + 1; index < source.Length; index++)
        {
            var character = source[index];
            if (character == '"')
                for (index++; index < source.Length && source[index] != '"'; index++)
                    index += source[index] == '\\' ? 1 : 0;
            else if (character is '(' or '[' or '{')
                depth++;
            else if (character is ')' or ']' or '}' && depth-- == 0 || character == ',' && depth == 0)
                return source[(open + 1)..index].Trim();
        }
        return source[(open + 1)..].Trim();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
            directory = directory.Parent;
        directory.Should().NotBeNull("the test runs below the repository root");
        return directory!.FullName;
    }
}
