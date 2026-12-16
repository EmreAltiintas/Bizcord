using Rebus.Bus;
using Rebus.Handlers;
using UserService.Messages.Bans;

namespace SagaStubs.Worker;

/// <summary>
/// Simulates the Streaming/VOIP Service, which does not exist yet. Answers with a reply to the
/// sender, which is the ban saga in the User Service.
/// </summary>
public sealed class StreamingStubHandler : IHandleMessages<TerminateUserStreamsCommand>
{
    private readonly IBus _bus;
    private readonly FailureTracker _failures;
    private readonly ILogger<StreamingStubHandler> _logger;

    public StreamingStubHandler(IBus bus, FailureTracker failures, ILogger<StreamingStubHandler> logger)
    {
        _bus = bus;
        _failures = failures;
        _logger = logger;
    }

    public async Task Handle(TerminateUserStreamsCommand command)
    {
        if (_failures.ShouldDropReply(command.SagaId, "terminate"))
        {
            _logger.LogWarning("Simulated lost reply for ending streams for user {UserId} (saga {SagaId}, attempt {Attempt})", command.UserId, command.SagaId, command.Attempt);
            return;
        }

        if (_failures.ShouldFail(command.SagaId, "terminate"))
        {
            _logger.LogWarning("Simulated failure ending streams for user {UserId} (saga {SagaId}, attempt {Attempt})", command.UserId, command.SagaId, command.Attempt);
            await _bus.Reply(new StreamTerminationFailedEvent
            {
                SagaId = command.SagaId,
                UserId = command.UserId,
                Attempt = command.Attempt,
                Reason = "Simulated streaming service failure."
            });
            return;
        }

        _logger.LogInformation("Ended active streams for user {UserId} (saga {SagaId})", command.UserId, command.SagaId);
        await _bus.Reply(new UserStreamsTerminatedEvent { SagaId = command.SagaId, UserId = command.UserId });
    }
}
