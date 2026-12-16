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

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task AnEmptyOrOverLimitList_IsRefusedWholeWithTheTypedCodeAndWritesNothing(string tool)
    {
        IAiTool target = tool switch
        {
            "create" => new CreateChecklistTemplateTool(app.Mediator),
            "update" => new UpdateChecklistTemplateTool(app.Mediator),
            _ => new DeleteChecklistTemplateTool(app.Mediator)
        };
        var over = string.Join(",", Enumerable.Range(0, 101).Select(i =>
            $$"""{"template_id":"{{Guid.NewGuid()}}","name":"T{{i}}","items":["a"]}"""));

        var tooMany = await target.ExecuteAsync(Parse($$"""{"templates":[{{over}}]}"""), UserId, CancellationToken.None);
        var empty = await target.ExecuteAsync(Parse("""{"templates":[]}"""), UserId, CancellationToken.None);

        tooMany.ErrorCode.Should().Be("VALIDATION_BULK_TEMPLATE_LIMIT");
        tooMany.Error.Should().Contain("100");
        empty.ErrorCode.Should().Be("VALIDATION_BULK_ITEMS_REQUIRED");
        app.ChecklistTemplates.Should().BeEmpty();
        await app.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BulkUpdateCheck_RunsTheEntityGuardsOfTheHandler_AndTheExecuteCheckIsSkippedForTemplates()
    {
        var own = Seed("Morning");
        var update = new UpdateChecklistTemplateTool(app.Mediator);
        var tooLong = string.Join(",", Enumerable.Range(0, 51).Select(i => $"\"t{i}\""));

        (await update.CheckArgumentsAsync(Parse($$"""{"templates":[{"template_id":"{{own.Id}}","name":"Night"}]}"""), UserId, default)).IsSuccess.Should().BeTrue();
        (await update.CheckArgumentsAsync(Parse($$"""{"templates":[{"template_id":"{{own.Id}}","items":[{{tooLong}}]}]}"""), UserId, default)).IsFailure.Should().BeTrue();
        (await update.CheckArgumentsAsync(Parse($$"""{"templates":[{"template_id":"{{own.Id}}","name":" "}]}"""), UserId, default)).IsFailure.Should().BeTrue();
        (await update.CheckArgumentsAsync(Parse($$"""{"templates":[{"template_id":"{{own.Id}}"}]}"""), UserId, default)).IsFailure.Should().BeTrue();
        (await update.CheckArgumentsAsync(Parse($$"""{"templates":[{"template_id":"{{Guid.NewGuid()}}","name":"X"}]}"""), UserId, default)).IsFailure.Should().BeTrue();
        (await new DeleteChecklistTemplateTool(app.Mediator).CheckArgumentsAsync(
            Parse($$"""{"templates":[{"template_id":"{{own.Id}}"}]}"""), UserId, default)).IsSuccess.Should().BeTrue();
        (await new CreateChecklistTemplateTool(app.Mediator).CheckArgumentsAsync(
            Parse("""{"templates":[{"name":"A","items":["a"]}]}"""), UserId, default)).IsSuccess.Should().BeTrue();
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
