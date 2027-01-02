using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Orbit.Api.Extensions;
using Orbit.Domain.Events;
using Orbit.Domain.Interfaces;

namespace Orbit.Api.Streaming;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class StopStreamOnSignOutAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!Guid.TryParse(http.User.FindFirst("orbit_session_id")?.Value, out var sessionId))
        {
            await next();
            return;
        }

        var bus = http.RequestServices.GetRequiredService<IAccountEventBus>();
        var sessions = http.RequestServices.GetRequiredService<IAuthSessionService>();
        using var watch = bus.WatchSession(sessionId, out var closed);
        // WHY: A sign-out between authentication and registration already sent its signal. https://github.com/orbit-habits/orbit-tickets/issues/3178
        if (!await sessions.IsSessionActiveAsync(sessionId, http.GetUserId(), http.RequestAborted) || closed.IsCancellationRequested)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        using var registration = closed.Register(http.Abort);
        await next();
    }
}
