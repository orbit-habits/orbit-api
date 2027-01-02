using Orbit.Domain.Entities;
using Orbit.Domain.Events;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Services;

namespace Orbit.Api.Authentication;

/// <summary>The credential that authenticated the request and the cache epoch before validation began.</summary>
internal sealed record RequestCredential(Guid Id, Guid UserId, bool IsSession, AuthValidationCache? Cache, long Epoch)
{
    public bool NeedsRecheck => Cache?.Epoch != Epoch;

    public Task<bool> IsActiveAsync(HttpContext http) => IsSession
        ? http.RequestServices.GetRequiredService<IAuthSessionService>()
            .IsSessionActiveAsync(Id, UserId, http.RequestAborted)
        : http.RequestServices.GetRequiredService<IGenericRepository<ApiKey>>()
            .AnyAsync(ApiKey.Active(Id, UserId, DateTime.UtcNow), http.RequestAborted);

    public static async Task RunStreamAsync(HttpContext http, Func<Task> next)
    {
        var credential = http.Features.Get<RequestCredential>();
        if (credential is null)
        {
            await next();
            return;
        }

        var bus = http.RequestServices.GetRequiredService<IAccountEventBus>();
        using var watch = bus.WatchSession(credential.Id, out var closed);
        // WHY: A sign-out between authentication and registration already sent its signal. https://github.com/orbit-habits/orbit-tickets/issues/3178
        if ((credential.NeedsRecheck && !await credential.IsActiveAsync(http)) || closed.IsCancellationRequested)
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var registration = closed.Register(http.Abort);
        await next();
    }
}
