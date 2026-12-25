using System.Globalization;

namespace Orbit.Application.Chat.Loop;

public sealed record ChartPoint(string Label, decimal Value);

/// <summary>A chart that the model puts in an answer. An app without this block shows <see cref="Table"/>.</summary>
public sealed record ChartCard(string Kind, string Title, string? Unit, IReadOnlyList<ChartPoint> Points)
{
    public const string BlockKind = "chart";
    public const int MostPoints = 60;
    public static readonly IReadOnlyList<string> Kinds = ["bar", "line", "donut"];

    public string Table(string? language)
    {
        var culture = CultureInfo.GetCultureInfo(Common.LocaleHelper.IsPortuguese(language) ? "pt-BR" : "en-US");
        var rows = Points.Select(point => $"| {point.Label.Replace("|", "/", StringComparison.Ordinal)} | {point.Value.ToString("#,0.##", culture)}{(Unit == "%" ? "%" : string.Empty)} |");
        return $"**{Title}**\n\n| | {(Unit is null or "%" ? string.Empty : Unit)} |\n|---|---:|\n" + string.Join("\n", rows);
    }
}
