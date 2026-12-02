using Microsoft.Extensions.Logging.Abstractions;
using Rebus.TestHelpers;
using Rebus.TestHelpers.Events;
using UserService.Application.Sagas.Ban;
using UserService.Application.UserProfiles;
using UserService.Domain.Entities;
using UserService.Domain.ValueObjects;
using UserService.Messages.Bans;

namespace UserService.Application.Tests.Sagas.Ban;

public class UnbanAndRestoreTests
{
    private readonly InMemoryUserProfileRepository _profiles = new();
    private readonly InMemorySagaStateRepository _states = new();
    private readonly FakeBus _bus = new();
    private readonly UserProfile _profile = UserProfile.Create(UserId.New(), DisplayName.Create("Emre"));
    private readonly UnbanUserHandler _unban;
    private readonly RestoreResultHandler _restore;

    public UnbanAndRestoreTests()
    {
        _profiles.Add(_profile);
        _unban = new UnbanUserHandler(_profiles, _states, _bus, NullLogger<UnbanUserHandler>.Instance);
        _restore = new RestoreResultHandler(_states, NullLogger<RestoreResultHandler>.Instance);
    }

    private Guid ProfileId => _profile.Id.Value;

    private async Task<BanSagaState> BannedWithSaga(bool completed)
    {
        _profile.Ban("spam");
        _profiles.Update(_profile);
        var state = new BanSagaState
        {
            SagaId = Guid.NewGuid(),
            UserId = ProfileId,
            UserBanned = true,
            IsCompleted = completed,
            StartedAt = DateTimeOffset.UtcNow
        };
        await _states.Save(state);
        return state;
    }

    private IEnumerable<T> Sent<T>() => _bus.Events.OfType<MessageSent<T>>().Select(e => e.CommandMessage);

    [Fact]
    public async Task Unban_lifts_the_ban_and_asks_the_channel_service_to_restore_memberships()
    {
        var banSaga = await BannedWithSaga(completed: true);

        await _unban.Handle(new UnbanUserCommand { UserId = ProfileId, ModeratorId = Guid.NewGuid() });

        Assert.False(_profiles.GetById(_profile.Id)!.IsBanned);
        Assert.Single(_bus.Events.OfType<MessagePublished<UserUnbannedEvent>>());
        var restore = Assert.Single(Sent<RestoreChannelMembershipCommand>());
        Assert.Equal(banSaga.SagaId, restore.SagaId);
    }

    [Fact]
    public async Task Unban_is_rejected_while_the_ban_saga_is_running()
    {
        await BannedWithSaga(completed: false);

        await _unban.Handle(new UnbanUserCommand { UserId = ProfileId, ModeratorId = Guid.NewGuid() });

        Assert.True(_profiles.GetById(_profile.Id)!.IsBanned);
        Assert.Empty(Sent<RestoreChannelMembershipCommand>());
    }

    [Fact]
    public async Task Unban_of_a_user_who_is_not_banned_does_nothing()
    {
        await _unban.Handle(new UnbanUserCommand { UserId = ProfileId, ModeratorId = Guid.NewGuid() });

        Assert.Empty(_bus.Events);
    }

    [Fact]
    public async Task Restored_event_is_recorded_on_the_ban_saga_state()
    {
        var banSaga = await BannedWithSaga(completed: true);

        await _restore.Handle(new ChannelMembershipRestoredEvent { SagaId = banSaga.SagaId, UserId = ProfileId });

        Assert.True((await _states.GetById(banSaga.SagaId))!.MembershipRestored);
    }

    [Fact]
    public async Task Restore_failure_is_recorded_and_flags_the_saga_for_an_operator()
    {
        var banSaga = await BannedWithSaga(completed: true);

        await _restore.Handle(new ChannelMembershipRestoreFailedEvent { SagaId = banSaga.SagaId, UserId = ProfileId, Reason = "boom" });

        var state = (await _states.GetById(banSaga.SagaId))!;
        Assert.True(state.MembershipRestoreFailed);
        Assert.True(state.NeedsOperator);
    }

    [Fact]
    public async Task Late_restored_event_after_a_failure_is_ignored()
    {
        var banSaga = await BannedWithSaga(completed: true);
        await _restore.Handle(new ChannelMembershipRestoreFailedEvent { SagaId = banSaga.SagaId, UserId = ProfileId, Reason = "boom" });

        await _restore.Handle(new ChannelMembershipRestoredEvent { SagaId = banSaga.SagaId, UserId = ProfileId });

        Assert.False((await _states.GetById(banSaga.SagaId))!.MembershipRestored);
    }
}
