using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Orbit.Api.Authentication;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class EndsOwnSessionAttribute : Attribute;

/// <summary>
/// Authentication precedes reading the request body. A caller can still be uploading it when another
/// device signs out, or a query can be waiting for the database. Check writes after model binding.
/// Check results against shared storage because a replacement host can revoke access during a query.
/// </summary>
internal sealed class PendingRequestAccessFilter : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        var credential = http.Features.Get<RequestCredential>();
        var endpoint = http.GetEndpoint();
        if (credential is null || endpoint?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next();
            return;
        }

        if ((!HttpMethods.IsGet(http.Request.Method) || credential.NeedsRecheck)
            && !await credential.IsActiveAsync(http.RequestServices, http.RequestAborted))
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        var executed = await next();
        if (!http.Response.HasStarted && executed.Exception is null
            && endpoint?.Metadata.GetMetadata<EndsOwnSessionAttribute>() is null
            && !await credential.IsActiveAsync(http.RequestServices, http.RequestAborted))
            executed.Result = new UnauthorizedResult();
    }
}
