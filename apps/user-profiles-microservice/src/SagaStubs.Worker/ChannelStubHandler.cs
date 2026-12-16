using Rebus.Bus;
using Rebus.Handlers;
using UserService.Messages.Bans;

namespace SagaStubs.Worker;

/// <summary>
/// Simulates the Channel Service, which does not exist yet. Answers each command with a reply
/// to the sender, which is the ban saga in the User Service.
/// </summary>
public sealed class ChannelStubHandler :
    IHandleMessages<RemoveUserFromChannelsCommand>,
    IHandleMessages<RestoreChannelMembershipCommand>
{
    private readonly IBus _bus;
    private readonly FailureTracker _failures;
    private readonly ILogger<ChannelStubHandler> _logger;

    public ChannelStubHandler(IBus bus, FailureTracker failures, ILogger<ChannelStubHandler> logger)
    {
        _bus = bus;
        _failures = failures;
        _logger = logger;
    }

    public async Task Handle(RemoveUserFromChannelsCommand command)
    {
        if (_failures.ShouldDropReply(command.SagaId, "remove"))
        {
            _logger.LogWarning("Simulated lost reply for removing user {UserId} from channels (saga {SagaId}, attempt {Attempt})", command.UserId, command.SagaId, command.Attempt);
            return;
        }

        if (_failures.ShouldFail(command.SagaId, "remove"))
        {
            _logger.LogWarning("Simulated failure removing user {UserId} from channels (saga {SagaId}, attempt {Attempt})", command.UserId, command.SagaId, command.Attempt);
            await _bus.Reply(new ChannelRemovalFailedEvent
            {
                SagaId = command.SagaId,
                UserId = command.UserId,
                Attempt = command.Attempt,
                Reason = "Simulated channel service failure."
            });
            return;
        }

        _logger.LogInformation("Removed user {UserId} from all channels (saga {SagaId})", command.UserId, command.SagaId);
        await _bus.Reply(new UserRemovedFromChannelsEvent { SagaId = command.SagaId, UserId = command.UserId });
    }

    public async Task Handle(RestoreChannelMembershipCommand command)
    {
        if (_failures.ShouldFail(command.SagaId, "restore"))
        {
            _logger.LogWarning("Simulated failure restoring memberships for user {UserId} (saga {SagaId})", command.UserId, command.SagaId);
            await _bus.Reply(new ChannelMembershipRestoreFailedEvent
            {
                SagaId = command.SagaId,
                UserId = command.UserId,
                Reason = "Simulated channel service failure."
            });
            return;
        }

        _logger.LogInformation("Restored channel memberships for user {UserId} (saga {SagaId})", command.UserId, command.SagaId);
        await _bus.Reply(new ChannelMembershipRestoredEvent { SagaId = command.SagaId, UserId = command.UserId });
    }
}
