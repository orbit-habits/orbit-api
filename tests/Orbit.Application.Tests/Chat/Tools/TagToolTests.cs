using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tags.Queries;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public class TagToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private Guid UserId => _pipeline.User.Id;

    public void Dispose() => _pipeline.Dispose();

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public async Task ListTags_Success_ReturnsPayload()
    {
        var tag = Tag.Create(UserId, "Health", "#ffffff").Value;
        _pipeline.Tags.Add(tag);

        var result = await new ListTagsTool(_pipeline.Mediator).ExecuteAsync(Args("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Payload.Should().BeEquivalentTo(new[] { new TagResponse(tag.Id, "Health", "#ffffff") });
    }

    [Fact]
    public async Task ListTags_EmptyUser_ThrowsValidationException()
    {
        var act = () => new ListTagsTool(_pipeline.Mediator).ExecuteAsync(Args("{}"), Guid.Empty, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task CreateTag_Success_ReturnsIdAndName()
    {
        var result = await new CreateTagTool(_pipeline.Mediator)
            .ExecuteAsync(Args("""{"name":"Health","color":"#FF0000"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        var saved = _pipeline.Tags.Should().ContainSingle().Subject;
        result.EntityId.Should().Be(saved.Id.ToString());
        result.EntityName.Should().Be("Health");
        saved.Color.Should().Be("#FF0000");
    }

    [Fact]
    public async Task CreateTag_Failure_ReturnsError()
    {
        _pipeline.Tags.Add(Tag.Create(UserId, "Health", "#FF0000").Value);

        var result = await new CreateTagTool(_pipeline.Mediator)
            .ExecuteAsync(Args("""{"name":"Health","color":"#FF0000"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.DuplicateTagName.Message);
        _pipeline.Tags.Should().HaveCount(1);
    }

    [Fact]
    public async Task CreateTag_MissingColor_ReturnsErrorWithoutCallingMediator()
    {
        var result = await new CreateTagTool(_pipeline.Mediator)
            .ExecuteAsync(Args("""{"name":"Health"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        _pipeline.Tags.Should().BeEmpty();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateTag_Success_ReturnsIdAndName()
    {
        var tag = Tag.Create(UserId, "Health", "#FF0000").Value;
        _pipeline.Tags.Add(tag);

        var result = await new UpdateTagTool(_pipeline.Mediator)
            .ExecuteAsync(Args($$"""{"tag_id":"{{tag.Id}}","name":"Renamed","color":"#00FF00"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(tag.Id.ToString());
        result.EntityName.Should().Be("Renamed");
        tag.Name.Should().Be("Renamed");
        tag.Color.Should().Be("#00FF00");
    }

    [Fact]
    public async Task UpdateTag_InvalidId_ReturnsErrorWithoutCallingMediator()
    {
        var result = await new UpdateTagTool(_pipeline.Mediator)
            .ExecuteAsync(Args("""{"tag_id":"not-a-guid","name":"X","color":"#000"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("tag_id");
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteTag_Success_ReturnsId()
    {
        var tag = Tag.Create(UserId, "Health", "#FF0000").Value;
        _pipeline.Tags.Add(tag);

        var result = await new DeleteTagTool(_pipeline.Mediator)
            .ExecuteAsync(Args($$"""{"tag_id":"{{tag.Id}}"}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityId.Should().Be(tag.Id.ToString());
        tag.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task DeleteTag_MissingId_ReturnsErrorWithoutCallingMediator()
    {
        var result = await new DeleteTagTool(_pipeline.Mediator)
            .ExecuteAsync(Args("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReorderGoals_Success_ReturnsCount()
    {
        var first = Goal.Create(new Goal.CreateGoalParams(UserId, "First", 10, "pages", Position: 0)).Value;
        var second = Goal.Create(new Goal.CreateGoalParams(UserId, "Second", 5, "runs", Position: 1)).Value;
        _pipeline.Goals.AddRange([first, second]);

        var result = await new ReorderGoalsTool(_pipeline.Mediator)
            .ExecuteAsync(Args($$"""{"positions":[{"goal_id":"{{first.Id}}","position":1},{"goal_id":"{{second.Id}}","position":0}]}"""), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("2 goals");
        second.Position.Should().Be(0);
        first.Position.Should().Be(1);
    }

    [Fact]
    public async Task ReorderGoals_Failure_ReturnsError()
    {
        var goalId = Guid.NewGuid();

        var result = await new ReorderGoalsTool(_pipeline.Mediator)
            .ExecuteAsync(Args($$"""{"positions":[{"goal_id":"{{goalId}}","position":0}]}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.GoalNotFound.Message);
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReorderGoals_MissingPositions_ReturnsErrorWithoutCallingMediator()
    {
        var result = await new ReorderGoalsTool(_pipeline.Mediator)
            .ExecuteAsync(Args("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReorderGoals_InvalidGoalId_ReturnsErrorWithoutCallingMediator()
    {
        var result = await new ReorderGoalsTool(_pipeline.Mediator)
            .ExecuteAsync(Args("""{"positions":[{"goal_id":"nope","position":0}]}"""), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetReferralCode_Success_ReturnsCode()
    {
        var result = await new GetReferralCodeTool(_pipeline.Mediator).ExecuteAsync(Args("{}"), UserId, CancellationToken.None);

        result.Success.Should().BeTrue();
        _pipeline.User.ReferralCode.Should().HaveLength(8);
        result.EntityName.Should().Be(_pipeline.User.ReferralCode);
        var payload = JsonSerializer.Serialize(result.Payload);
        payload.Should().Contain(_pipeline.User.ReferralCode);
    }

    [Fact]
    public async Task GetReferralCode_Failure_ReturnsError()
    {
        var result = await new GetReferralCodeTool(_pipeline.Mediator).ExecuteAsync(Args("{}"), Guid.NewGuid(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
    }
}
