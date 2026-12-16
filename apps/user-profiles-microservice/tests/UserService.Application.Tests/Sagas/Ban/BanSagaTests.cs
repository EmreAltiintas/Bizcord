using Microsoft.Extensions.Logging.Abstractions;
using Rebus.TestHelpers;
using Rebus.TestHelpers.Events;
using UserService.Application.Sagas.Ban;
using UserService.Application.UserProfiles;
using UserService.Domain.Entities;
using UserService.Domain.ValueObjects;
using UserService.Messages.Bans;

namespace UserService.Application.Tests.Sagas.Ban;

public class BanSagaTests
{
    private sealed class Fixture
    {
        public InMemoryUserProfileRepository Profiles { get; } = new();
        public InMemorySagaStateRepository States { get; } = new();
        public FakeBus Bus { get; } = new();
        public UserProfile Profile { get; } = UserProfile.Create(UserId.New(), DisplayName.Create("Emre"));
        public SagaFixture<BanSaga> Saga { get; }

        public Fixture()
        {
            Profiles.Add(Profile);
            Saga = SagaFixture.For(() => new BanSaga(Profiles, States, Bus, NullLogger<BanSaga>.Instance));
        }

        public Guid ProfileId => Profile.Id.Value;

        public IEnumerable<T> Sent<T>() =>
            Bus.Events.OfType<MessageSent<T>>().Select(e => e.CommandMessage);

        public IEnumerable<T> Published<T>() =>
            Bus.Events.OfType<MessagePublished<T>>().Select(e => e.EventMessage);

        public IEnumerable<(TimeSpan Delay, T Message)> Deferred<T>() =>
            Bus.Events.OfType<MessageDeferred<T>>().Select(e => (e.Delay, e.CommandMessage));

        public IEnumerable<(TimeSpan Delay, T Message)> DeferredToSelf<T>() =>
            Bus.Events.OfType<MessageDeferredToSelf<T>>().Select(e => (e.Delay, e.CommandMessage));

        public Task StepTimedOut(Guid sagaId, BanSagaStep step, int attempt)
        {
            Saga.Deliver(new StepTimeout { SagaId = sagaId, Step = step, Attempt = attempt });
            return Task.CompletedTask;
        }

        public async Task<Guid> StartBan(string reason = "spam", Guid? userId = null)
        {
            var command = new BanUserCommand { UserId = userId ?? ProfileId, ModeratorId = Guid.NewGuid(), Reason = reason };
            Saga.Deliver(command);
            return command.SagaId;
        }

        public Task ChannelsRemoved(Guid sagaId)
        {
            Saga.Deliver(new UserRemovedFromChannelsEvent { SagaId = sagaId, UserId = ProfileId });
            return Task.CompletedTask;
        }

        public Task ChannelRemovalFailed(Guid sagaId, int attempt)
        {
            Saga.Deliver(new ChannelRemovalFailedEvent { SagaId = sagaId, UserId = ProfileId, Attempt = attempt, Reason = "boom" });
            return Task.CompletedTask;
        }

        public Task StreamsTerminated(Guid sagaId)
        {
            Saga.Deliver(new UserStreamsTerminatedEvent { SagaId = sagaId, UserId = ProfileId });
            return Task.CompletedTask;
        }

        public Task StreamTerminationFailed(Guid sagaId, int attempt)
        {
            Saga.Deliver(new StreamTerminationFailedEvent { SagaId = sagaId, UserId = ProfileId, Attempt = attempt, Reason = "boom" });
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Ban_marks_the_user_banned_and_starts_the_channel_step()
    {
        var f = new Fixture();

        var sagaId = await f.StartBan();

        Assert.True(f.Profiles.GetById(f.Profile.Id)!.IsBanned);
        Assert.Single(f.Published<UserBannedEvent>(), e => e.SagaId == sagaId);
        var command = Assert.Single(f.Sent<RemoveUserFromChannelsCommand>());
        Assert.Equal(1, command.Attempt);
        Assert.Single(f.Saga.Data);
        Assert.True((await f.States.GetById(sagaId))!.IsInProgress);
    }

    [Fact]
    public async Task Happy_path_completes_the_saga_and_removes_the_saga_data()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();

        await f.ChannelsRemoved(sagaId);
        Assert.Equal(1, Assert.Single(f.Sent<TerminateUserStreamsCommand>()).Attempt);

        await f.StreamsTerminated(sagaId);

        var state = (await f.States.GetById(sagaId))!;
        Assert.True(state.IsCompleted);
        Assert.False(state.NeedsOperator);
        Assert.Empty(f.Saga.Data);
    }

    [Theory]
    [InlineData("spam", false, "User profile not found.")]
    [InlineData("", true, "A ban reason is required.")]
    public async Task Ban_fails_and_publishes_a_failure_event(string reason, bool profileExists, string expectedReason)
    {
        var f = new Fixture();
        var userId = profileExists ? f.ProfileId : Guid.NewGuid();

        var sagaId = await f.StartBan(reason, userId);

        var failed = Assert.Single(f.Published<UserBanFailedEvent>());
        Assert.Equal(expectedReason, failed.Reason);
        Assert.True((await f.States.GetById(sagaId))!.IsFailed);
        Assert.False(f.Profiles.GetById(f.Profile.Id)!.IsBanned);
        Assert.Empty(f.Sent<RemoveUserFromChannelsCommand>());
        Assert.Empty(f.Saga.Data);
    }

    [Fact]
    public async Task Ban_of_an_already_banned_user_fails()
    {
        var f = new Fixture();
        await f.StartBan();

        var second = await f.StartBan();

        Assert.True((await f.States.GetById(second))!.IsFailed);
        Assert.Contains(f.Published<UserBanFailedEvent>(), e => e.Reason == "User is already banned.");
    }

    [Fact]
    public async Task Duplicate_ban_command_is_ignored()
    {
        var f = new Fixture();
        var command = new BanUserCommand { UserId = f.ProfileId, ModeratorId = Guid.NewGuid(), Reason = "spam" };

        f.Saga.Deliver(command);
        f.Saga.Deliver(command);

        Assert.Single(f.Sent<RemoveUserFromChannelsCommand>());
        Assert.Single(f.Saga.Data);
    }

    [Fact]
    public async Task Channel_failure_is_retried_with_backoff_and_a_higher_attempt()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();

        await f.ChannelRemovalFailed(sagaId, attempt: 1);
        await f.ChannelRemovalFailed(sagaId, attempt: 2);

        var retries = f.Deferred<RemoveUserFromChannelsCommand>().ToList();
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }, retries.Select(r => r.Delay));
        Assert.Equal(new[] { 2, 3 }, retries.Select(r => r.Message.Attempt));
    }

    [Fact]
    public async Task Channel_failure_after_max_attempts_gives_up_and_moves_on_to_streams()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();

        await f.ChannelRemovalFailed(sagaId, 1);
        await f.ChannelRemovalFailed(sagaId, 2);
        await f.ChannelRemovalFailed(sagaId, 3);

        Assert.Equal(2, f.Deferred<RemoveUserFromChannelsCommand>().Count());
        Assert.Single(f.Sent<TerminateUserStreamsCommand>());

        await f.StreamsTerminated(sagaId);

        var state = (await f.States.GetById(sagaId))!;
        Assert.True(state.IsCompleted);
        Assert.True(state.ChannelsGaveUp);
        Assert.True(state.NeedsOperator);
        Assert.True(f.Profiles.GetById(f.Profile.Id)!.IsBanned);
    }

    [Fact]
    public async Task Stream_failure_after_max_attempts_completes_the_saga_for_an_operator()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();
        await f.ChannelsRemoved(sagaId);

        await f.StreamTerminationFailed(sagaId, 1);
        await f.StreamTerminationFailed(sagaId, 2);
        await f.StreamTerminationFailed(sagaId, 3);

        Assert.Equal(2, f.Deferred<TerminateUserStreamsCommand>().Count());
        var state = (await f.States.GetById(sagaId))!;
        Assert.True(state.IsCompleted);
        Assert.True(state.StreamsGaveUp);
        Assert.True(state.NeedsOperator);
        Assert.Empty(f.Saga.Data);
    }

    [Fact]
    public async Task Failure_event_for_an_old_attempt_is_ignored()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();
        await f.ChannelRemovalFailed(sagaId, 1);

        await f.ChannelRemovalFailed(sagaId, 1);

        Assert.Single(f.Deferred<RemoveUserFromChannelsCommand>());
    }

    [Fact]
    public async Task Duplicate_success_event_does_not_start_the_stream_step_twice()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();

        await f.ChannelsRemoved(sagaId);
        await f.ChannelsRemoved(sagaId);

        Assert.Single(f.Sent<TerminateUserStreamsCommand>());
    }

    [Fact]
    public async Task Every_step_command_schedules_a_timeout_and_a_retry_starts_it_after_the_backoff()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();

        await f.ChannelRemovalFailed(sagaId, attempt: 1);
        await f.ChannelsRemoved(sagaId);

        var timeouts = f.DeferredToSelf<StepTimeout>().ToList();
        Assert.Equal(
            new[] { (BanSagaStep.Channels, 1), (BanSagaStep.Channels, 2), (BanSagaStep.Streams, 1) },
            timeouts.Select(t => (t.Message.Step, t.Message.Attempt)));
        Assert.All(timeouts, t => Assert.Equal(sagaId, t.Message.SagaId));
        Assert.Equal(timeouts[0].Delay + TimeSpan.FromSeconds(1), timeouts[1].Delay);
        Assert.Equal(timeouts[0].Delay, timeouts[2].Delay);
    }

    [Fact]
    public async Task Channel_timeout_without_an_answer_is_retried_with_attempt_2()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();

        await f.StepTimedOut(sagaId, BanSagaStep.Channels, attempt: 1);

        var retry = Assert.Single(f.Deferred<RemoveUserFromChannelsCommand>());
        Assert.Equal(TimeSpan.FromSeconds(1), retry.Delay);
        Assert.Equal(2, retry.Message.Attempt);
        Assert.Equal(2, (await f.States.GetById(sagaId))!.ChannelAttempts);
    }

    [Fact]
    public async Task Channel_timeout_after_the_third_attempt_gives_up_and_moves_on_to_streams()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();

        await f.StepTimedOut(sagaId, BanSagaStep.Channels, 1);
        await f.StepTimedOut(sagaId, BanSagaStep.Channels, 2);
        await f.StepTimedOut(sagaId, BanSagaStep.Channels, 3);

        Assert.Equal(2, f.Deferred<RemoveUserFromChannelsCommand>().Count());
        Assert.Single(f.Sent<TerminateUserStreamsCommand>());
        var state = (await f.States.GetById(sagaId))!;
        Assert.True(state.ChannelsGaveUp);
        Assert.True(state.NeedsOperator);
    }

    [Fact]
    public async Task Timeout_for_a_step_that_is_already_decided_is_ignored()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();
        await f.ChannelsRemoved(sagaId);

        await f.StepTimedOut(sagaId, BanSagaStep.Channels, 1);

        Assert.Empty(f.Deferred<RemoveUserFromChannelsCommand>());
        Assert.Single(f.Sent<TerminateUserStreamsCommand>());
        var state = (await f.States.GetById(sagaId))!;
        Assert.Equal(1, state.ChannelAttempts);
        Assert.False(state.NeedsOperator);
    }

    [Fact]
    public async Task Late_answer_for_an_attempt_that_timed_out_is_ignored()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();
        await f.StepTimedOut(sagaId, BanSagaStep.Channels, 1);

        await f.ChannelRemovalFailed(sagaId, 1);
        await f.StepTimedOut(sagaId, BanSagaStep.Channels, 1);

        Assert.Single(f.Deferred<RemoveUserFromChannelsCommand>());
        Assert.Equal(2, (await f.States.GetById(sagaId))!.ChannelAttempts);
    }

    [Fact]
    public async Task Stream_timeout_without_an_answer_is_retried_with_attempt_2()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();
        await f.ChannelsRemoved(sagaId);

        await f.StepTimedOut(sagaId, BanSagaStep.Streams, 1);

        var retry = Assert.Single(f.Deferred<TerminateUserStreamsCommand>());
        Assert.Equal(TimeSpan.FromSeconds(1), retry.Delay);
        Assert.Equal(2, retry.Message.Attempt);
    }

    [Fact]
    public async Task After_both_steps_time_out_the_saga_is_done_and_unban_works()
    {
        var f = new Fixture();
        var sagaId = await f.StartBan();

        for (var attempt = 1; attempt <= BanSaga.MaxStepAttempts; attempt++)
        {
            await f.StepTimedOut(sagaId, BanSagaStep.Channels, attempt);
        }

        for (var attempt = 1; attempt <= BanSaga.MaxStepAttempts; attempt++)
        {
            await f.StepTimedOut(sagaId, BanSagaStep.Streams, attempt);
        }

        var state = (await f.States.GetById(sagaId))!;
        Assert.False(state.IsInProgress);
        Assert.True(state.StreamsGaveUp);
        Assert.True(state.NeedsOperator);
        Assert.Empty(f.Saga.Data);

        var unban = new UnbanUserHandler(f.Profiles, f.States, f.Bus, NullLogger<UnbanUserHandler>.Instance);
        await unban.Handle(new UnbanUserCommand { UserId = f.ProfileId, ModeratorId = Guid.NewGuid() });

        Assert.False(f.Profiles.GetById(f.Profile.Id)!.IsBanned);
        Assert.Single(f.Sent<RestoreChannelMembershipCommand>(), c => c.SagaId == sagaId);
    }
}
