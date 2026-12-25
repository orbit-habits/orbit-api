using FluentAssertions;
using Orbit.Application.Chat.Loop;

namespace Orbit.Application.Tests.Chat.Loop;

public class ChartCardTests
{
    [Fact]
    public void Table_WritesOneRowForEachPointWithTheUnitInTheHeader() =>
        new ChartCard("bar", "Reading", "pages", [new("Mon", 12), new("Tue", 1234.5m)]).Table("en").Should().Be(
            "**Reading**\n\n| | pages |\n|---|---:|\n| Mon | 12 |\n| Tue | 1,234.5 |");

    [Fact]
    public void Table_WritesTheNumbersOfThePortugueseApp() =>
        new ChartCard("line", "Leitura", null, [new("Seg", 1234.5m), new("Ter", 0)]).Table("pt-BR").Should().Be(
            "**Leitura**\n\n| |  |\n|---|---:|\n| Seg | 1.234,5 |\n| Ter | 0 |");

    [Fact]
    public void Table_WritesAPercentInEachCell() =>
        new ChartCard("donut", "Done", "%", [new("Read", 66.666m), new("Run", 5)]).Table("en").Should().Contain("| Read | 66.67% |\n| Run | 5% |")
            .And.Contain("| |  |");

    [Fact]
    public void Table_ALabelCannotAddAColumn() =>
        new ChartCard("bar", "Done", null, [new("A | B", -3), new("C", 1)]).Table("en").Should().Contain("| A / B | -3 |");
}
