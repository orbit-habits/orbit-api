using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class ChecklistTemplateBulkToolTests : IDisposable
{
    private readonly ChatToolPipeline app = new();
    private Guid UserId => app.User.Id;

    public void Dispose() => app.Dispose();

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private ChecklistTemplate Seed(string name)
    {
        var template = ChecklistTemplate.Create(UserId, name, ["a"]).Value;
        app.ChecklistTemplates.Add(template);
        return template;
    }

    [Fact]
    public async Task Create_WithTemplates_SavesOnceAndReportsTheInvalidItem()
    {
        var args = Parse("""{"templates":[{"name":"Morning","items":["a"]},{"name":"","items":["a"]},{"name":"Night","items":["b"]}]}""");

        var result = await new CreateChecklistTemplateTool(app.Mediator).ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Payload.Should().BeOfType<BulkTemplateResult>().Which.Results.Select(item => item.Status).Should()
            .Equal(BulkTemplateStatus.Success, BulkTemplateStatus.Invalid, BulkTemplateStatus.Success);
        app.ChecklistTemplates.Select(t => t.Name).Should().Equal("Morning", "Night");
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_WithTemplates_ChangesEveryOwnedTemplateInOneSave()
    {
        var first = Seed("One");
        var second = Seed("Two");
        var args = Parse($$"""{"templates":[{"template_id":"{{first.Id}}","name":"Uno"},{"template_id":"{{second.Id}}","items":["x","y"]}]}""");

        var result = await new UpdateChecklistTemplateTool(app.Mediator).ExecuteAsync(args, UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        first.Name.Should().Be("Uno");
        second.Items.Should().Equal("x", "y");
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_WithTemplates_DeletesOwnedTemplatesInOneSaveAndFailsWhenNoneMatch()
    {
        var owned = Seed("One");
        var args = Parse($$"""{"templates":[{"template_id":"{{owned.Id}}"}]}""");
        var none = Parse($$"""{"templates":[{"template_id":"{{Guid.NewGuid()}}"}]}""");
        var tool = new DeleteChecklistTemplateTool(app.Mediator);

        var missing = await tool.ExecuteAsync(none, UserId, CancellationToken.None);
        var result = await tool.ExecuteAsync(args, UserId, CancellationToken.None);

        missing.Success.Should().BeFalse();
        result.Success.Should().BeTrue();
        owned.IsDeleted.Should().BeTrue();
        await app.UnitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_RefusesOneHundredAndOneTemplatesWholeAndWritesNothing()
    {
        var templates = string.Join(",", Enumerable.Range(0, 101).Select(i => $$"""{"name":"T{{i}}","items":["a"]}"""));

        var refuse = () => new CreateChecklistTemplateTool(app.Mediator)
            .ExecuteAsync(Parse($$"""{"templates":[{{templates}}]}"""), UserId, CancellationToken.None);

        await refuse.Should().ThrowAsync<FluentValidation.ValidationException>();
        app.ChecklistTemplates.Should().BeEmpty();
        await app.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Create_RefusesTemplatesTogetherWithTheSingleArguments()
    {
        var result = await new CreateChecklistTemplateTool(app.Mediator).ExecuteAsync(
            Parse("""{"name":"A","items":["a"],"templates":[{"name":"B","items":["b"]}]}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        app.ChecklistTemplates.Should().BeEmpty();
    }

    [Fact]
    public void EveryTool_ListsTheTemplatesArrayWithTheMaximum()
    {
        foreach (var schema in new object[]
        {
            new CreateChecklistTemplateTool(app.Mediator).GetParameterSchema(),
            new UpdateChecklistTemplateTool(app.Mediator).GetParameterSchema(),
            new DeleteChecklistTemplateTool(app.Mediator).GetParameterSchema()
        })
        {
            var node = JsonSerializer.SerializeToElement(schema).GetProperty("properties").GetProperty("templates");
            node.GetProperty("maxItems").GetInt32().Should().Be(100);
        }
    }
}
