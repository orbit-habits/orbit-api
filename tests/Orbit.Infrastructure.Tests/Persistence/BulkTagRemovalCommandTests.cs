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
            "delete" => await new BulkDeleteTagsCommandHandler(tagsRepository, scene.Repository<Habit>(), unit, cache).Handle(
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
    public async Task Delete_RemovesTheTagsFromTheirHabitsInOneSave_AndSkipsAnotherAccount()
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

        var result = await new BulkDeleteTagsCommandHandler(scene.Repository<Tag>(), scene.Repository<Habit>(),
            scene.Unit(), scene.Cache).Handle(new(scene.Owner.Id, [own[0].Id, foreign[0].Id, Guid.NewGuid()]), default);

        result.Value.Results.Select(r => r.Status).Should().Equal(
            BulkTagStatus.Success, BulkTagStatus.NotFound, BulkTagStatus.NotFound);
        scene.Saves.Should().Be(1);
        scene.Db.ChangeTracker.Clear();
        var reloaded = await scene.Db.Habits.Include(h => h.Tags).SingleAsync(h => h.Id == habit.Id);
        reloaded.Tags.Select(t => t.Id).Should().Equal(own[1].Id);
        (await scene.Db.Tags.AsNoTracking().SingleAsync(t => t.Id == foreign[0].Id)).IsDeleted.Should().BeFalse();
        (await scene.Db.Tags.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.Id == own[0].Id)).IsDeleted.Should().BeTrue();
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

        var result = await new BulkDeleteTagsCommandHandler(scene.Repository<Tag>(), scene.Repository<Habit>(),
            scene.Unit(), scene.Cache).Handle(new(scene.Owner.Id, [Guid.NewGuid()]), default);

        result.Value.Results.Should().ContainSingle().Which.Status.Should().Be(BulkTagStatus.NotFound);
        scene.Saves.Should().Be(0);
    }
}
