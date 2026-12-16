using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Orbit.Api.Controllers;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class ChecklistTemplatesControllerBulkTests : IDisposable
{
    private readonly SqliteOrbitDbContextFactory _database = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly ServiceProvider _services;
    private readonly ChecklistTemplatesController _controller;
    private readonly User _owner = User.Create("Owner", "owner-templates@example.com").Value;

    public ChecklistTemplatesControllerBulkTests()
    {
        _database.Context.Users.Add(_owner);
        _database.Context.SaveChanges();
        var services = new ServiceCollection().AddLogging();
        services.AddMediatR(options => options.RegisterServicesFromAssemblyContaining<BulkCreateChecklistTemplatesCommand>());
        services.AddSingleton<IGenericRepository<ChecklistTemplate>>(new GenericRepository<ChecklistTemplate>(_database.Context));
        services.AddSingleton<IUnitOfWork>(new UnitOfWork(_database.Context, new DatabaseConnectionSettings()));
        services.AddSingleton<IMemoryCache>(_cache);
        _services = services.BuildServiceProvider();
        _controller = new ChecklistTemplatesController(_services.GetRequiredService<IMediator>(),
            NullLogger<ChecklistTemplatesController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _owner.Id.ToString())], "Test"))
                }
            }
        };
    }

    public void Dispose()
    {
        _services.Dispose();
        _cache.Dispose();
        _database.Dispose();
    }

    private static BulkTemplateResult Body(IActionResult result) =>
        result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<BulkTemplateResult>().Subject;

    [Fact]
    public async Task ANullElementOrANullChecklistItem_IsAPerItemResultAndNeverAFailedCall()
    {
        var created = Body(await _controller.BulkCreateTemplates(new ChecklistTemplatesController.BulkCreateTemplatesRequest(
            [null!, new ChecklistTemplatesController.CreateTemplateRequest("Bad", ["a", null!]),
             new ChecklistTemplatesController.CreateTemplateRequest("Good", ["a"])]), default));
        created.Results.Select(r => r.Status).Should().Equal(
            BulkTemplateStatus.Invalid, BulkTemplateStatus.Invalid, BulkTemplateStatus.Success);
        var id = created.Results[2].TemplateId!.Value;

        var updated = Body(await _controller.BulkUpdateTemplates(new ChecklistTemplatesController.BulkUpdateTemplatesRequest(
            [null!, new ChecklistTemplatesController.BulkUpdateTemplateItem(id, "Renamed")]), default));
        updated.Results.Select(r => r.Status).Should().Equal(BulkTemplateStatus.NotFound, BulkTemplateStatus.Success);

        var deleted = Body(await _controller.BulkDeleteTemplates(new ChecklistTemplatesController.BulkDeleteTemplatesRequest(
            [null!, new ChecklistTemplatesController.BulkDeleteTemplateItem(id)]), default));
        deleted.Results.Select(r => r.Status).Should().Equal(BulkTemplateStatus.NotFound, BulkTemplateStatus.Success);
        (await _database.Context.ChecklistTemplates.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task UpdateTemplate_ChangesTheNameOfTheOwnedTemplate()
    {
        var created = Body(await _controller.BulkCreateTemplates(new ChecklistTemplatesController.BulkCreateTemplatesRequest(
            [new ChecklistTemplatesController.CreateTemplateRequest("Morning", ["a"])]), default));
        var id = created.Results[0].TemplateId!.Value;

        var result = await _controller.UpdateTemplate(id, new ChecklistTemplatesController.UpdateTemplateRequest("Evening", null), default);

        result.Should().BeOfType<NoContentResult>();
        _database.Context.ChangeTracker.Clear();
        (await _database.Context.ChecklistTemplates.AsNoTracking().SingleAsync()).Name.Should().Be("Evening");
    }
}
