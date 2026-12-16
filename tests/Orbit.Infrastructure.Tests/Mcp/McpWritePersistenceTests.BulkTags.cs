using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Api.Mcp;
using Orbit.Api.Mcp.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Mcp;

public partial class McpWritePersistenceTests
{
    private sealed class BulkTagRun : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory _database = new();
        private readonly ServiceProvider _services;
        public User User { get; } = User.Create("MCP", "mcp-tags@example.com").Value;
        public OrbitDbContext Db => _database.Context;
        public TagTools Tools { get; }
        public ClaimsPrincipal Principal => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, User.Id.ToString())], "test"));

        public BulkTagRun()
        {
            Db.Users.Add(User);
            Db.SaveChanges();
            _services = Services(Db, validate: true);
            Tools = new TagTools(_services.GetRequiredService<IMediator>(), new McpExecutorBridge(Executor(Db, _services)));
        }

        public async Task<List<Tag>> SeedAsync(params string[] names)
        {
            var tags = names.Select(name => Tag.Create(User.Id, name, "#112233").Value).ToList();
            Db.Tags.AddRange(tags);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return tags;
        }

        public void Dispose()
        {
            _services.Dispose();
            _database.Dispose();
        }
    }

    [Fact]
    public async Task BulkTags_CreateUpdateDeleteAndRestore_PersistThroughTheRealExecutor()
    {
        using var run = new BulkTagRun();
        var created = await run.Tools.CreateTag(run.Principal,
            itemsJson: """[{"name":"Work","color":"#112233"},{"name":"Gym","color":"#445566"}]""");
        created.IsError.Should().NotBeTrue(created.AsText());
        var tags = await run.Db.Tags.AsNoTracking().OrderBy(t => t.Name).ToListAsync();
        tags.Select(t => t.Name).Should().Equal("Gym", "Work");

        var updated = await run.Tools.UpdateTag(run.Principal,
            itemsJson: $$"""[{"tag_id":"{{tags[0].Id}}","name":"Run","color":"#778899"}]""");
        updated.IsError.Should().NotBeTrue(updated.AsText());
        var ids = $$"""[{"tag_id":"{{tags[0].Id}}"},{"tag_id":"{{tags[1].Id}}"}]""";
        var deleted = await run.Tools.DeleteTag(run.Principal, itemsJson: ids);
        deleted.IsError.Should().NotBeTrue(deleted.AsText());
        (await run.Db.Tags.AsNoTracking().CountAsync()).Should().Be(0);

        var restored = await run.Tools.RestoreTags(run.Principal, $"{tags[0].Id},{tags[1].Id}");
        restored.IsError.Should().NotBeTrue(restored.AsText());
        (await run.Db.Tags.AsNoTracking().Select(t => t.Name).ToListAsync()).Should().BeEquivalentTo(["Run", "Work"]);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task BulkTags_AnEmptyOrOverLimitList_IsRefusedWholeWithTheTypedMessage(string tool)
    {
        using var run = new BulkTagRun();
        var count = tool == "create" ? 0 : 101;
        var tags = await run.SeedAsync([.. Enumerable.Range(0, count).Select(index => $"Tag {index}")]);
        var over = "[" + string.Join(",", tool == "create"
            ? Enumerable.Repeat("""{"name":"A","color":"#112233"}""", 101)
            : tags.Select(tag => $$"""{"tag_id":"{{tag.Id}}","name":"A","color":"#112233"}""")) + "]";
        foreach (var (json, expected) in new[] { (over, "Cannot change more than 100 tags at once"), ("[]", "Items list must not be empty") })
        {
            var result = tool switch
            {
                "create" => await run.Tools.CreateTag(run.Principal, itemsJson: json),
                "update" => await run.Tools.UpdateTag(run.Principal, itemsJson: json),
                _ => await run.Tools.DeleteTag(run.Principal, itemsJson: json)
            };

            result.IsError.Should().BeTrue();
            result.AsText().Should().Contain(expected).And.NotContain("unexpected_error");
        }
        (await run.Db.Tags.AsNoTracking().CountAsync()).Should().Be(count);
    }

    [Fact]
    public async Task BulkTags_WhenNoItemSucceeds_TheErrorStillListsTheResultOfEachItem()
    {
        using var run = new BulkTagRun();
        await run.SeedAsync("Work");

        var result = await run.Tools.CreateTag(run.Principal, itemsJson: """[{"name":"Work","color":"#112233"}]""");

        result.IsError.Should().BeTrue();
        result.AsText().Should().Contain("No tag was changed").And.Contain("DUPLICATE_TAG_NAME");
    }
}
