using Microsoft.AspNetCore.Mvc.Filters;
using Orbit.Api.Authentication;

namespace Orbit.Api.Streaming;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class StopStreamOnSignOutAttribute : Attribute, IAsyncResourceFilter
{
    public Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next) =>
        RequestCredential.RunStreamAsync(context.HttpContext, () => next());
}
