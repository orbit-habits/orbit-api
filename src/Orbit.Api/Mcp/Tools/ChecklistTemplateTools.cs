using System.ComponentModel;
using System.Security.Claims;
using MediatR;
using ModelContextProtocol.Server;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.ChecklistTemplates.Queries;
using ModelContextProtocol.Protocol;
using System.Text.Json;

namespace Orbit.Api.Mcp.Tools;

[McpServerToolType]
public class ChecklistTemplateTools(IMediator mediator, McpExecutorBridge executorBridge)
{
    [McpServerTool(Name = "get_checklist_templates"), Description("Get the user's reusable checklist templates.")]
    public async Task<CallToolResult> GetChecklistTemplates(
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var userId = McpToolHelpers.GetUserId(user);
            var result = await mediator.Send(new GetChecklistTemplatesQuery(userId), cancellationToken);
            if (result.IsFailure)
                return McpToolHelpers.Error($"Error: {result.Error}");
            var templates = result.Value;
            if (templates.Count == 0)
                return McpToolHelpers.Text("No checklist templates.");
            var lines = templates.Select(t => $"- {t.Name} (id: {t.Id}) | {t.Items.Count} item(s): {string.Join(", ", t.Items)}");
            return McpToolHelpers.Text($"Checklist templates ({templates.Count}):\n{string.Join("\n", lines)}");
        }
        catch (ArgumentException ex)
        {
            return McpToolHelpers.Error(ex.Message);
        }
        catch (JsonException ex)
        {
            return McpToolHelpers.Error("Invalid JSON input: " + ex.Message);
        }
    }

    [McpServerTool(Name = "create_checklist_template"), Description("Create a reusable checklist template.")]
    public async Task<CallToolResult> CreateChecklistTemplate(
        ClaimsPrincipal user,
        [Description("Template name")] string? name = null,
        [Description("Comma-separated checklist item texts")] string? items = null,
        [Description("JSON array of at most 100 templates, each with name and items (array of texts), instead of name and items")] string? templatesJson = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (templatesJson is not null)
                return await ExecuteBulkAsync(user, "create_checklist_template", templatesJson, null, [name, items], cancellationToken);
            var itemList = items?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var result = await executorBridge.ExecuteAsync(user, "create_checklist_template", new { name, items = itemList }, confirmationToken: null, cancellationToken);
            return result.Succeeded ? McpToolHelpers.Text($"Created checklist template '{name}' (id: {result.TargetId})") : McpToolHelpers.Error(result.Message);
        }
        catch (ArgumentException ex)
        {
            return McpToolHelpers.Error(ex.Message);
        }
        catch (JsonException ex)
        {
            return McpToolHelpers.Error("Invalid JSON input: " + ex.Message);
        }
    }

    [McpServerTool(Name = "update_checklist_template"), Description("Update a checklist template's name, items, or both. Omitted fields stay unchanged." + McpConfirmation.ConditionalFlow)]
    public async Task<CallToolResult> UpdateChecklistTemplate(
        ClaimsPrincipal user,
        [Description("The template ID (GUID)")] string? templateId = null,
        [Description("Replacement template name")] string? name = null,
        [Description("Replacement checklist item texts")] string[]? items = null,
        [Description("Confirmation token if requested by the executor")] string? confirmationToken = null,
        [Description("JSON array of at most 100 templates, each with template_id and name, items or both, instead of the single arguments")] string? templatesJson = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (templatesJson is not null)
                return await ExecuteBulkAsync(user, "update_checklist_template", templatesJson, confirmationToken, [templateId, name, items], cancellationToken);
            if (templateId is not null)
                _ = McpInputParser.ParseGuid(templateId, "templateId");
            var result = await executorBridge.ExecuteAsync(user, "update_checklist_template", new { template_id = templateId, name, items }, confirmationToken, cancellationToken);
            return result.Succeeded ? McpToolHelpers.Text($"Updated checklist template {templateId}.") : McpToolHelpers.Error(result.Message);
        }
        catch (ArgumentException ex)
        {
            return McpToolHelpers.Error(ex.Message);
        }
        catch (JsonException ex)
        {
            return McpToolHelpers.Error("Invalid JSON input: " + ex.Message);
        }
    }

    [McpServerTool(Name = "delete_checklist_template", Destructive = true), Description("Delete a checklist template by ID." + McpConfirmation.RequiredFlow)]
    public async Task<CallToolResult> DeleteChecklistTemplate(
        ClaimsPrincipal user,
        [Description("The template ID (GUID)")] string? templateId = null,
        [Description("JSON array of at most 100 objects with template_id, instead of templateId")] string? templatesJson = null,
        [Description("Confirmation token returned by confirm_agent_operation_v2 through the Claude connector; manual API keys must use the Claude connector or make this change in the Orbit app. (required: deleting a template is destructive)")] string? confirmationToken = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (templatesJson is not null)
                return await ExecuteBulkAsync(user, "delete_checklist_template", templatesJson, confirmationToken, [templateId], cancellationToken);
            if (templateId is not null)
                _ = McpInputParser.ParseGuid(templateId, "templateId");
            var result = await executorBridge.ExecuteAsync(user, "delete_checklist_template", new { template_id = templateId }, confirmationToken, cancellationToken);
            return result.Succeeded ? McpToolHelpers.Text($"Deleted checklist template {templateId}.") : McpToolHelpers.Error(result.Message);
        }
        catch (ArgumentException ex)
        {
            return McpToolHelpers.Error(ex.Message);
        }
        catch (JsonException ex)
        {
            return McpToolHelpers.Error("Invalid JSON input: " + ex.Message);
        }
    }

    private async Task<CallToolResult> ExecuteBulkAsync(ClaimsPrincipal user, string operationId, string templatesJson,
        string? confirmationToken, object?[] singleArguments, CancellationToken cancellationToken)
    {
        if (singleArguments.Any(argument => argument is not null))
            return McpToolHelpers.Error("Send either templatesJson or the single arguments, not both.");
        var templates = McpToolHelpers.ParseJson(templatesJson, JsonValueKind.Array, "templatesJson");
        var result = await executorBridge.ExecuteAsync(user, operationId, new { templates }, confirmationToken, cancellationToken);
        return result.Succeeded
            ? McpToolHelpers.Text(JsonSerializer.Serialize(result.Payload))
            : McpToolHelpers.Error(result.Payload is BulkTemplateResult
                ? $"{result.Message} Results: {JsonSerializer.Serialize(result.Payload)}"
                : result.Message);
    }
}
