using Microsoft.AspNetCore.Mvc;
using Orbit.Api.Extensions;
using Orbit.Application.Chat.Queries;

namespace Orbit.Api.Controllers;

public partial class AdminController
{
    [HttpGet("failed-turns")]
    [ProducesResponseType<GetFailedTurnsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListFailedTurns([FromQuery] DateTimeOffset after, CancellationToken cancellationToken)
    {
        var result = await mediator.Send(new GetFailedTurnsQuery(after), cancellationToken);
        return result.ToPayGateAwareResult(value => Ok(value));
    }
}
