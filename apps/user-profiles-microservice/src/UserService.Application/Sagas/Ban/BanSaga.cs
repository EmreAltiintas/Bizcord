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
/// Each step command also defers a <see cref="StepTimeout"/> to the saga itself. If the step is still
/// undecided when it arrives, the attempt counts as failed, so a service that never answers cannot keep
/// the saga in progress forever.
/// Delivery is at-least-once, so a message for a step that is already decided is ignored, and so is
/// a failure event or timeout for an old attempt. After every change the state is copied to
/// <see cref="ISagaStateRepository"/>, which serves the status endpoint and the unban guard.
/// </remarks>
public sealed class BanSaga : Saga<BanSagaData>,
    IAmInitiatedBy<BanUserCommand>,
    IHandleMessages<UserRemovedFromChannelsEvent>,
    IHandleMessages<ChannelRemovalFailedEvent>,
    IHandleMessages<UserStreamsTerminatedEvent>,
    IHandleMessages<StreamTerminationFailedEvent>,
    IHandleMessages<StepTimeout>
{
    public const int MaxStepAttempts = 3;
    private static readonly TimeSpan BackoffBaseDelay = TimeSpan.FromSeconds(1);

    private readonly IUserProfileRepository _profiles;
    private readonly ISagaStateRepository _states;
    private readonly IBus _bus;
    private readonly ILogger<BanSaga> _logger;
    private readonly TimeSpan _stepTimeout;

    public BanSaga(
        IUserProfileRepository profiles,
        ISagaStateRepository states,
        IBus bus,
        ILogger<BanSaga> logger,
        BanSagaOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(logger);

        _profiles = profiles;
        _states = states;
        _bus = bus;
        _logger = logger;
        _stepTimeout = (options ?? new BanSagaOptions()).StepTimeout;
    }

    protected override void CorrelateMessages(ICorrelationConfig<BanSagaData> config)
    {
        config.Correlate<BanUserCommand>(m => m.SagaId, d => d.SagaId);
        config.Correlate<UserRemovedFromChannelsEvent>(m => m.SagaId, d => d.SagaId);
        config.Correlate<ChannelRemovalFailedEvent>(m => m.SagaId, d => d.SagaId);
        config.Correlate<UserStreamsTerminatedEvent>(m => m.SagaId, d => d.SagaId);
        config.Correlate<StreamTerminationFailedEvent>(m => m.SagaId, d => d.SagaId);
        config.Correlate<StepTimeout>(m => m.SagaId, d => d.SagaId);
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
        await SendChannelCommand(TimeSpan.Zero);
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

        await ChannelAttemptFailed(message.Reason);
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

        await StreamAttemptFailed(message.Reason);
    }

    public async Task Handle(StepTimeout message)
    {
        var state = Data.State;
        if (state.IsCompleted || state.IsFailed)
        {
            return;
        }

        var reason = $"No answer within {_stepTimeout}";
        if (message.Step == BanSagaStep.Channels)
        {
            if (ChannelStepDecided(state)
                || IsStaleAttempt(message.Attempt, state.ChannelAttempts, nameof(StepTimeout)))
            {
                return;
            }

            await ChannelAttemptFailed(reason);
        }
        else
        {
            if (StreamStepDecided(state)
                || IsStaleAttempt(message.Attempt, state.StreamAttempts, nameof(StepTimeout)))
            {
                return;
            }

            await StreamAttemptFailed(reason);
        }
    }

    /// <summary>Retries the channel step with backoff, or gives up after the last attempt and moves on to streams.</summary>
    private async Task ChannelAttemptFailed(string reason)
    {
        var state = Data.State;
        if (state.ChannelAttempts < MaxStepAttempts)
        {
            var wait = BackoffFor(state.ChannelAttempts);
            _logger.LogWarning(
                "Channel removal failed for saga {SagaId} (attempt {Attempt} of {Max}, reason: {Reason}). Retrying in {Delay}",
                state.SagaId, state.ChannelAttempts, MaxStepAttempts, reason, wait);

            state.ChannelAttempts++;
            await Save();
            await SendChannelCommand(wait);
            return;
        }

        _logger.LogError(
            "Giving up on channel removal for saga {SagaId} after {Attempts} attempts (reason: {Reason}). Operator action needed",
            state.SagaId, state.ChannelAttempts, reason);

        state.ChannelsGaveUp = true;
        state.NeedsOperator = true;
        await StartStreamStep();
    }

    /// <summary>Retries the stream step with backoff, or gives up after the last attempt and completes the saga.</summary>
    private async Task StreamAttemptFailed(string reason)
    {
        var state = Data.State;
        if (state.StreamAttempts < MaxStepAttempts)
        {
            var wait = BackoffFor(state.StreamAttempts);
            _logger.LogWarning(
                "Stream termination failed for saga {SagaId} (attempt {Attempt} of {Max}, reason: {Reason}). Retrying in {Delay}",
                state.SagaId, state.StreamAttempts, MaxStepAttempts, reason, wait);

            state.StreamAttempts++;
            await Save();
            await SendStreamCommand(wait);
            return;
        }

        _logger.LogError(
            "Giving up on stream termination for saga {SagaId} after {Attempts} attempts (reason: {Reason}). The ban stands but calls may still be running. Operator action needed",
            state.SagaId, state.StreamAttempts, reason);

        state.StreamsGaveUp = true;
        state.NeedsOperator = true;
        await Complete();
    }

    /// <summary>
    /// Sends the channel command for the current attempt, now or after <paramref name="delay"/>, and defers
    /// its timeout. The timer starts when the command is sent, so the timeout waits for the delay plus the step timeout.
    /// </summary>
    private async Task SendChannelCommand(TimeSpan delay)
    {
        var state = Data.State;
        var command = new RemoveUserFromChannelsCommand
        {
            SagaId = state.SagaId,
            UserId = state.UserId,
            Attempt = state.ChannelAttempts
        };

        if (delay == TimeSpan.Zero)
        {
            await _bus.Send(command);
        }
        else
        {
            await _bus.Defer(delay, command);
        }

        await ScheduleTimeout(BanSagaStep.Channels, state.ChannelAttempts, delay);
    }

    /// <summary>Same as <see cref="SendChannelCommand"/>, for the stream step.</summary>
    private async Task SendStreamCommand(TimeSpan delay)
    {
        var state = Data.State;
        var command = new TerminateUserStreamsCommand
        {
            SagaId = state.SagaId,
            UserId = state.UserId,
            Attempt = state.StreamAttempts
        };

        if (delay == TimeSpan.Zero)
        {
            await _bus.Send(command);
        }
        else
        {
            await _bus.Defer(delay, command);
        }

        await ScheduleTimeout(BanSagaStep.Streams, state.StreamAttempts, delay);
    }

    /// <summary>DeferLocal sends the timeout back to this service's own queue, where it is correlated to the saga.</summary>
    private Task ScheduleTimeout(BanSagaStep step, int attempt, TimeSpan sendDelay) =>
        _bus.DeferLocal(sendDelay + _stepTimeout, new StepTimeout
        {
            SagaId = Data.SagaId,
            Step = step,
            Attempt = attempt
        });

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
        await SendStreamCommand(TimeSpan.Zero);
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
