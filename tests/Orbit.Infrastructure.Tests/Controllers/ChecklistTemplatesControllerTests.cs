using System.Linq.Expressions;
using System.Security.Claims;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Api.Middleware;
using Orbit.Application.ChecklistTemplates.Queries;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

public sealed class ChecklistTemplatesControllerTests : IDisposable
{
    private readonly IGenericRepository<ChecklistTemplate> _templates = Substitute.For<IGenericRepository<ChecklistTemplate>>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ILogger<ChecklistTemplatesController> _logger = Substitute.For<ILogger<ChecklistTemplatesController>>();
    private readonly ServiceProvider _services;
    private readonly ChecklistTemplatesController _controller;
    private static readonly Guid UserId = Guid.NewGuid();

    public ChecklistTemplatesControllerTests()
    {
        _services = RealMediator.Create(services => services.AddSingleton(_templates).AddSingleton(_unitOfWork));
        _controller = new ChecklistTemplatesController(RealMediator.Of(_services), _logger);
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) };
        var identity = new ClaimsIdentity(claims, "Test");
        var principal = new ClaimsPrincipal(identity);
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task GetTemplates_Success_ReturnsOk()
    {
        var template = ChecklistTemplate.Create(UserId, "Morning Routine", ["Brush teeth"]).Value;
        _templates.FindAsync(Arg.Any<Expression<Func<ChecklistTemplate, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { template }.Where(call.Arg<Expression<Func<ChecklistTemplate, bool>>>().Compile()).ToList());

        var result = await _controller.GetTemplates(CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeAssignableTo<IReadOnlyList<ChecklistTemplateResponse>>()
            .Which.Should().ContainSingle(item => item.Id == template.Id && item.Name == "Morning Routine");
    }

    [Fact]
    public async Task GetTemplates_EmptyUser_IsRejectedByValidation()
    {
        _controller.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.Empty.ToString())], "Test"));

        var act = () => _controller.GetTemplates(CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        await _templates.DidNotReceiveWithAnyArgs().FindAsync(default!, default);
    }

    [Fact]
    public async Task CreateTemplate_Success_ReturnsCreated()
    {
        var request = new ChecklistTemplatesController.CreateTemplateRequest("Morning Routine", ["Brush teeth", "Exercise"]);
        var result = await _controller.CreateTemplate(request, CancellationToken.None);

        result.Should().BeOfType<CreatedResult>();
        await _templates.Received(1).AddAsync(
            Arg.Is<ChecklistTemplate>(template => template.UserId == UserId
                && template.Name == "Morning Routine"
                && template.Items.SequenceEqual(new[] { "Brush teeth", "Exercise" })),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateTemplate_Failure_ReturnsBadRequest()
    {
        var request = new ChecklistTemplatesController.CreateTemplateRequest("Morning Routine", []);
        var result = await _controller.CreateTemplate(request, CancellationToken.None);

        var failure = result.Should().BeAssignableTo<ObjectResult>().Subject;
        failure.StatusCode.Should().Be(400);
        failure.Value.Should().BeOfType<ErrorResponse>().Which.ErrorCode.Should().Be(DomainErrors.TemplateItemsRequired.Code);
        await _templates.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
    }

    [Fact]
    public async Task DeleteTemplate_Success_ReturnsNoContent()
    {
        var template = ChecklistTemplate.Create(UserId, "Morning Routine", ["Brush teeth"]).Value;
        _templates.FindOneTrackedAsync(
            Arg.Any<Expression<Func<ChecklistTemplate, bool>>>(),
            Arg.Any<Func<IQueryable<ChecklistTemplate>, IQueryable<ChecklistTemplate>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Expression<Func<ChecklistTemplate, bool>>>().Compile()(template) ? template : null);

        var result = await _controller.DeleteTemplate(template.Id, CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        template.IsDeleted.Should().BeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteTemplate_UnknownTemplate_ReturnsNotFound()
    {
        var result = await _controller.DeleteTemplate(Guid.NewGuid(), CancellationToken.None);

        var failure = result.Should().BeAssignableTo<ObjectResult>().Subject;
        failure.StatusCode.Should().Be(404);
        failure.Value.Should().BeOfType<ErrorResponse>().Which.ErrorCode.Should().Be(ErrorCodes.TemplateNotFound);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }
}
