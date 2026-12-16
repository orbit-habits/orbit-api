using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Tags.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkTagRemovalCommandTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);

    private static async Task<(int Selects, int Saves, BulkTagResult Result)> Run(string operation, int count)
    {
        using var scene = new BulkTagScene();
        var tags = await scene.SeedTags(scene.Owner, count);
        var ids = tags.Select(t => t.Id).ToList();
        if (operation == "delete")
        {
            var habits = tags.Select((tag, i) =>
            {
                var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, scene.Owner.Id, $"Habit {i}",
                    FrequencyUnit.Day, 1, Today)).Value;
                habit.AddTag(tag);
                return habit;
            }).ToList();
            scene.Db.Habits.AddRange(habits);
            await scene.Db.SaveChangesAsync();
        }
        if (operation == "restore")
        {
            foreach (var tag in tags) tag.SoftDelete();
            await scene.Db.SaveChangesAsync();
        }

        scene.Begin();
        var cache = scene.Cache;
        var tagsRepository = scene.Repository<Tag>();
        var unit = scene.Unit();
        var result = operation switch
        {
            "delete" => await new BulkDeleteTagsCommandHandler(tagsRepository, unit, cache).Handle(
                new(scene.Owner.Id, ids), default),
            _ => await new BulkRestoreTagsCommandHandler(tagsRepository, unit, cache).Handle(new(scene.Owner.Id, ids), default)
        };
        return (scene.Counter.SelectCommandCount, scene.Saves, result.Value);
    }


    [Theory]
    [InlineData("delete")]
    [InlineData("restore")]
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
    public async Task Delete_ThenRestore_PutsTheTagBackOnItsHabits_AndSkipsAnotherAccount()
    {
        using var scene = new BulkTagScene();
        var own = await scene.SeedTags(scene.Owner, 2);
        var foreign = await scene.SeedTags(scene.Other, 1, "Foreign");
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, scene.Owner.Id, "Run",
            FrequencyUnit.Day, 1, Today)).Value;
        habit.AddTag(own[0]);
        habit.AddTag(own[1]);
        scene.Db.Habits.Add(habit);
        await scene.Db.SaveChangesAsync();
        scene.Begin();

        var result = await new BulkDeleteTagsCommandHandler(scene.Repository<Tag>(), scene.Unit(), scene.Cache)
            .Handle(new(scene.Owner.Id, [own[0].Id, foreign[0].Id, Guid.NewGuid()]), default);

        result.Value.Results.Select(r => r.Status).Should().Equal(
            BulkTagStatus.Success, BulkTagStatus.NotFound, BulkTagStatus.NotFound);
        scene.Saves.Should().Be(1);
        scene.Db.ChangeTracker.Clear();
        (await scene.Db.Tags.AsNoTracking().SingleAsync(t => t.Id == foreign[0].Id)).IsDeleted.Should().BeFalse();
        (await scene.Db.Tags.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.Id == own[0].Id)).IsDeleted.Should().BeTrue();
        (await scene.Db.Habits.Include(h => h.Tags).SingleAsync(h => h.Id == habit.Id))
            .Tags.Select(t => t.Id).Should().Equal(own[1].Id);

        scene.Begin();
        var restored = await new BulkRestoreTagsCommandHandler(scene.Repository<Tag>(), scene.Unit(), scene.Cache)
            .Handle(new(scene.Owner.Id, [own[0].Id]), default);

        restored.Value.Results.Should().ContainSingle().Which.Status.Should().Be(BulkTagStatus.Success);
        scene.Db.ChangeTracker.Clear();
        (await scene.Db.Habits.Include(h => h.Tags).SingleAsync(h => h.Id == habit.Id))
            .Tags.Select(t => t.Id).Should().BeEquivalentTo([own[0].Id, own[1].Id]);
    }


    [Fact]
    public async Task Restore_ReportsInvalidForANameThatALiveTagUsesOrAnotherDeletedTagTakes_AndSavesTheRest()
    {
        using var scene = new BulkTagScene();
        await scene.UseLiveOnlyNameIndex();
        var deletedTags = new List<Tag>();
        foreach (var name in new[] { "Work", "Gym", "Gym", "Free" })
        {
            var tag = Tag.Create(scene.Owner.Id, name, "#112233").Value;
            scene.Db.Tags.Add(tag);
            await scene.Db.SaveChangesAsync();
            tag.SoftDelete();
            await scene.Db.SaveChangesAsync();
            deletedTags.Add(tag);
        }

        scene.Db.Tags.Add(Tag.Create(scene.Owner.Id, "Work", "#778899").Value);
        await scene.Db.SaveChangesAsync();
        scene.Begin();

        var result = await new BulkRestoreTagsCommandHandler(scene.Repository<Tag>(), scene.Unit(), scene.Cache).Handle(
            new(scene.Owner.Id, deletedTags.Select(t => t.Id).ToList()), default);

        result.Value.Results.Select(r => r.Status).Should().Equal(
            BulkTagStatus.Invalid, BulkTagStatus.Success, BulkTagStatus.Invalid, BulkTagStatus.Success);
        result.Value.Results[0].Error.Should().Be("DUPLICATE_TAG_NAME");
        result.Value.Results[2].Error.Should().Be("DUPLICATE_TAG_NAME");
        scene.Saves.Should().Be(1);
        (await scene.Db.Tags.AsNoTracking().Select(t => t.Name).ToListAsync())
            .Should().BeEquivalentTo(["Work", "Gym", "Free"]);
    }


    [Fact]
    public async Task SingleRestore_ReturnsDuplicateTagNameWhenALiveTagUsesTheName()
    {
        using var scene = new BulkTagScene();
        await scene.UseLiveOnlyNameIndex();
        var old = Tag.Create(scene.Owner.Id, "Work", "#112233").Value;
        scene.Db.Tags.Add(old);
        await scene.Db.SaveChangesAsync();
        old.SoftDelete();
        await scene.Db.SaveChangesAsync();
        scene.Db.Tags.Add(Tag.Create(scene.Owner.Id, "Work", "#778899").Value);
        await scene.Db.SaveChangesAsync();
        scene.Begin();

        var result = await new RestoreTagCommandHandler(scene.Repository<Tag>(), scene.Unit(), scene.Cache)
            .Handle(new(scene.Owner.Id, old.Id), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be("DUPLICATE_TAG_NAME");
        scene.Saves.Should().Be(0);
    }


    [Fact]
    public async Task Restore_ReportsNotFoundForALiveTagAndForAnotherAccount()
    {
        using var scene = new BulkTagScene();
        var own = await scene.SeedTags(scene.Owner, 2);
        var foreign = await scene.SeedTags(scene.Other, 1, "Foreign");
        own[0].SoftDelete();
        foreign[0].SoftDelete();
        await scene.Db.SaveChangesAsync();
        scene.Begin();

        var result = await new BulkRestoreTagsCommandHandler(scene.Repository<Tag>(), scene.Unit(), scene.Cache).Handle(
            new(scene.Owner.Id, [own[0].Id, own[1].Id, foreign[0].Id]), default);

        result.Value.Results.Select(r => r.Status).Should().Equal(
            BulkTagStatus.Success, BulkTagStatus.NotFound, BulkTagStatus.NotFound);
        scene.Saves.Should().Be(1);
        (await scene.Db.Tags.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.Id == foreign[0].Id)).IsDeleted.Should().BeTrue();
    }


    [Fact]
    public async Task AnAllFailedCall_WritesNothing()
    {
        using var scene = new BulkTagScene();
        scene.Begin();

        var result = await new BulkDeleteTagsCommandHandler(scene.Repository<Tag>(), scene.Unit(), scene.Cache).Handle(new(scene.Owner.Id, [Guid.NewGuid()]), default);

        result.Value.Results.Should().ContainSingle().Which.Status.Should().Be(BulkTagStatus.NotFound);
        scene.Saves.Should().Be(0);
    }
}
