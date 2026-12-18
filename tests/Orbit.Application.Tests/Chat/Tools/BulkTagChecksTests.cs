using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class BulkTagChecksTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private Guid UserId => _pipeline.User.Id;

    public BulkTagChecksTests()
    {
        _pipeline.TagRepository.FindIgnoringFiltersAsync(Arg.Any<Expression<Func<Tag, bool>>>(),
                Arg.Any<Func<IQueryable<Tag>, IQueryable<Tag>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => _pipeline.Tags.Where(call.Arg<Expression<Func<Tag, bool>>>().Compile()).ToList());
        _pipeline.TagRepository.FindAsync(Arg.Any<Expression<Func<Tag, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => _pipeline.Tags.Where(tag => !tag.IsDeleted).Where(call.Arg<Expression<Func<Tag, bool>>>().Compile()).ToList());
        _pipeline.TagRepository.FindTrackedIgnoringFiltersAsync(Arg.Any<Expression<Func<Tag, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => _pipeline.Tags.Where(call.Arg<Expression<Func<Tag, bool>>>().Compile()).ToList());
    }

    public void Dispose() => _pipeline.Dispose();

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private Tag Seed(string name, Guid? owner = null, bool deleted = false)
    {
        var tag = Tag.Create(owner ?? UserId, name, "#112233").Value;
        if (deleted)
            tag.SoftDelete();
        _pipeline.Tags.Add(tag);
        return tag;
    }

    [Fact]
    public async Task CheckArguments_AcceptsAValidItemsCall_AndRefusesABadColorOrAForeignId()
    {
        var own = Seed("Work");
        var foreign = Seed("Foreign", Guid.NewGuid());
        var create = new CreateTagTool(_pipeline.Mediator);
        var update = new UpdateTagTool(_pipeline.Mediator);
        var delete = new DeleteTagTool(_pipeline.Mediator);

        (await create.CheckArgumentsAsync(Args("""{"items":[{"name":"Gym","color":"#112233"}]}"""), UserId, default)).IsSuccess.Should().BeTrue();
        (await create.CheckArgumentsAsync(Args("""{"items":[{"name":"Gym","color":"red"}]}"""), UserId, default)).IsFailure.Should().BeTrue();
        (await update.CheckArgumentsAsync(Args($$"""{"items":[{"tag_id":"{{own.Id}}","name":"Run","color":"#112233"}]}"""), UserId, default)).IsSuccess.Should().BeTrue();
        (await update.CheckArgumentsAsync(Args($$"""{"items":[{"tag_id":"{{foreign.Id}}","name":"Run","color":"#112233"}]}"""), UserId, default)).IsFailure.Should().BeTrue();
        (await delete.CheckArgumentsAsync(Args($$"""{"items":[{"tag_id":"{{own.Id}}"}]}"""), UserId, default)).IsSuccess.Should().BeTrue();
        (await delete.CheckArgumentsAsync(Args($$"""{"items":[{"tag_id":"{{own.Id}}"},{"tag_id":"{{foreign.Id}}"}]}"""), UserId, default)).IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task RestoreTags_RestoresTheDeletedTagsOfTheCaller_AndChecksTheyAreOwnedAndDeleted()
    {
        var own = Seed("Work", deleted: true);
        var live = Seed("Gym");
        var foreign = Seed("Foreign", Guid.NewGuid(), deleted: true);
        var tool = new RestoreTagsTool(_pipeline.Mediator);

        (await tool.CheckArgumentsAsync(Args($$"""{"tag_ids":["{{own.Id}}"]}"""), UserId, default)).IsSuccess.Should().BeTrue();
        (await tool.CheckArgumentsAsync(Args($$"""{"tag_ids":["{{live.Id}}"]}"""), UserId, default)).IsFailure.Should().BeTrue();
        (await tool.CheckArgumentsAsync(Args($$"""{"tag_ids":["{{foreign.Id}}"]}"""), UserId, default)).IsFailure.Should().BeTrue();

        var result = await tool.ExecuteAsync(Args($$"""{"tag_ids":["{{own.Id}}","{{foreign.Id}}"]}"""), UserId, default);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Be("Restored 1 of 2 tags");
        own.IsDeleted.Should().BeFalse();
        foreign.IsDeleted.Should().BeTrue();
    }

    [Theory]
    [InlineData("create_tag", "items")]
    [InlineData("update_tag", "items")]
    [InlineData("delete_tag", "items")]
    [InlineData("restore_tags", "tag_ids")]
    public async Task AnEmptyOrOverLimitList_IsRefusedWholeWithTheTypedCode(string name, string field)
    {
        IAiTool tool = name switch
        {
            "create_tag" => new CreateTagTool(_pipeline.Mediator),
            "update_tag" => new UpdateTagTool(_pipeline.Mediator),
            "delete_tag" => new DeleteTagTool(_pipeline.Mediator),
            _ => new RestoreTagsTool(_pipeline.Mediator)
        };
        string Element() => field == "tag_ids" ? $"\"{Guid.NewGuid()}\"" : $$"""{"tag_id":"{{Guid.NewGuid()}}","name":"A","color":"#112233"}""";

        var empty = await tool.ExecuteAsync(Args($$"""{"{{field}}":[]}"""), UserId, default);
        var over = await tool.ExecuteAsync(Args($$"""{"{{field}}":[{{string.Join(",", Enumerable.Range(0, 101).Select(_ => Element()))}}]}"""), UserId, default);

        empty.ErrorCode.Should().Be("VALIDATION_BULK_ITEMS_REQUIRED");
        over.ErrorCode.Should().Be("VALIDATION_BULK_TAG_ITEMS_LIMIT");
        over.Error.Should().Contain("100");
        _pipeline.Tags.Should().OnlyContain(tag => !tag.IsDeleted);
    }
}
