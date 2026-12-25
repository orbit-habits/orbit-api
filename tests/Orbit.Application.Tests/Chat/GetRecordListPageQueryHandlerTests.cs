using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Queries;
using Orbit.Application.ApiKeys.Queries;
using Orbit.Application.ChecklistTemplates.Queries;
using Orbit.Application.Notifications.Queries;
using Orbit.Application.Tags.Queries;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat;

public class GetRecordListPageQueryHandlerTests
{
    [Fact]
    public async Task Notifications_ThirtySevenRows_PageThroughToTheEnd()
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        var items = SeedNotifications(pipeline, 37);
        var card = RecordListCardBuilder.BuildNotificationPage(new GetNotificationsResponse(items.Take(10).ToList(), 0, 37), userId, 0);

        card.Items.Select(item => item.Title).Should().Equal(items.Take(10).Select(item => item.Title));
        card.TotalCount.Should().Be(37);
        for (var offset = 10; offset < 37; offset += 10)
        {
            card.NextCursor.Should().NotBeNull();
            var result = await pipeline.Mediator.Send(new GetRecordListPageQuery(userId, "notifications", card.NextCursor!));
            result.IsSuccess.Should().BeTrue();
            card = result.Value;
            card.TotalCount.Should().Be(37);
            card.Items.Select(item => item.Title).Should().Equal(items.Skip(offset).Take(10).Select(item => item.Title));
        }

        card.Items.Should().HaveCount(7);
        card.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task CursorFromAnotherAccountOrKind_ReturnsFailureWithoutReadingRecords()
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        var cursor = RecordListCursor.Create(userId, "notifications", 10);

        var accountResult = await pipeline.Mediator.Send(new GetRecordListPageQuery(Guid.NewGuid(), "notifications", cursor));
        var kindResult = await pipeline.Mediator.Send(new GetRecordListPageQuery(userId, "tags", cursor));

        accountResult.IsFailure.Should().BeTrue();
        kindResult.IsFailure.Should().BeTrue();
        pipeline.NotificationRepository.ReceivedCalls().Should().BeEmpty();
        pipeline.TagRepository.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("tags")]
    [InlineData("templates")]
    [InlineData("keys")]
    public async Task ReferenceRecords_PageFromElevenThroughLastPage(string kind)
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        var now = new DateTime(2026, 9, 25, 12, 0, 0, DateTimeKind.Utc);
        pipeline.Tags.AddRange(Enumerable.Range(0, 23).Select(index =>
            Tag.Create(userId, $"Tag {index}", "#ffffff").Value));
        pipeline.ChecklistTemplates.AddRange(Enumerable.Range(0, 23).Select(index =>
            ChecklistTemplate.Create(userId, $"Template {index}", ["Step"]).Value));
        pipeline.ApiKeys.AddRange(Enumerable.Range(0, 23).Select(index =>
            ApiKey.Create(userId, $"Key {index}").Value.Entity));
        var tags = (await pipeline.Mediator.Send(new GetTagsQuery(userId, BypassCache: true))).Value;
        var templates = (await pipeline.Mediator.Send(new GetChecklistTemplatesQuery(userId, BypassCache: true))).Value;
        var keys = (await pipeline.Mediator.Send(new GetApiKeysQuery(userId, BypassCache: true))).Value;
        var card = kind switch
        {
            "tags" => RecordListCardBuilder.BuildTags(tags, userId),
            "templates" => RecordListCardBuilder.BuildTemplates(templates, userId),
            _ => RecordListCardBuilder.BuildKeys(keys, now, userId)
        };

        card.Items.Should().HaveCount(10);
        card.TotalCount.Should().Be(23);
        for (var offset = 10; offset < 23; offset += 10)
        {
            var result = await pipeline.Mediator.Send(new GetRecordListPageQuery(userId, kind, card.NextCursor!));
            result.IsSuccess.Should().BeTrue();
            card = result.Value;
            card.Items.Should().HaveCount(Math.Min(10, 23 - offset));
        }

        card.NextCursor.Should().BeNull();
        var exhausted = await pipeline.Mediator.Send(new GetRecordListPageQuery(userId, kind,
            RecordListCursor.Create(userId, kind, 30)));
        exhausted.IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task Notifications_ExhaustedCursor_ReturnsFailure()
    {
        using var pipeline = new ChatToolPipeline();
        var userId = pipeline.User.Id;
        SeedNotifications(pipeline, 10);

        var result = await pipeline.Mediator.Send(new GetRecordListPageQuery(userId, "notifications",
            RecordListCursor.Create(userId, "notifications", 10)));

        result.IsFailure.Should().BeTrue();
    }

    private static List<NotificationItemDto> SeedNotifications(ChatToolPipeline pipeline, int count)
    {
        pipeline.Notifications.AddRange(Enumerable.Range(0, count)
            .Select(index => Notification.Create(pipeline.User.Id, $"Notice {index}", "Body")));
        return pipeline.Notifications.OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.Id)
            .Select(row => new NotificationItemDto(row.Id, row.Title, row.Body, null, null, false, row.CreatedAtUtc))
            .ToList();
    }
}
