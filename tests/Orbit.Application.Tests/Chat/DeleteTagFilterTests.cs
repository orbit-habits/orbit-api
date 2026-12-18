using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

public sealed class DeleteTagFilterTests : IDisposable
{
    private const string NameStart = """{"filter":{"name_starts_with":"etiqueta"},"tag_id":null,"items":null}""";
    private readonly OrbitDbContext _db = new(new DbContextOptionsBuilder<OrbitDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly ChatToolPipeline _pipeline;
    private readonly PendingOperationChangePreviewer _previewer;
    private readonly DeleteTagTool _delete;
    private Guid UserId => _pipeline.User.Id;

    public DeleteTagFilterTests()
    {
        var tags = new GenericRepository<Tag>(_db);
        _pipeline = new(services => services.AddSingleton<IGenericRepository<Tag>>(tags));
        _pipeline.UnitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(_ => _db.SaveChangesAsync());
        _delete = new(_pipeline.Mediator);
        var registry = new AiToolRegistry([_delete, new UpdateTagTool(_pipeline.Mediator), new RestoreTagsTool(_pipeline.Mediator)]);
        _previewer = new(_pipeline.HabitRepository, _pipeline.GoalRepository, tags, _pipeline.UserDates, registry,
            new DestructiveOperationPreviewer(_db));
    }

    public void Dispose()
    {
        _pipeline.Dispose();
        _db.Dispose();
    }

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private Tag Seed(string name, Guid? owner = null, bool deleted = false)
    {
        var tag = Tag.Create(owner ?? UserId, name, "#112233").Value;
        if (deleted)
            tag.SoftDelete();
        _db.Tags.Add(tag);
        _db.SaveChanges();
        return tag;
    }

    private List<Tag> SeedNumbered(int count) =>
        Enumerable.Range(1, count).Select(number => Seed($"Etiqueta {number}")).ToList();

    private async Task<PendingOperationChangePreview?> PreviewAsync(string operationId, JsonElement arguments)
    {
        var preview = await _previewer.PreviewAsync(UserId, operationId, arguments);
        preview.IsSuccess.Should().BeTrue(preview.Error);
        return preview.Value;
    }

    private static IEnumerable<string?> ListedIds(JsonElement arguments) =>
        arguments.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("tag_id").GetString());

    [Fact]
    public async Task DeleteByNameStart_PreviewsEveryMatchingTag_AndTheApprovalDeletesThoseTagsOnly()
    {
        var matching = SeedNumbered(80);
        Seed("Trabalho");
        Seed("Minha etiqueta");
        Seed("Etiqueta apagada", deleted: true);
        Seed("Etiqueta alheia", Guid.NewGuid());

        (await _delete.CheckArgumentsAsync(Args(NameStart), UserId, default)).IsSuccess.Should().BeTrue();
        var preview = await PreviewAsync("delete_tag", Args(NameStart));

        preview!.ChangeTargetCount.Should().Be(80);
        preview.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(matching.Select(tag => (Guid?)tag.Id));
        var stored = preview.ExecutionArguments!.Value;
        ListedIds(stored).Should().BeEquivalentTo(matching.Select(tag => tag.Id.ToString()));
        (await PreviewAsync("delete_tag", stored))!.PreviewFingerprint.Should().Be(preview.PreviewFingerprint);

        var later = Seed("Etiqueta nova");
        var result = await _delete.ExecuteAsync(stored, UserId, default);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Be("Deleted 80 of 80 tags");
        matching.Should().OnlyContain(tag => tag.IsDeleted);
        later.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteByNameStart_WithNoMatchingTag_IsATypedRefusalWithNoPreview()
    {
        Seed("Trabalho");

        var check = await _delete.CheckArgumentsAsync(Args(NameStart), UserId, default);

        check.ErrorCode.Should().Be(ErrorMessages.TagNotFound.Code);
        (await PreviewAsync("delete_tag", Args(NameStart))).Should().BeNull();
    }

    [Fact]
    public async Task DeleteByNameStart_OverTheItemLimit_IsRefusedWhole()
    {
        SeedNumbered(AppConstants.MaxBulkOperationSize + 1);

        var check = await _delete.CheckArgumentsAsync(Args(NameStart), UserId, default);

        check.ErrorCode.Should().Be(ValidationErrorCodes.BulkTagItemsLimit);
        (await PreviewAsync("delete_tag", Args(NameStart))).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"filter":{"name_starts_with":" "}}""")]
    [InlineData("""{"filter":{}}""")]
    [InlineData("""{"filter":{"name_starts_with":"Etiqueta"},"items":[]}""")]
    [InlineData("""{"filter":{"name_starts_with":"Etiqueta"},"tag_id":"3f2504e0-4f89-11d3-9a0c-0305e82c3301"}""")]
    public async Task DeleteByNameStart_WithABlankStartOrAListBesideIt_ChangesNothing(string json)
    {
        var tag = Seed("Etiqueta 1");

        (await _delete.CheckArgumentsAsync(Args(json), UserId, default)).IsFailure.Should().BeTrue();
        (await _delete.ExecuteAsync(Args(json), UserId, default)).Success.Should().BeFalse();
        (await PreviewAsync("delete_tag", Args(json))).Should().BeNull();
        tag.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task RecolorByNameStart_KeepsEachNameAndListsEveryMatchingTag()
    {
        var matching = SeedNumbered(3);
        Seed("Trabalho");

        var preview = await PreviewAsync("update_tag", Args("""{"filter":{"name_starts_with":"Etiqueta"},"color":"#445566"}"""));

        preview!.ChangeTargetCount.Should().Be(3);
        var items = preview.ExecutionArguments!.Value.GetProperty("items").EnumerateArray().ToList();
        items.Select(item => item.GetProperty("name").GetString()).Should().Equal(matching.Select(tag => tag.Name));
        items.Should().OnlyContain(item => item.GetProperty("color").GetString() == "#445566");
    }

    [Fact]
    public async Task RestoreByNameStart_ListsTheDeletedMatchesOnly()
    {
        var deleted = Seed("Etiqueta 1", deleted: true);
        Seed("Etiqueta 2");
        Seed("Trabalho", deleted: true);

        var preview = await PreviewAsync("restore_tags", Args("""{"filter":{"name_starts_with":"Etiqueta"},"tag_ids":null}"""));

        preview!.ChangeTargetCount.Should().Be(1);
        preview.ExecutionArguments!.Value.GetProperty("tag_ids").EnumerateArray().Select(id => id.GetString())
            .Should().Equal(deleted.Id.ToString());
    }
}
