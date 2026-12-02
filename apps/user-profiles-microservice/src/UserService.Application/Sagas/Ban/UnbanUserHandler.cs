using Microsoft.Extensions.Logging;
using Rebus.Bus;
using Rebus.Handlers;
using UserService.Application.UserProfiles;
using UserService.Domain.ValueObjects;
using UserService.Messages.Bans;

namespace UserService.Application.Sagas.Ban;

/// <summary>
/// Compensation for a ban. Lifts the ban and asks the Channel Service to restore the memberships.
/// It is rejected while the ban saga for the user is still running. Calls ended in step 3
/// cannot be restored, so there is no matching command for the Streaming Service.
/// </summary>
public sealed class UnbanUserHandler : IHandleMessages<UnbanUserCommand>
{
    private readonly IUserProfileRepository _profiles;
    private readonly ISagaStateRepository _states;
    private readonly IBus _bus;
    private readonly ILogger<UnbanUserHandler> _logger;

    public UnbanUserHandler(
        IUserProfileRepository profiles,
        ISagaStateRepository states,
        IBus bus,
        ILogger<UnbanUserHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(logger);

        _profiles = profiles;
        _states = states;
        _bus = bus;
        _logger = logger;
    }

    public async Task Handle(UnbanUserCommand message)
    {
        var profile = _profiles.GetById(new UserId(message.UserId));
        if (profile is null)
        {
            _logger.LogWarning("Unban {SagaId} ignored: user {UserId} not found", message.SagaId, message.UserId);
            return;
        }

        if (!profile.IsBanned)
        {
            _logger.LogInformation("Unban {SagaId} ignored: user {UserId} is not banned", message.SagaId, message.UserId);
            return;
        }

        var banSaga = await _states.GetLatestByUserId(message.UserId);
        if (banSaga is { IsInProgress: true })
        {
            _logger.LogWarning(
                "Unban {SagaId} rejected: ban saga {BanSagaId} for user {UserId} is still running",
                message.SagaId, banSaga.SagaId, message.UserId);
            return;
        }

        profile.Unban();
        _profiles.Update(profile);

        await _bus.Publish(new UserUnbannedEvent { SagaId = message.SagaId, UserId = message.UserId });

        // The command carries the id of the ban saga it compensates, so the answer is recorded in that saga's state.
        await _bus.Send(new RestoreChannelMembershipCommand
        {
            SagaId = banSaga?.SagaId ?? message.SagaId,
            UserId = message.UserId
        });
    }
}
