# Saga: ban a user (week 46)

Tasks: T01 saga workflow scenarios, T02 saga in .NET with Rebus.

The full scenario text, written in Danish, is in [SAGA-DESIGN.md](../apps/user-profiles-microservice/SAGA-DESIGN.md). This page has the design decisions, how to run and how to verify.

## T01: Scenario and design

A moderator bans a user. Three services take part. There is no shared transaction, because they are separate processes that only exchange messages.

| Service | Real or stub | Step |
|---|---|---|
| User Service | real | 1. mark the user as banned, run the saga |
| Channel Service | stub (`SagaStubs.Worker`, role `channel`) | 2. remove the user from all channels |
| Streaming Service | stub (role `streaming`) | 3. end the user's calls |

### Design decisions

| Decision | Why | Alternatives considered |
|---|---|---|
| Orchestration, not choreography | The order matters, and the retry rules and the "operator must act" decision are in one place. The other services only answer a command | Choreography: the rules would be spread over three services owned by different teams, and no one knows when the saga is done |
| Step 1 (ban) is never rolled back | A ban is a security decision | Backward recovery of the ban when step 2 or 3 fails |
| Steps 2 and 3 are retried (forward recovery), 3 attempts with 1 s and 2 s backoff | The side effects are idempotent and likely to succeed on a retry | Rolling back at once |
| If a step gives up, the saga completes with `NeedsOperator` and not as failed | The ban succeeded. Only the side effect is missing | Marking the saga failed |
| Compensation is the moderator's unban: lift the ban and restore channel memberships | The only action that undoes step 1 and 2 on purpose. Calls ended in step 3 cannot be restored, so there is no command for Streaming | Automatic compensation |
| Unban is rejected while the ban saga is still running | Avoids racing the two | Allowing it |
| Rebus (`Saga<BanSagaData>`) over RabbitMQ | Required by the task. Gives correlation, saga data storage and deferred messages | The earlier hand written orchestrator on EasyNetQ (removed) |
| Commands use `Send` with type based routing to queues, answers use `Reply`, events use `Publish` | Idiomatic Rebus. Services share only the `UserService.Messages` contract project | Publishing everything |
| Failure replies carry `Attempt` | A late failure for an old attempt is ignored | Counting failures |
| `InMemorySagaStateRepository` is a read model written by the saga | Serves `GET /sagas/{id}` and the unban guard. Rebus has no query on saga data | Querying Rebus saga data |

### Happy path

```mermaid
sequenceDiagram
    participant M as Moderator
    participant U as User Service (BanSaga)
    participant C as Channel
    participant S as Streaming

    M->>U: POST ban (BanUserCommand)
    Note over U: Step 1: user is banned
    U-->>U: Publish UserBannedEvent
    U->>C: RemoveUserFromChannelsCommand (attempt 1)
    C-->>U: UserRemovedFromChannelsEvent (Reply)
    U->>S: TerminateUserStreamsCommand (attempt 1)
    S-->>U: UserStreamsTerminatedEvent (Reply)
    Note over U: Saga completed
```

### Failure in step 1

```mermaid
sequenceDiagram
    participant M as Moderator
    participant U as User Service (BanSaga)
    M->>U: BanUserCommand (unknown user, no reason, or already banned)
    U-->>U: Publish UserBanFailedEvent
    Note over U: Saga failed. Nothing changed
```

### Failure in step 2 or 3 (retry, then operator)

```mermaid
sequenceDiagram
    participant U as User Service (BanSaga)
    participant C as Channel
    loop up to 3 attempts
        U->>C: RemoveUserFromChannelsCommand (attempt n)
        C-->>U: ChannelRemovalFailedEvent (attempt n)
        Note over U: Defer next attempt by 1 s, then 2 s
    end
    Note over U: Give up. NeedsOperator = true. Continue with step 3
```

### Compensation (unban)

```mermaid
sequenceDiagram
    participant M as Moderator
    participant U as User Service (UnbanUserHandler)
    participant C as Channel
    M->>U: POST unban (UnbanUserCommand)
    alt ban saga still running
        Note over U: Rejected (HTTP 409)
    else ban saga finished
        Note over U: Lift the ban
        U-->>U: Publish UserUnbannedEvent
        U->>C: RestoreChannelMembershipCommand
        alt restored
            C-->>U: ChannelMembershipRestoredEvent
        else restore failed
            C-->>U: ChannelMembershipRestoreFailedEvent
            Note over U: MembershipRestoreFailed + NeedsOperator
        end
    end
```

## T02: Implementation

| Part | File |
|---|---|
| Saga | `apps/user-profiles-microservice/src/UserService.Application/Sagas/Ban/BanSaga.cs` |
| Saga data | `BanSagaData.cs` (correlated on `SagaId`) |
| Compensation | `UnbanUserHandler.cs`, `RestoreResultHandler.cs` |
| Read model | `BanSagaState.cs`, `InMemorySagaStateRepository.cs` |
| Rebus setup | `UserService.Api/Program.cs` (routing, in-memory saga and timeout storage, 3 delivery attempts) and `UserService.Messaging/RebusServiceCollectionExtensions.cs` |
| Stubs | `src/SagaStubs.Worker/ChannelStubHandler.cs`, `StreamingStubHandler.cs` |
| Queues | `UserService.Messages/Bans/SagaQueues.cs`: `user-service`, `channel-stub`, `streaming-stub` |
| Tests | `BanSagaTests.cs`, `UnbanAndRestoreTests.cs` (Rebus `SagaFixture` and `FakeBus`) |

Limits:

- Saga data and the deferred retry messages are stored in memory. A restart of `user-service` loses running sagas and pending retries. The read model is also in memory.
- A reply that never comes leaves the saga waiting. There is no watchdog.
- The stubs do not do real work.
- The `MessagePosted` flow still uses EasyNetQ. Only the saga uses Rebus.

## How to run

The stack in [README.md](README.md#run) runs the saga. The stubs fail on demand through environment variables read by `docker-compose.yaml`:

| Variable | Meaning | Default |
|---|---|---|
| `CHANNEL_FAIL_FIRST_ATTEMPTS` | The channel stub fails the first N attempts per saga and operation | 0 |
| `STREAMING_FAIL_FIRST_ATTEMPTS` | Same for the streaming stub. 99 means always | 0 |

Change them by recreating the stubs:

```bash
cd apps/user-profiles-microservice
CHANNEL_FAIL_FIRST_ATTEMPTS=2 STREAMING_FAIL_FIRST_ATTEMPTS=99 \
  docker compose up -d --force-recreate --no-deps channel-stub streaming-stub
```

## How to verify

Prepare tokens ([helper](README.md#helper-used-in-the-verify-steps)). Use a new user id for each scenario, because a user can only be banned once.

```bash
newuser() { # $1 = user guid
  TU=$(tok "{\"sub\":\"$1\",\"scope\":\"user-profiles.write\"}")
  curl -s -o /dev/null -w "create %{http_code}\n" -X POST localhost:8080/users/me \
    -H "Authorization: Bearer $TU" -H "Content-Type: application/json" -d '{"displayName":"Saga test"}'
}
TM=$(tok '{"sub":"33333333-3333-3333-3333-333333333333","role":"internal-service"}')
ban() { curl -s -X POST localhost:8080/internal/users/$1/ban -H "Authorization: Bearer $TM" \
  -H "Content-Type: application/json" -d '{"reason":"spam"}' | sed -n 's/.*"sagaId":"\([^"]*\)".*/\1/p'; }
saga() { curl -s localhost:8080/internal/sagas/$1 -H "Authorization: Bearer $TM"; echo; }
```

### A. Happy path

```bash
docker compose up -d --force-recreate --no-deps channel-stub streaming-stub   # failures off
sleep 6
U=aaaaaaaa-0000-0000-0000-000000000001
newuser $U            # expect: create 201
SID=$(ban $U); sleep 3; saga $SID
```

Expected: HTTP 202 with a `sagaId` from the ban, and a saga state with `"userBanned":true`, `"channelsRemoved":true`, `"streamsTerminated":true`, `"isCompleted":true`, `"needsOperator":false`.

### B. Failing step, retry and giving up

```bash
CHANNEL_FAIL_FIRST_ATTEMPTS=2 STREAMING_FAIL_FIRST_ATTEMPTS=99 \
  docker compose up -d --force-recreate --no-deps channel-stub streaming-stub
sleep 6
U=aaaaaaaa-0000-0000-0000-000000000002
newuser $U
SID=$(ban $U); sleep 12; saga $SID
docker compose logs user-service | grep -E "Retrying|Giving up|operator" | tail -6 | cut -c1-200
```

Expected state: `"channelAttempts":3` and `"channelsRemoved":true` (the channel step succeeded on attempt 3), `"streamAttempts":3`, `"streamsGaveUp":true`, `"isCompleted":true`, `"needsOperator":true`. The log shows `Retrying in 00:00:01` and `Retrying in 00:00:02` for both steps, then `Giving up on stream termination ... Operator action needed`.

### C. Compensation (unban)

```bash
docker compose up -d --force-recreate --no-deps channel-stub streaming-stub   # failures off
sleep 6
U=aaaaaaaa-0000-0000-0000-000000000003
newuser $U; SID=$(ban $U); sleep 3
curl -s -o /dev/null -w "unban %{http_code}\n" -X POST localhost:8080/internal/users/$U/unban -H "Authorization: Bearer $TM"
sleep 3; saga $SID | grep -o '"membershipRestore[A-Za-z]*":[a-z]*'
```

Expected: `unban 202`, `"membershipRestored":true`, `"membershipRestoreFailed":false`.

### D. Compensation fails

```bash
CHANNEL_FAIL_FIRST_ATTEMPTS=99 docker compose up -d --force-recreate --no-deps channel-stub streaming-stub
sleep 6
U=aaaaaaaa-0000-0000-0000-000000000004
newuser $U; SID=$(ban $U); sleep 12
curl -s -o /dev/null -w "unban %{http_code}\n" -X POST localhost:8080/internal/users/$U/unban -H "Authorization: Bearer $TM"
sleep 3; saga $SID | grep -o '"membershipRestore[A-Za-z]*":[a-z]*\|"needsOperator":[a-z]*'
```

Expected: `unban 202`, `"membershipRestoreFailed":true`, `"needsOperator":true`. With 99 the channel step also gave up in step 2 (`"channelsRemoved":false`), so `needsOperator` was already true before the unban. The restore failure is visible in `membershipRestoreFailed`.

### E. Rejected requests

- Banning an already banned user ends the saga as failed: run `ban $U` again for a banned user and `saga` shows `"isFailed":true`.
- Without the internal role the gateway answers 403: `curl -s -o /dev/null -w "%{http_code}\n" -X POST localhost:8080/internal/users/$U/ban -H "Authorization: Bearer $TU" -H "Content-Type: application/json" -d '{"reason":"x"}'` gives `403`.

### F. Unit tests

```bash
cd apps/user-profiles-microservice
dotnet test tests/UserService.Application.Tests --filter "FullyQualifiedName~Sagas"
```

Expected: all pass (retry with backoff, giving up, stale attempts, duplicate commands, unban, restore result).

Reset the stubs to no failures afterwards: `docker compose up -d --force-recreate --no-deps channel-stub streaming-stub`.
