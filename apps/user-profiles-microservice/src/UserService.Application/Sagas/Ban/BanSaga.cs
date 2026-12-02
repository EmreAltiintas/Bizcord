using Microsoft.Extensions.Logging;
using Rebus.Bus;
using Rebus.Handlers;
using Rebus.Sagas;
using UserService.Application.UserProfiles;
using UserService.Domain.ValueObjects;
using UserService.Messages.Bans;

namespace UserService.Application.Sagas.Ban;

/// <summary>
/// The ban saga as a Rebus saga. Rebus stores <see cref="BanSagaData"/> between messages and
/// correlates every message to it on <c>SagaId</c>. The other services only answer commands.
/// </summary>
/// <remarks>
/// Step 1 bans the user and is never rolled back. Steps 2 (channels) and 3 (calls) are retried
/// up to three times with backoff, using Rebus deferred messages. If a step gives up,
/// <see cref="BanSagaState.NeedsOperator"/> is set and the saga moves on. Compensation (restoring
/// channel memberships) is started by a moderator unban, see <see cref="UnbanUserHandler"/>.
/// Delivery is at-least-once, so a message for a step that is already decided is ignored, and so is
/// a failure event for an old attempt. After every change the state is copied to
/// <see cref="ISagaStateRepository"/>, which serves the status endpoint and the unban guard.
/// </remarks>
public sealed class BanSaga : Saga<BanSagaData>,
    IAmInitiatedBy<BanUserCommand>,
    IHandleMessages<UserRemovedFromChannelsEvent>,
    IHandleMessages<ChannelRemovalFailedEvent>,
    IHandleMessages<UserStreamsTerminatedEvent>,
    IHandleMessages<StreamTerminationFailedEvent>
{
    public const int MaxStepAttempts = 3;
    private static readonly TimeSpan BackoffBaseDelay = TimeSpan.FromSeconds(1);

    private readonly IUserProfileRepository _profiles;
    private readonly ISagaStateRepository _states;
    private readonly IBus _bus;
    private readonly ILogger<BanSaga> _logger;

    public BanSaga(
        IUserProfileRepository profiles,
        ISagaStateRepository states,
        IBus bus,
        ILogger<BanSaga> logger)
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

    protected override void CorrelateMessages(ICorrelationConfig<BanSagaData> config)
    {
        config.Correlate<BanUserCommand>(m => m.SagaId, d => d.SagaId);
        config.Correlate<UserRemovedFromChannelsEvent>(m => m.SagaId, d => d.SagaId);
        config.Correlate<ChannelRemovalFailedEvent>(m => m.SagaId, d => d.SagaId);
        config.Correlate<UserStreamsTerminatedEvent>(m => m.SagaId, d => d.SagaId);
        config.Correlate<StreamTerminationFailedEvent>(m => m.SagaId, d => d.SagaId);
    }

    public async Task Handle(BanUserCommand message)
    {
        if (!IsNew)
        {
            _logger.LogInformation("Ban saga {SagaId} already running, ignoring duplicate command", message.SagaId);
            return;
        }

        if (await _states.GetById(message.SagaId) is not null)
        {
            _logger.LogInformation("Ban saga {SagaId} already finished, ignoring duplicate command", message.SagaId);
            MarkAsComplete();
            return;
        }

        Data.SagaId = message.SagaId;
        Data.State = new BanSagaState
        {
            SagaId = message.SagaId,
            UserId = message.UserId,
            ModeratorId = message.ModeratorId,
            Reason = message.Reason,
            StartedAt = DateTimeOffset.UtcNow
        };
        var state = Data.State;

        var profile = _profiles.GetById(new UserId(message.UserId));
        if (profile is null)
        {
            await Fail("User profile not found.");
            return;
        }

        if (string.IsNullOrWhiteSpace(message.Reason))
        {
            await Fail("A ban reason is required.");
            return;
        }

        if (profile.IsBanned)
        {
            await Fail("User is already banned.");
            return;
        }

        profile.Ban(message.Reason);
        _profiles.Update(profile);

        state.UserBanned = true;
        state.ChannelAttempts = 1;
        await Save();

        await _bus.Publish(new UserBannedEvent { SagaId = state.SagaId, UserId = state.UserId });
        await _bus.Send(new RemoveUserFromChannelsCommand
        {
            SagaId = state.SagaId,
            UserId = state.UserId,
            Attempt = state.ChannelAttempts
        });
    }

    public async Task Handle(UserRemovedFromChannelsEvent message)
    {
        var state = Data.State;
        if (state.IsFailed || ChannelStepDecided(state))
        {
            return;
        }

        state.ChannelsRemoved = true;
        await StartStreamStep();
    }

    public async Task Handle(ChannelRemovalFailedEvent message)
    {
        var state = Data.State;
        if (state.IsFailed || ChannelStepDecided(state)
            || IsStaleAttempt(message.Attempt, state.ChannelAttempts, nameof(ChannelRemovalFailedEvent)))
        {
            return;
        }

        if (state.ChannelAttempts < MaxStepAttempts)
        {
            var wait = BackoffFor(state.ChannelAttempts);
            _logger.LogWarning(
                "Channel removal failed for saga {SagaId} (attempt {Attempt} of {Max}, reason: {Reason}). Retrying in {Delay}",
                state.SagaId, state.ChannelAttempts, MaxStepAttempts, message.Reason, wait);

            state.ChannelAttempts++;
            await Save();
            await _bus.Defer(wait, new RemoveUserFromChannelsCommand
            {
                SagaId = state.SagaId,
                UserId = state.UserId,
                Attempt = state.ChannelAttempts
            });
            return;
        }

        _logger.LogError(
            "Giving up on channel removal for saga {SagaId} after {Attempts} attempts (reason: {Reason}). Operator action needed",
            state.SagaId, state.ChannelAttempts, message.Reason);

        state.ChannelsGaveUp = true;
        state.NeedsOperator = true;
        await StartStreamStep();
    }

    public async Task Handle(UserStreamsTerminatedEvent message)
    {
        var state = Data.State;
        if (state.IsFailed || StreamStepDecided(state))
        {
            return;
        }

        state.StreamsTerminated = true;
        await Complete();
    }

    public async Task Handle(StreamTerminationFailedEvent message)
    {
        var state = Data.State;
        if (state.IsFailed || StreamStepDecided(state)
            || IsStaleAttempt(message.Attempt, state.StreamAttempts, nameof(StreamTerminationFailedEvent)))
        {
            return;
        }

        if (state.StreamAttempts < MaxStepAttempts)
        {
            var wait = BackoffFor(state.StreamAttempts);
            _logger.LogWarning(
                "Stream termination failed for saga {SagaId} (attempt {Attempt} of {Max}, reason: {Reason}). Retrying in {Delay}",
                state.SagaId, state.StreamAttempts, MaxStepAttempts, message.Reason, wait);

            state.StreamAttempts++;
            await Save();
            await _bus.Defer(wait, new TerminateUserStreamsCommand
            {
                SagaId = state.SagaId,
                UserId = state.UserId,
                Attempt = state.StreamAttempts
            });
            return;
        }

        _logger.LogError(
            "Giving up on stream termination for saga {SagaId} after {Attempts} attempts (reason: {Reason}). The ban stands but calls may still be running. Operator action needed",
            state.SagaId, state.StreamAttempts, message.Reason);

        state.StreamsGaveUp = true;
        state.NeedsOperator = true;
        await Complete();
    }

    private static bool ChannelStepDecided(BanSagaState state) => state.ChannelsRemoved || state.ChannelsGaveUp;

    private static bool StreamStepDecided(BanSagaState state) => state.StreamsTerminated || state.StreamsGaveUp;

    private static TimeSpan BackoffFor(int failedAttempts) =>
        BackoffBaseDelay * Math.Pow(2, failedAttempts - 1);

    private Task Save() => _states.Save(Data.State.Snapshot());

    private async Task StartStreamStep()
    {
        var state = Data.State;
        state.StreamAttempts = 1;
        await Save();
        await _bus.Send(new TerminateUserStreamsCommand
        {
            SagaId = state.SagaId,
            UserId = state.UserId,
            Attempt = state.StreamAttempts
        });
    }

    private bool IsStaleAttempt(int received, int current, string messageName)
    {
        if (received == current)
        {
            return false;
        }

        _logger.LogInformation(
            "{MessageType} for attempt {Received} ignored, saga {SagaId} is at attempt {Current}",
            messageName, received, Data.SagaId, current);
        return true;
    }

    private async Task Complete()
    {
        var state = Data.State;
        state.IsCompleted = true;
        state.CompletedAt = DateTimeOffset.UtcNow;
        await Save();

        if (state.NeedsOperator)
        {
            _logger.LogWarning("Ban saga {SagaId} completed, but an operator must follow up", state.SagaId);
        }
        else
        {
            _logger.LogInformation("Ban saga {SagaId} completed", state.SagaId);
        }

        MarkAsComplete();
    }

    private async Task Fail(string reason)
    {
        var state = Data.State;
        _logger.LogWarning("Ban saga {SagaId} failed for user {UserId}: {Reason}", state.SagaId, state.UserId, reason);

        state.IsFailed = true;
        state.CompletedAt = DateTimeOffset.UtcNow;
        await Save();

        await _bus.Publish(new UserBanFailedEvent { SagaId = state.SagaId, UserId = state.UserId, Reason = reason });
        MarkAsComplete();
    }
}
