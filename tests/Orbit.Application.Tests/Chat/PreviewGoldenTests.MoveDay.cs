using System.Text.Json;
using FluentAssertions;

namespace Orbit.Application.Tests.Chat;

public sealed partial class PreviewGoldenTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkipToADay_PreviewShowsTheChosenDayForEachHabit(bool revised)
    {
        var ids = _water[..2].Select(habit => habit.Id).ToArray();
        var arguments = revised
            ? JsonSerializer.Serialize(new { revised_items = ids.Select(id => new { habit_id = id, date = "2026-10-19" }), to_date = "2026-10-26" })
            : JsonSerializer.Serialize(new { filter = new { habit_ids = ids }, to_date = "2026-10-26" });

        var preview = await _previewer.PreviewAsync(UserId, "bulk_skip_habits", JsonDocument.Parse(arguments).RootElement.Clone(),
            default, Client("en", offers: false));

        preview.IsSuccess.Should().BeTrue(preview.Error);
        preview.Value!.Items.Should().HaveCount(2);
        preview.Value.Items.Should().OnlyContain(item => item.Fields.Any(field => field.NewValue == "2026-10-26"));
    }
}
