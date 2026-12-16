using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Api.Controllers;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkChecklistTemplateRoundTripTests
{
    private sealed class Rig : IDisposable
    {
        private readonly CountingDbCommandInterceptor counter = new();
        private readonly SqliteOrbitDbContextFactory factory;
        private readonly MemoryCache cache = new(new MemoryCacheOptions());

        public Rig()
        {
            factory = new SqliteOrbitDbContextFactory(counter);
            Context = factory.Context;
            Owner = User.Create("Owner", $"owner-{Guid.NewGuid():N}@example.com").Value;
            Other = User.Create("Other", $"other-{Guid.NewGuid():N}@example.com").Value;
            Context.Users.AddRange(Owner, Other);
            Context.SaveChanges();
            Repository = new GenericRepository<ChecklistTemplate>(Context);
            Work = new UnitOfWork(Context, new DatabaseConnectionSettings());
            Context.SavedChanges += (_, _) => Saves++;
        }

        public OrbitDbContext Context { get; }
        public User Owner { get; }
        public User Other { get; }
        public GenericRepository<ChecklistTemplate> Repository { get; }
        public UnitOfWork Work { get; }
        public int Saves { get; private set; }
        public int Selects => counter.SelectCommandCount;

        public List<ChecklistTemplate> Seed(User user, int count)
        {
            var rows = Enumerable.Range(0, count).Select(i => ChecklistTemplate.Create(user.Id, $"Seed {i}", ["a", "b"]).Value).ToList();
            Context.ChecklistTemplates.AddRange(rows);
            Context.SaveChanges();
            Context.ChangeTracker.Clear();
            Saves = 0;
            counter.Reset();
            return rows;
        }

        public async Task<BulkTemplateResult> Create(params BulkTemplateCreateItem[] items) =>
            (await new BulkCreateChecklistTemplatesCommandHandler(Repository, Work, cache)
                .Handle(new(Owner.Id, items), default)).Value;

        public async Task<BulkTemplateResult> Update(params BulkTemplateUpdateItem[] items) =>
            (await new BulkUpdateChecklistTemplatesCommandHandler(Repository, Work, cache)
                .Handle(new(Owner.Id, items), default)).Value;

        public async Task<BulkTemplateResult> Delete(params Guid[] ids) =>
            (await new BulkDeleteChecklistTemplatesCommandHandler(Repository, Work, cache)
                .Handle(new(Owner.Id, ids), default)).Value;

        public void Dispose() => factory.Dispose();
    }

    private static async Task<(int Saves, int Selects)> RunAsync(string operation, int count)
    {
        using var rig = new Rig();
        var rows = rig.Seed(rig.Owner, operation == "create" ? 0 : count);
        var result = operation switch
        {
            "create" => await rig.Create([.. Enumerable.Range(0, count).Select(i => new BulkTemplateCreateItem($"New {i}", ["x"]))]),
            "update" => await rig.Update([.. rows.Select(t => new BulkTemplateUpdateItem(t.Id, "Renamed", ["z"]))]),
            _ => await rig.Delete([.. rows.Select(t => t.Id)])
        };
        result.Results.Should().HaveCount(count).And.OnlyContain(item => item.Status == BulkTemplateStatus.Success);
        return (rig.Saves, rig.Selects);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task EightyItems_CauseOneSaveAndTheReadCountOfTenItems(string operation)
    {
        var ten = await RunAsync(operation, 10);
        var eighty = await RunAsync(operation, 80);

        (ten.Saves, eighty.Saves).Should().Be((1, 1));
        eighty.Selects.Should().Be(ten.Selects);
    }

    [Fact]
    public async Task ItemsOfAnotherAccountAndUnknownIdsAreNotFoundAndStayUnchanged()
    {
        using var rig = new Rig();
        var own = rig.Seed(rig.Owner, 2);
        var foreign = rig.Seed(rig.Other, 2);

        var updated = await rig.Update(new(own[0].Id, "Mine"), new(foreign[0].Id, "Stolen"), new(Guid.NewGuid(), "Missing"));
        var deleted = await rig.Delete(own[1].Id, foreign[1].Id);

        updated.Results.Select(item => item.Status).Should()
            .Equal(BulkTemplateStatus.Success, BulkTemplateStatus.NotFound, BulkTemplateStatus.NotFound);
        deleted.Results.Select(item => item.Status).Should().Equal(BulkTemplateStatus.Success, BulkTemplateStatus.NotFound);
        rig.Context.ChangeTracker.Clear();
        var rows = await rig.Context.ChecklistTemplates.IgnoreQueryFilters().ToDictionaryAsync(t => t.Id);
        (rows[own[0].Id].Name, rows[foreign[0].Id].Name).Should().Be(("Mine", "Seed 0"));
        (rows[own[1].Id].IsDeleted, rows[foreign[1].Id].IsDeleted).Should().Be((true, false));
    }

    [Fact]
    public async Task AnItemOverTheItemLimitOrWithNoChangeIsInvalidAndTheOthersApplyInOneSave()
    {
        using var rig = new Rig();
        var rows = rig.Seed(rig.Owner, 3);
        var overLimit = Enumerable.Range(0, 51).Select(i => $"item {i}").ToList();

        var updated = await rig.Update(new(rows[0].Id, Items: overLimit), new(rows[1].Id), new(rows[2].Id, "Fine"));
        var created = await rig.Create(new("Too long", overLimit), new("Fine", ["a"]));

        updated.Results.Select(item => item.Status).Should()
            .Equal(BulkTemplateStatus.Invalid, BulkTemplateStatus.Invalid, BulkTemplateStatus.Success);
        created.Results.Select(item => item.Status).Should().Equal(BulkTemplateStatus.Invalid, BulkTemplateStatus.Success);
        created.Results[0].Error.Should().NotBeNullOrEmpty();
        rig.Saves.Should().Be(2);
        rig.Context.ChangeTracker.Clear();
        (await rig.Context.ChecklistTemplates.FirstAsync(t => t.Id == rows[0].Id)).Items.Should().Equal("a", "b");
    }

    [Fact]
    public async Task AnEmptyListReadsAndSavesNothingForCreateAndDelete()
    {
        using var rig = new Rig();

        var results = new[] { await rig.Create(), await rig.Delete() };

        results.Should().OnlyContain(result => result.Results.Count == 0);
        rig.Saves.Should().Be(0);
    }

    [Fact]
    public async Task Controller_UpdatesOneTemplateAndTheBulkRoutesReachTheHandlers()
    {
        using var rig = new Rig();
        var rows = rig.Seed(rig.Owner, 3);
        var services = new ServiceCollection().AddLogging();
        services.AddMediatR(configuration => configuration.RegisterServicesFromAssemblyContaining<UpdateChecklistTemplateCommand>());
        services.AddSingleton<IGenericRepository<ChecklistTemplate>>(rig.Repository).AddSingleton<IUnitOfWork>(rig.Work)
            .AddSingleton<IMemoryCache>(new MemoryCache(new MemoryCacheOptions()));
        var controller = new ChecklistTemplatesController(
            services.BuildServiceProvider().GetRequiredService<IMediator>(), NullLogger<ChecklistTemplatesController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, rig.Owner.Id.ToString())], "Test"))
                }
            }
        };

        (await controller.UpdateTemplate(rows[0].Id, new(Name: "Single"), default)).Should().BeOfType<NoContentResult>();
        var responses = new[]
        {
            await controller.BulkUpdateTemplates(new([new(rows[1].Id, "Bulk", ["q"])]), default),
            await controller.BulkCreateTemplates(new([new("Fresh", ["w"])]), default),
            await controller.BulkDeleteTemplates(new([new(rows[2].Id)]), default)
        };

        responses.Select(response => response.Should().BeOfType<OkObjectResult>().Subject.Value).Should()
            .AllBeOfType<BulkTemplateResult>().And.OnlyContain(result =>
                ((BulkTemplateResult)result!).Results.Single().Status == BulkTemplateStatus.Success);
        rig.Context.ChangeTracker.Clear();
        (await rig.Context.ChecklistTemplates.Select(t => t.Name).ToListAsync()).Should().BeEquivalentTo("Single", "Bulk", "Fresh");
    }
}
