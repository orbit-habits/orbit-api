using System.Globalization;
using Orbit.Application.Habits.Queries;

namespace Orbit.Application.Chat;

public sealed record HabitRankingCard(HabitRankingResponse Ranking, string SurfaceId = "progress");

public static class HabitRankingCardBuilder
{
    public static string Readable(HabitRankingResponse response, string? language)
    {
        var portuguese = language?.StartsWith("pt", StringComparison.OrdinalIgnoreCase) == true;
        var from = response.Query.DateFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var through = response.Query.DateToExclusive.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var title = portuguese
            ? $"Conclusões de hábitos de {from} a {through} ({response.Query.TimeZone}). Contagem de registros positivos, excluindo registros desfeitos ou excluídos."
            : $"Habit completions from {from} through {through} ({response.Query.TimeZone}). Counts positive completion records, excluding undone or deleted records.";
        var rows = response.Rows.Select(row => $"{row.Rank}. {row.Name}: {row.CompletedCount}");
        var status = response.TotalCount == 0
            ? portuguese ? "Nenhuma conclusão elegível neste período." : "No eligible completions in this window."
            : portuguese
                ? $"{response.Offset + 1}-{response.Offset + response.Rows.Count} de {response.TotalCount}."
                : $"{response.Offset + 1}-{response.Offset + response.Rows.Count} of {response.TotalCount}.";
        return string.Join('\n', new[] { title }.Concat(rows).Append(status));
    }
}
