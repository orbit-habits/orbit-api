using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Orbit.Api.Extensions;
using Orbit.Domain.Entities;
using Orbit.Domain.Events;
using Orbit.Domain.Interfaces;

namespace Orbit.Api.Streaming;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class StopStreamOnSignOutAttribute : Attribute, IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var device = Guid.TryParse(http.User.FindFirst("orbit_session_id")?.Value, out var credentialId);
        if (!device && !Guid.TryParse(http.User.FindFirst("api_key_id")?.Value, out credentialId))
        {
            await next();
            return;
        }

        var bus = http.RequestServices.GetRequiredService<IAccountEventBus>();
        var userId = http.GetUserId();
        using var watch = bus.WatchSession(credentialId, out var closed);
        // WHY: A sign-out between authentication and registration already sent its signal. https://github.com/orbit-habits/orbit-tickets/issues/3178
        var active = device
            ? await http.RequestServices.GetRequiredService<IAuthSessionService>()
                .IsSessionActiveAsync(credentialId, userId, http.RequestAborted)
            : await http.RequestServices.GetRequiredService<IGenericRepository<ApiKey>>()
                .AnyAsync(ApiKey.Active(credentialId, userId, DateTime.UtcNow), http.RequestAborted);
        if (!active || closed.IsCancellationRequested)
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        using var registration = closed.Register(http.Abort);
        await next();
    }
}
