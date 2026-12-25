using System.Linq.Expressions;
using NSubstitute;
using Orbit.Application.Habits.Queries;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Tests.Shared;

public static class CommandRepository
{
    public static IGenericRepository<T> TrackAdds<T>(IGenericRepository<T> original) where T : Entity
    {
        var staged = new List<T>();
        var repository = Substitute.For<IGenericRepository<T>>();
        IReadOnlyList<T> Merge(IReadOnlyList<T> values, Expression<Func<T, bool>> predicate) =>
            values.Concat(staged.Where(predicate.Compile())).DistinctBy(entity => entity.Id).ToArray();
        repository.AddAsync(Arg.Any<T>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var entity = call.Arg<T>();
            staged.Add(entity);
            await original.AddAsync(entity, call.Arg<CancellationToken>());
        });
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            Merge((await original.FindAsync(call.Arg<Expression<Func<T, bool>>>(), call.Arg<CancellationToken>()))
                .Concat(await original.FindTrackedAsync(call.Arg<Expression<Func<T, bool>>>(), call.Arg<CancellationToken>())).ToArray(), call.Arg<Expression<Func<T, bool>>>()));
        repository.FindAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
            Merge(await original.FindAsync(call.Arg<Expression<Func<T, bool>>>(), call.ArgAt<Func<IQueryable<T>, IQueryable<T>>?>(1), call.Arg<CancellationToken>()), call.Arg<Expression<Func<T, bool>>>()));
        repository.FindTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            Merge(await original.FindTrackedAsync(call.Arg<Expression<Func<T, bool>>>(), call.Arg<CancellationToken>()), call.Arg<Expression<Func<T, bool>>>()));
        repository.FindTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
            Merge((await original.FindTrackedAsync(call.Arg<Expression<Func<T, bool>>>(), call.ArgAt<Func<IQueryable<T>, IQueryable<T>>?>(1), call.Arg<CancellationToken>()))
                .Concat(await original.FindTrackedAsync(call.Arg<Expression<Func<T, bool>>>(), call.Arg<CancellationToken>())).ToArray(), call.Arg<Expression<Func<T, bool>>>()));
        repository.FindOneTrackedAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<Func<IQueryable<T>, IQueryable<T>>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var predicate = call.Arg<Expression<Func<T, bool>>>();
            return await original.FindOneTrackedAsync(predicate, call.ArgAt<Func<IQueryable<T>, IQueryable<T>>?>(1), call.Arg<CancellationToken>())
                ?? staged.FirstOrDefault(predicate.Compile())
                ?? (await original.FindTrackedAsync(predicate, call.ArgAt<Func<IQueryable<T>, IQueryable<T>>?>(1), call.Arg<CancellationToken>())).FirstOrDefault(predicate.Compile());
        });
        repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(async call =>
            await original.GetByIdAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()) ?? staged.FirstOrDefault(entity => entity.Id == call.Arg<Guid>()));
        repository.AnyAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            await original.AnyAsync(call.Arg<Expression<Func<T, bool>>>(), call.Arg<CancellationToken>()) || staged.Any(call.Arg<Expression<Func<T, bool>>>().Compile()));
        repository.CountAsync(Arg.Any<Expression<Func<T, bool>>>(), Arg.Any<CancellationToken>()).Returns(call =>
            original.CountAsync(call.Arg<Expression<Func<T, bool>>>(), call.Arg<CancellationToken>()));
        repository.ReloadAsync(Arg.Any<T>(), Arg.Any<CancellationToken>()).Returns(call => original.ReloadAsync(call.Arg<T>(), call.Arg<CancellationToken>()));
        repository.ReloadRangeAsync(Arg.Any<IReadOnlyCollection<T>>(), Arg.Any<CancellationToken>()).Returns(call => original.ReloadRangeAsync(call.Arg<IReadOnlyCollection<T>>(), call.Arg<CancellationToken>()));
        repository.TryRefreshRangeAsync(Arg.Any<IReadOnlyCollection<T>>(), Arg.Any<CancellationToken>()).Returns(call => original.TryRefreshRangeAsync(call.Arg<IReadOnlyCollection<T>>(), call.Arg<CancellationToken>()));
        if (repository is IGenericRepository<Habit> habits)
            RepositoryProjections.HabitBranchReads(habits);
        return repository;
    }
}

public static class RepositoryProjections
{
    public static void FromFind<T, TResult>(IGenericRepository<T> repository, bool includes = false) where T : Entity
    {
        repository.ProjectAsync(Arg.Any<Expression<Func<T, bool>>>(),
            Arg.Any<Func<IQueryable<T>, IQueryable<TResult>>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var predicate = call.Arg<Expression<Func<T, bool>>>();
                var ct = call.Arg<CancellationToken>();
                var rows = includes ? await repository.FindAsync(predicate, query => query, ct)
                    : await repository.FindAsync(predicate, ct);
                return (IReadOnlyList<TResult>)call.Arg<Func<IQueryable<T>, IQueryable<TResult>>>()(rows.AsQueryable().Where(predicate)).ToList();
            });
    }

    /// <summary>Answers both column reads from the rows, for a test that counts the calls of the entity read.</summary>
    public static void FromRows<T, TResult>(IGenericRepository<T> repository, Func<IEnumerable<T>> rows) where T : Entity
    {
        IReadOnlyList<TResult> Read(NSubstitute.Core.CallInfo call) =>
            call.Arg<Func<IQueryable<T>, IQueryable<TResult>>>()(
                rows().AsQueryable().Where(call.Arg<Expression<Func<T, bool>>>())).ToList();
        repository.ProjectAsync(Arg.Any<Expression<Func<T, bool>>>(),
            Arg.Any<Func<IQueryable<T>, IQueryable<TResult>>>(), Arg.Any<CancellationToken>()).Returns(Read);
        repository.ProjectIgnoringFiltersAsync(Arg.Any<Expression<Func<T, bool>>>(),
            Arg.Any<Func<IQueryable<T>, IQueryable<TResult>>>(), Arg.Any<CancellationToken>()).Returns(Read);
    }

    /// <summary>Answers the plain read and the log and goal columns of a habit from the read with includes.</summary>
    public static void HabitReads(IGenericRepository<Habit> repository)
    {
        repository.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => repository.FindAsync(call.Arg<Expression<Func<Habit, bool>>>(), query => query, call.Arg<CancellationToken>()));
        FromFind<Habit, HabitReadLogRow>(repository, includes: true);
        FromFind<Habit, CalendarGoalRow>(repository, includes: true);
    }

    /// <summary>Answers the reads of one branch of the habit tree (positions, parents, sub-habits) from the plain read.</summary>
    public static void HabitBranchReads(IGenericRepository<Habit> repository)
    {
        FromFind<Habit, int>(repository);
        FromFind<Habit, HabitLink>(repository);
        FromFind<Habit, HabitLastPosition>(repository);
    }
}
