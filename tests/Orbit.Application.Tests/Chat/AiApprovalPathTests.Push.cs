using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed partial class AiApprovalPathTests
{
    [Theory]
    [InlineData("subscribe_push", false)]
    [InlineData("unsubscribe_push", false)]
    [InlineData("unsubscribe_push", true)]
    public async Task PushApproval_ExecutesOriginalStoredDeviceArguments(string action, bool releaseOtherAccount)
    {
        using var pipeline = new ChatToolPipeline();
        var tool = new UpdateNotificationsTool(pipeline.Mediator);
        var (executor, store, revisions) = Build(tool);
        const string endpoint = "https://fcm.googleapis.com/fcm/send/device";
        const string p256dh = "device-key";
        const string auth = "device-auth";
        var subscribing = action == "subscribe_push";
        if (!subscribing)
            pipeline.PushSubscriptions.Add(PushSubscription.Create(releaseOtherAccount ? Guid.NewGuid() : _userId, endpoint, p256dh, auth).Value);
        var arguments = JsonSerializer.SerializeToElement(new
        {
            action,
            endpoint,
            p256dh,
            auth,
            release_other_account = releaseOtherAccount
        });

        var held = await executor.ExecuteAsync(new(_userId, tool.Name, arguments,
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, IncludeChangePreview: true));

        held.Operation.Status.Should().Be(AgentOperationStatus.PendingConfirmation);
        held.PendingOperation.Should().NotBeNull();
        var preview = held.PendingOperation!;
        preview.Items.Should().ContainSingle().Which.Fields.Should().OnlyContain(field => !field.IsEditable);
        preview.ActionKey.Should().Be(action == "subscribe_push" ? "subscribePush" : "unsubscribePush");
        pipeline.PushSubscriptions.Should().HaveCount(subscribing ? 0 : 1);
        _db.ChangeTracker.Clear();
        var pending = store.GetExecution(_userId, preview.Id)!;
        JsonElement.DeepEquals(pending.Arguments, arguments).Should().BeTrue();
        (await revisions.CanApproveAsync(_userId, pending, default)).Should().BeTrue();

        var confirmation = store.Confirm(_userId, preview.Id)!;
        var approved = await executor.ExecuteAsync(new(_userId, tool.Name, pending.Arguments,
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));

        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        if (subscribing)
            pipeline.PushSubscriptions.Should().ContainSingle().Which.Should().Match<PushSubscription>(saved =>
                saved.UserId == _userId && saved.Endpoint == endpoint && saved.P256dh == p256dh && saved.Auth == auth);
        else
            pipeline.PushSubscriptions.Should().BeEmpty();
    }
}
