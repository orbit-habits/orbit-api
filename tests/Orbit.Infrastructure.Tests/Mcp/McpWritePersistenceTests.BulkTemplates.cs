using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Api.Mcp;
using Orbit.Api.Mcp.Tools;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Mcp;

public partial class McpWritePersistenceTests
{
    [Fact]
    public async Task BulkTemplates_CreateUpdateAndDelete_PersistThroughTheRealExecutor_AndRefuseALimitBreach()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var db = database.Context;
        var user = User.Create("MCP", "mcp-templates@example.com").Value;
        db.Users.Add(user);
        await db.SaveChangesAsync();
        using var services = Services(db, validate: true);
        var tools = new ChecklistTemplateTools(services.GetRequiredService<IMediator>(), new McpExecutorBridge(Executor(db, services)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "test"));

        var created = await tools.CreateChecklistTemplate(principal,
            templatesJson: """[{"name":"Morning","items":["a"]},{"name":"Night","items":["b"]}]""");
        created.IsError.Should().NotBeTrue(created.AsText());
        var rows = await db.ChecklistTemplates.AsNoTracking().OrderBy(t => t.Name).ToListAsync();
        rows.Select(t => t.Name).Should().Equal("Morning", "Night");

        var foreign = await tools.UpdateChecklistTemplate(principal,
            templatesJson: $$"""[{"template_id":"{{rows[0].Id}}","name":"Early"},{"template_id":"{{Guid.NewGuid()}}","name":"Missing"}]""");
        foreign.AsText().Should().Contain("target_not_owned:update_checklist_template:template");
        (await db.ChecklistTemplates.AsNoTracking().Select(t => t.Name).ToListAsync()).Should().BeEquivalentTo("Morning", "Night");

        var updated = await tools.UpdateChecklistTemplate(principal,
            templatesJson: $$"""[{"template_id":"{{rows[0].Id}}","name":"Early"},{"template_id":"{{rows[1].Id}}","name":"Late"}]""");
        updated.IsError.Should().NotBeTrue(updated.AsText());
        (await db.ChecklistTemplates.AsNoTracking().Select(t => t.Name).ToListAsync()).Should().BeEquivalentTo("Early", "Late");

        var refused = await tools.UpdateChecklistTemplate(principal, templatesJson: $$"""[{"template_id":"{{rows[0].Id}}","name":" "}]""");
        refused.IsError.Should().BeTrue();
        refused.AsText().Should().Contain("invalid");

        var tooMany = "[" + string.Join(",", Enumerable.Range(0, 101).Select(i => $$"""{"name":"T{{i}}","items":["a"]}""")) + "]";
        var over = await tools.CreateChecklistTemplate(principal, templatesJson: tooMany);
        over.IsError.Should().BeTrue();
        over.AsText().Should().Contain("100").And.NotContain("unexpected_error");

        var deleted = await tools.DeleteChecklistTemplate(principal,
            templatesJson: $$"""[{"template_id":"{{rows[0].Id}}"},{"template_id":"{{rows[1].Id}}"}]""");
        deleted.IsError.Should().NotBeTrue(deleted.AsText());
        (await db.ChecklistTemplates.AsNoTracking().CountAsync()).Should().Be(0);
    }
}
