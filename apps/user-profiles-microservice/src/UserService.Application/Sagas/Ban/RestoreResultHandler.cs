using Microsoft.Extensions.Logging;
using Rebus.Handlers;
using UserService.Messages.Bans;

namespace UserService.Application.Sagas.Ban;

/// <summary>
/// Records the Channel Service's answer to a restore request. The ban saga has already ended by
/// then, so the answer is written to the read model instead of to saga data.
/// </summary>
public sealed class RestoreResultHandler :
    IHandleMessages<ChannelMembershipRestoredEvent>,
    IHandleMessages<ChannelMembershipRestoreFailedEvent>
{
    private readonly ISagaStateRepository _states;
    private readonly ILogger<RestoreResultHandler> _logger;

    public RestoreResultHandler(ISagaStateRepository states, ILogger<RestoreResultHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(logger);

        _states = states;
        _logger = logger;
    }

    public async Task Handle(ChannelMembershipRestoredEvent message)
    {
        var state = await _states.GetById(message.SagaId);
        if (state is null)
        {
            _logger.LogWarning(
                "Channel memberships restored for user {UserId}, but saga {SagaId} is unknown",
                message.UserId, message.SagaId);
            return;
        }

        if (state.MembershipRestored || state.MembershipRestoreFailed)
        {
            return;
        }

        state.MembershipRestored = true;
        await _states.Save(state);

        _logger.LogInformation(
            "Channel memberships restored for user {UserId} (saga {SagaId})", message.UserId, message.SagaId);
    }

    public async Task Handle(ChannelMembershipRestoreFailedEvent message)
    {
        var state = await _states.GetById(message.SagaId);
        if (state is null)
        {
            _logger.LogError(
                "Restoring channel memberships failed for user {UserId} (reason: {Reason}), and saga {SagaId} is unknown. Operator action needed",
                message.UserId, message.Reason, message.SagaId);
            return;
        }

        if (state.MembershipRestored || state.MembershipRestoreFailed)
        {
            return;
        }

        state.MembershipRestoreFailed = true;
        state.NeedsOperator = true;
        await _states.Save(state);

        _logger.LogError(
            "Restoring channel memberships failed for user {UserId} (saga {SagaId}, reason: {Reason}). Operator action needed",
            message.UserId, message.SagaId, message.Reason);
    }
}
