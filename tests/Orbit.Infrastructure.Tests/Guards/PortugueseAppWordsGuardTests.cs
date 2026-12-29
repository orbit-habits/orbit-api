using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using Orbit.Api.OAuth;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Infrastructure.Email;

namespace Orbit.Infrastructure.Tests.Guards;

/// <summary>
/// The pt-BR app says "apagar", "tag" and "hábito a evitar". The API text a person reads in Portuguese
/// (emails, error copy, the connect page and every other pt-BR literal in <c>src</c>) uses the same words,
/// so nobody has to guess that "excluir" and "apagar", or "etiqueta" and "tag", are one thing.
/// "excluindo" in the sense of "except" stays allowed.
/// </summary>
public sealed class PortugueseAppWordsGuardTests
{
    private static readonly Regex WordTheAppDoesNotUse = new(
        @"\betiquetas?\b|\bexclu(ir|ído|ídos|ída|ídas|são|a|am|í-l[oa]s?)\b|\bhábitos? ruins?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static IEnumerable<(string Field, string Value)> StringsOf(string owner, object copy) =>
        copy.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(property => property.PropertyType == typeof(string)
                ? [($"{owner}.{property.Name}", (string)property.GetValue(copy)!)]
                : property.PropertyType.IsClass && property.PropertyType.Namespace?.StartsWith("Orbit", StringComparison.Ordinal) == true
                    ? StringsOf($"{owner}.{property.Name}", property.GetValue(copy)!)
                    : []);

    private static IEnumerable<(string Field, string Value)> PortugueseEmails() =>
        new (string Email, object Copy)[]
        {
            ("VerificationCode", EmailCopy.VerificationCode(true, "123456")),
            ("Welcome", EmailCopy.Welcome(true, "Ana")),
            ("AccountDeletion", EmailCopy.AccountDeletion(true)),
            ("ApiKeyCreation", EmailCopy.ApiKeyCreation(true)),
        }.SelectMany(source => StringsOf(source.Email, source.Copy));

    private static IEnumerable<(string Field, string Value)> PortugueseErrorCopy() =>
        ErrorCopy.All.Select(entry => (entry.Key, entry.Value.PtBr))
            .Concat(ErrorCopy.AllCounted.Select(entry => ($"counted {entry.Key}", entry.Value.PtBr)));

    [Fact]
    public void EveryPortugueseEmailUsesTheWordsOfTheApp() =>
        PortugueseEmails().Where(text => WordTheAppDoesNotUse.IsMatch(text.Value)).Should().BeEmpty();

    [Fact]
    public void EveryPortugueseErrorCopyUsesTheWordsOfTheApp() =>
        PortugueseErrorCopy().Where(text => WordTheAppDoesNotUse.IsMatch(text.Value)).Should().BeEmpty();

    [Fact]
    public void ThePortugueseConnectPageUsesTheWordsOfTheApp() =>
        StringsOf("OAuthPageStrings", OAuthPageStrings.For("pt-BR"))
            .Where(text => WordTheAppDoesNotUse.IsMatch(text.Value)).Should().BeEmpty();

    [Fact]
    public void NoStringLiteralInTheApiSourceUsesAWordTheAppDoesNotUse()
    {
        var src = Path.Combine(Root(), "src");
        var hits = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, index)))
            .Where(entry => WordTheAppDoesNotUse.IsMatch(entry.line))
            .Select(entry => $"{Path.GetRelativePath(src, entry.path)}:{entry.index + 1}")
            .ToList();

        hits.Should().BeEmpty();
    }

    [Fact]
    public void TheDeletionEmailSaysApagarInSubjectHeadingAndFirstSentence()
    {
        var copy = EmailCopy.AccountDeletion(true);

        copy.Subject.Should().Be("Confirme que você quer apagar sua conta Orbit");
        copy.Heading.Should().Be("Apagar sua conta Orbit");
        copy.Intro.Should().StartWith("Você pediu para apagar sua conta Orbit. O Orbit desativa a conta primeiro");

        var sent = new EmailMessageComposer("https://app.useorbit.org").ComposeAccountDeletionCode("654321", "pt-BR");
        sent.Subject.Should().Be("Confirme que você quer apagar sua conta Orbit");
        System.Net.WebUtility.HtmlDecode(sent.Html).Should().Contain("Apagar sua conta Orbit").And.Contain("654321")
            .And.Contain($"em até {AppConstants.MaxDeletionGraceDays} dias");
        WordTheAppDoesNotUse.IsMatch(System.Net.WebUtility.HtmlDecode(sent.Html)).Should().BeFalse();
        sent.Text.Should().NotBeNull().And.NotMatchRegex("(?i)" + WordTheAppDoesNotUse);
    }

    [Theory]
    [InlineData(ErrorCodes.HabitNotFound, "Esse hábito não está mais aqui. Ele pode ter sido apagado em outro aparelho.")]
    [InlineData(ErrorCodes.TagNotFound, "Essa tag não está mais aqui.")]
    [InlineData(ErrorCodes.DuplicateTagName, "Já existe uma tag com esse nome. Escolha outro.")]
    [InlineData("TAG_NAME_REQUIRED", "Digite um nome para a tag.")]
    [InlineData("TAG_NAME_TOO_LONG", "Um nome de tag cabe em 50 caracteres. Encurte.")]
    [InlineData("TAG_COLOR_REQUIRED", "Escolha uma cor para a tag.")]
    [InlineData("CANNOT_SKIP_ONE_TIME", "Uma tarefa única não pode ser pulada. Apague se você não precisar mais dela.")]
    [InlineData(ValidationErrorCodes.GeneralHabitNotBad, "Um hábito sem data não pode ser um hábito a evitar")]
    public void ThePortugueseCopyReadsLikeTheApp(string code, string ptBr) =>
        ErrorCopy.Resolve(code, isPtBr: true).Should().Be(ptBr);

    [Fact]
    public void TheBulkDeleteLimitsSayApagar()
    {
        var limit = AppConstants.MaxBulkOperationSize;
        ErrorCopy.Resolve(ValidationErrorCodes.BulkDeleteHabitLimit, isPtBr: true)
            .Should().Be($"Não é possível apagar mais de {limit} hábitos de uma vez");
        ErrorCopy.Resolve(ValidationErrorCodes.BulkDeleteConversationLimit, isPtBr: true)
            .Should().Be($"Não é possível apagar mais de {limit} conversas de uma vez");
    }

    [Fact]
    public void TheConnectPageAsksToApagarHabits() =>
        OAuthPageStrings.For("pt-BR").Consent.DeleteRoutine.Should().Be("Apagar hábitos, metas e tags");

    [Fact]
    public void TheWrongCodeAnswerKeepsTheNumberInstalledAppsRead()
    {
        ErrorCopy.TryResolveForInstalledApp(ErrorCodes.InvalidVerificationCode, true, [2], out var message)
            .Should().BeTrue();
        message.Should().EndWith("Remaining attempts: 2");
    }

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Orbit.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Orbit.slnx was not found above the test output.");
    }
}
