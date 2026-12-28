using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;

namespace Orbit.Api.Middleware;

internal sealed class LocalizedErrorResultFilter(IRequestLanguageResolver languageResolver) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: ErrorResponse body } objectResult)
        {
            var isPtBr = !RequiresEnglishCalendarDetection(body.ErrorCode)
                && await languageResolver.IsPortugueseAsync(
                    context.HttpContext, context.HttpContext.RequestAborted);

            var code = SpentCopyCode(body) ?? body.ErrorCode;
            var resolved = IsOrbitApp(context.HttpContext)
                ? ErrorCopy.TryResolveForInstalledApp(code, isPtBr, body.Args, out var message)
                : ErrorCopy.TryResolve(code, isPtBr, body.Args, out message);
            if (resolved)
                objectResult.Value = body with { Error = message };
        }

        if (context.Result is ObjectResult { Value: BulkMoveHabitParentResult moves } moveResult)
        {
            var isPtBr = await languageResolver.IsPortugueseAsync(
                context.HttpContext, context.HttpContext.RequestAborted);
            moveResult.Value = moves with
            {
                Results = moves.Results.Select(item =>
                    item.Error is not null && ErrorCopy.TryResolve(item.ErrorCode, isPtBr, item.ErrorArgs, out var message)
                        ? item with { Error = message }
                        : item).ToList()
            };
        }

        if (context.Result is ObjectResult { Value: BulkSkipResult skips } skipResult
            && skips.Results.Any(item => item.ErrorCode == DomainErrors.CannotSkipGeneralHabit.Code))
        {
            var isPtBr = await languageResolver.IsPortugueseAsync(
                context.HttpContext, context.HttpContext.RequestAborted);
            skipResult.Value = skips with
            {
                Results = skips.Results.Select(item =>
                    item.ErrorCode == DomainErrors.CannotSkipGeneralHabit.Code
                        && ErrorCopy.TryResolve(item.ErrorCode, isPtBr, [], out var message)
                        ? item with { Error = message }
                        : item).ToList()
            };
        }

        await next();
    }

    /// <summary>
    /// A code with 3 wrong tries keeps its code and its counted message, which the installed phone apps read,
    /// and names the dead code where no count follows.
    /// </summary>
    private static string? SpentCopyCode(ErrorResponse body) =>
        body.AttemptsLeft == 0 && (body.ErrorCode == ErrorCodes.CodeExpired
            || (body.ErrorCode == ErrorCodes.InvalidVerificationCode && body.Args.Count == 0))
            ? ErrorCodes.CodeAttemptsUsed
            : null;

    /// <summary>The web app and the phone apps send <c>X-App-Version</c>. An MCP client or a script does not, and shows the message as it comes.</summary>
    private static bool IsOrbitApp(HttpContext context) =>
        !string.IsNullOrWhiteSpace(context.Request.Headers[MinimumVersionMiddleware.AppVersionHeaderName].ToString());

    /// <summary>
    /// https://github.com/orbit-habits/orbit-ui-mobile/blob/b84bdc9e/packages/shared/src/utils/calendar-sync.ts
    /// classifies connection failures from English message substrings in both shipped clients.
    /// </summary>
    private static bool RequiresEnglishCalendarDetection(string? code) =>
        code is ErrorCodes.CalendarNotConnected or ErrorCodes.CalendarReconnectRequired;
}
