using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Rebus.Bus;
using UserService.Api.Contracts;
using UserService.Application.Sagas.Ban;
using UserService.Messages.Bans;

namespace UserService.Api.Controllers;

/// <summary>
/// Starts and inspects the ban saga. The endpoints only send commands to the service's own
/// queue; the saga itself runs in <see cref="BanSaga"/>.
/// </summary>
[ApiController]
[Route("api/user-profiles")]
[Authorize(Policy = AuthorizationPolicies.InternalService)]
public sealed class UserProfileBansController : ControllerBase
{
    private readonly IBus _bus;
    private readonly ISagaStateRepository _sagaStates;

    public UserProfileBansController(IBus bus, ISagaStateRepository sagaStates)
    {
        _bus = bus;
        _sagaStates = sagaStates;
    }

    [HttpPost("{id:guid}/ban")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Ban(
        Guid id, [FromBody] BanUserProfileRequest request, CancellationToken cancellationToken)
    {
        if (!TryGetModeratorId(out var moderatorId))
        {
            return Problem(detail: "Token has no valid sub claim.", statusCode: StatusCodes.Status400BadRequest);
        }

        var command = new BanUserCommand { UserId = id, ModeratorId = moderatorId, Reason = request.Reason };

        await _bus.SendLocal(command);

        return AcceptedAtAction(nameof(GetSaga), new { sagaId = command.SagaId }, new { sagaId = command.SagaId });
    }

    [HttpPost("{id:guid}/unban")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Unban(Guid id, CancellationToken cancellationToken)
    {
        if (!TryGetModeratorId(out var moderatorId))
        {
            return Problem(detail: "Token has no valid sub claim.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (await _sagaStates.GetLatestByUserId(id) is { IsInProgress: true })
        {
            return Problem(
                detail: "A ban saga for this user is still running.",
                statusCode: StatusCodes.Status409Conflict);
        }

        var command = new UnbanUserCommand { UserId = id, ModeratorId = moderatorId };

        await _bus.SendLocal(command);

        return Accepted(new { sagaId = command.SagaId });
    }

    [HttpGet("sagas/{sagaId:guid}")]
    [ProducesResponseType(typeof(BanSagaState), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSaga(Guid sagaId)
    {
        var state = await _sagaStates.GetById(sagaId);

        return state is null ? NotFound() : Ok(state);
    }

    private bool TryGetModeratorId(out Guid moderatorId) =>
        Guid.TryParse(User.FindFirst("sub")?.Value, out moderatorId);
}
