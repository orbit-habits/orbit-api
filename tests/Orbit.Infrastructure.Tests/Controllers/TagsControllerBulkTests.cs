using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Api.Controllers;
using Orbit.Application.Tags.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class TagsControllerBulkTests : IDisposable
{
    private readonly BulkTagScene _scene = new();
    private readonly ServiceProvider _services;
    private readonly TagsController _controller;

    public TagsControllerBulkTests()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMediatR(options => options.RegisterServicesFromAssemblyContaining<BulkCreateTagsCommand>());
        services.AddSingleton(_scene.Repository<Tag>()).AddSingleton<IGenericRepository<Tag>>(_scene.Repository<Tag>());
        services.AddSingleton<IUnitOfWork>(_scene.Unit());
        services.AddSingleton<Microsoft.Extensions.Caching.Memory.IMemoryCache>(_scene.Cache);
        _services = services.BuildServiceProvider();
        _controller = new TagsController(_services.GetRequiredService<IMediator>(), NullLogger<TagsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _scene.Owner.Id.ToString())], "Test"))
                }
            }
        };
    }

    public void Dispose()
    {
        _services.Dispose();
        _scene.Dispose();
    }

    private static BulkTagResult Body(IActionResult result) =>
        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<BulkTagResult>().Subject;

    [Fact]
    public async Task BulkCreate_Update_Delete_AndRestore_ReachTheStoreThroughTheRealHandlers()
    {
        var created = Body(await _controller.BulkCreateTags(new TagsController.BulkCreateTagsRequest(
            [new TagsController.CreateTagRequest("Work", "#112233"), new TagsController.CreateTagRequest("Gym", "#445566")]), default));
        created.Results.Should().OnlyContain(r => r.Status == BulkTagStatus.Success);
        _scene.Db.ChangeTracker.Clear();
        var ids = await _scene.Db.Tags.AsNoTracking().OrderBy(t => t.Name).Select(t => t.Id).ToListAsync();
        ids.Should().HaveCount(2);

        var updated = Body(await _controller.BulkUpdateTags(new TagsController.BulkUpdateTagsRequest(
            [new TagsController.BulkUpdateTagItemRequest(ids[0], "Run", "#778899")]), default));
        updated.Results.Should().ContainSingle().Which.Status.Should().Be(BulkTagStatus.Success);

        var deleted = Body(await _controller.BulkDeleteTags(new TagsController.BulkTagIdsRequest(ids.Select(id => new TagsController.BulkTagIdItemRequest(id)).ToList()), default));
        deleted.Results.Should().OnlyContain(r => r.Status == BulkTagStatus.Success);
        (await _scene.Db.Tags.AsNoTracking().CountAsync()).Should().Be(0);

        var restored = Body(await _controller.BulkRestoreTags(new TagsController.BulkTagIdsRequest(ids.Select(id => new TagsController.BulkTagIdItemRequest(id)).ToList()), default));
        restored.Results.Should().OnlyContain(r => r.Status == BulkTagStatus.Success);
        (await _scene.Db.Tags.AsNoTracking().Select(t => t.Name).ToListAsync()).Should().BeEquivalentTo(["Run", "Work"]);
    }
}
