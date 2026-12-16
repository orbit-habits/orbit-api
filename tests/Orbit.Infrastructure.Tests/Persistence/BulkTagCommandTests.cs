using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Tags.Commands;
using Orbit.Domain.Entities;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkTagCommandTests
{
    private static async Task<(int Selects, int Saves, BulkTagResult Result)> Run(string operation, int count)
    {
        using var scene = new BulkTagScene();
        var tags = await scene.SeedTags(scene.Owner, count);
        var ids = tags.Select(t => t.Id).ToList();
        scene.Begin();
        var cache = scene.Cache;
        var tagsRepository = scene.Repository<Tag>();
        var unit = scene.Unit();
        var result = operation switch
        {
            "create" => await new BulkCreateTagsCommandHandler(tagsRepository, unit, cache).Handle(
                new(scene.Owner.Id, Enumerable.Range(0, count).Select(i => new BulkCreateTagItem($"New{i}", "#A1B2C3")).ToList()), default),
            _ => await new BulkUpdateTagsCommandHandler(tagsRepository, unit, cache).Handle(
                new(scene.Owner.Id, ids.Select((id, i) => new BulkUpdateTagItem(id, $"Renamed{i}", "#A1B2C3")).ToList()), default)
        };
        return (scene.Counter.SelectCommandCount, scene.Saves, result.Value);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    public async Task EightyItems_CauseOneSaveAndTheSameSelectCountAsTenItems(string operation)
    {
        var small = await Run(operation, 10);
        var large = await Run(operation, 80);

        large.Result.Results.Should().HaveCount(80).And.OnlyContain(r => r.Status == BulkTagStatus.Success);
        large.Saves.Should().Be(1);
        small.Saves.Should().Be(1);
        large.Selects.Should().Be(small.Selects);
    }


    [Fact]
    public async Task Create_ReportsInvalidAndDuplicateItemsAndSavesTheValidOnes()
    {
        using var scene = new BulkTagScene();
        await scene.SeedTags(scene.Owner, 1, "Existing");
        scene.Begin();

        var result = await new BulkCreateTagsCommandHandler(scene.Repository<Tag>(), scene.Unit(), scene.Cache).Handle(
            new(scene.Owner.Id,
            [
                new("Fresh", "#A1B2C3"),
                new("fresh", "#A1B2C3"),
                new("Existing0", "#A1B2C3"),
                new("Bad color", "red"),
                new(new string('x', 51), "#A1B2C3"),
                new("  ", "#A1B2C3")
            ]), default);

        result.Value.Results.Select(r => r.Status).Should().Equal(
            BulkTagStatus.Success, BulkTagStatus.Invalid, BulkTagStatus.Invalid,
            BulkTagStatus.Invalid, BulkTagStatus.Invalid, BulkTagStatus.Invalid);
        scene.Saves.Should().Be(1);
        (await scene.Db.Tags.Where(t => t.UserId == scene.Owner.Id).Select(t => t.Name).ToListAsync())
            .Should().BeEquivalentTo("Existing0", "Fresh");
    }


    [Fact]
    public async Task Update_NeverTouchesATagOfAnotherAccount_AndReportsNotFound()
    {
        using var scene = new BulkTagScene();
        var own = await scene.SeedTags(scene.Owner, 2);
        var foreign = await scene.SeedTags(scene.Other, 1, "Foreign");
        scene.Begin();

        var result = await new BulkUpdateTagsCommandHandler(scene.Repository<Tag>(), scene.Unit(), scene.Cache).Handle(
            new(scene.Owner.Id,
            [
                new(own[0].Id, "Renamed", "#A1B2C3"),
                new(foreign[0].Id, "Stolen", "#A1B2C3"),
                new(own[1].Id, "Renamed", "#A1B2C3"),
                new(Guid.NewGuid(), "Missing", "#A1B2C3")
            ]), default);

        result.Value.Results.Select(r => r.Status).Should().Equal(
            BulkTagStatus.Success, BulkTagStatus.NotFound, BulkTagStatus.Invalid, BulkTagStatus.NotFound);
        scene.Saves.Should().Be(1);
        (await scene.Db.Tags.AsNoTracking().SingleAsync(t => t.Id == foreign[0].Id)).Name.Should().Be("Foreign0");
        (await scene.Db.Tags.AsNoTracking().SingleAsync(t => t.Id == own[0].Id)).Name.Should().Be("Renamed");
    }

}
