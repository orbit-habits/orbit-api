using Asp.Versioning;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orbit.Api.Extensions;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.ChecklistTemplates.Queries;

namespace Orbit.Api.Controllers;

[Authorize]
[ApiController]
[ApiVersion(1.0)]
[ApiVersion(2.0)]
[Route("api/checklist-templates")]
public partial class ChecklistTemplatesController(IMediator mediator, ILogger<ChecklistTemplatesController> logger) : ControllerBase
{
    public record CreateTemplateRequest(string Name, IReadOnlyList<string> Items);
    public record UpdateTemplateRequest(string? Name = null, IReadOnlyList<string>? Items = null);
    public record BulkCreateTemplatesRequest(IReadOnlyList<CreateTemplateRequest> Items);
    public record BulkUpdateTemplateItem(Guid Id, string? Name = null, IReadOnlyList<string>? Items = null);
    public record BulkUpdateTemplatesRequest(IReadOnlyList<BulkUpdateTemplateItem> Items);
    public record BulkDeleteTemplateItem(Guid Id);
    public record BulkDeleteTemplatesRequest(IReadOnlyList<BulkDeleteTemplateItem> Items);

    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetTemplates(CancellationToken cancellationToken)
    {
        var query = new GetChecklistTemplatesQuery(HttpContext.GetUserId());
        var result = await mediator.Send(query, cancellationToken);
        return result.ToPayGateAwareResult(v => Ok(v));
    }

    [HttpPost]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateTemplate(
        [FromBody] CreateTemplateRequest request,
        CancellationToken cancellationToken)
    {
        var command = new CreateChecklistTemplateCommand(HttpContext.GetUserId(), request.Name, request.Items);
        var result = await mediator.Send(command, cancellationToken);

        if (result.IsSuccess)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogChecklistTemplateCreated(result.Value, HttpContext.GetUserId());
            return Created($"/api/checklist-templates/{result.Value}", new { id = result.Value });
        }
        return result.ToErrorResult();
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateTemplate(
        Guid id,
        [FromBody] UpdateTemplateRequest request,
        CancellationToken cancellationToken)
    {
        var command = new UpdateChecklistTemplateCommand(HttpContext.GetUserId(), id, request.Name, request.Items);
        var result = await mediator.Send(command, cancellationToken);
        return result.IsSuccess ? NoContent() : result.ToErrorResult();
    }

    [HttpPost("bulk")]
    [ProducesResponseType<BulkTemplateResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> BulkCreateTemplates(
        [FromBody] BulkCreateTemplatesRequest request,
        CancellationToken cancellationToken)
    {
        var command = new BulkCreateChecklistTemplatesCommand(HttpContext.GetUserId(),
            request.Items.Select(item => new BulkTemplateCreateItem(item.Name, item.Items)).ToList());
        var result = await mediator.Send(command, cancellationToken);
        return result.ToPayGateAwareResult(v => Ok(v));
    }

    [HttpPut("bulk")]
    [ProducesResponseType<BulkTemplateResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> BulkUpdateTemplates(
        [FromBody] BulkUpdateTemplatesRequest request,
        CancellationToken cancellationToken)
    {
        var command = new BulkUpdateChecklistTemplatesCommand(HttpContext.GetUserId(),
            request.Items.Select(item => new BulkTemplateUpdateItem(item.Id, item.Name, item.Items)).ToList());
        var result = await mediator.Send(command, cancellationToken);
        return result.ToPayGateAwareResult(v => Ok(v));
    }

    [HttpDelete("bulk")]
    [ProducesResponseType<BulkTemplateResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> BulkDeleteTemplates(
        [FromBody] BulkDeleteTemplatesRequest request,
        CancellationToken cancellationToken)
    {
        var command = new BulkDeleteChecklistTemplatesCommand(HttpContext.GetUserId(),
            request.Items.Select(item => item.Id).ToList());
        var result = await mediator.Send(command, cancellationToken);
        return result.ToPayGateAwareResult(v => Ok(v));
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> DeleteTemplate(Guid id, CancellationToken cancellationToken)
    {
        var command = new DeleteChecklistTemplateCommand(HttpContext.GetUserId(), id);
        var result = await mediator.Send(command, cancellationToken);

        if (result.IsSuccess)
        {
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogChecklistTemplateDeleted(id, HttpContext.GetUserId());
            return NoContent();
        }
        return result.ToErrorResult();
    }
}

internal static partial class ChecklistTemplatesControllerLogging
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "ChecklistTemplate created {TemplateId} by user {UserId}")]
    internal static partial void LogChecklistTemplateCreated(this ILogger logger, Guid templateId, Guid userId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "ChecklistTemplate deleted {TemplateId} by user {UserId}")]
    internal static partial void LogChecklistTemplateDeleted(this ILogger logger, Guid templateId, Guid userId);
}
