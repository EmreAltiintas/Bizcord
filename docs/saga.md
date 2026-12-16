# Saga: ban a user (week 46)

Task 01: saga workflow scenarios. Task 02: saga in .NET with Rebus.

The full scenario text (in Danish) is in [SAGA-DESIGN.md](../apps/user-profiles-microservice/SAGA-DESIGN.md).

## Task 01: Scenario and design

A moderator bans a user. Three services take part. They are separate processes with no shared transaction.

| Service | Real or stub | Step |
|---|---|---|
| User Service | real | 1. mark the user as banned, run the saga |
| Channel Service | stub (`SagaStubs.Worker`, role `channel`) | 2. remove the user from all channels |
| Streaming Service | stub (role `streaming`) | 3. end the user's calls |

### Design decisions

| Decision | Why | Alternatives |
|---|---|---|
| Orchestration | The order matters. Retry rules and the "operator must act" decision are in one place | Choreography: rules spread over three services |
| Step 1 (the ban) is never rolled back | A ban is a security decision | Rolling back when step 2 or 3 fails |
| Steps 2 and 3 are retried (forward recovery): 3 attempts, 1 s and 2 s backoff | A retry is likely to work | Rolling back at once |
| If a step gives up, the saga completes with `NeedsOperator`, not as failed | The ban succeeded. Only a side effect is missing | Marking the saga failed |
| The compensating action is the moderator's unban: lift the ban and restore channel memberships | Calls ended in step 3 cannot be restored, so Streaming has no restore command | Automatic compensation |
| Unban is rejected while the ban saga runs | Avoids a race | Allowing it |
| Rebus `Saga<BanSagaData>` on RabbitMQ | Required by the task. Gives correlation, saga data and deferred messages | The earlier hand written orchestrator on EasyNetQ (removed) |
| Commands use `Send` (routed to a queue), answers use `Reply`, events use `Publish` | Normal Rebus use. Services only share the `UserService.Messages` project | Publishing everything |
| A step with no reply times out and counts as a failed attempt | Without it the saga stays in progress and unban returns 409 forever | Waiting forever, a separate watchdog |
| Failure replies and timeouts carry `Attempt` | A late failure or timeout for an old attempt is ignored | Counting failures |
| `InMemorySagaStateRepository` is a read model written by the saga | It serves `GET /sagas/{id}` and the unban check. Rebus cannot query saga data | Querying Rebus saga data |

### Happy path

```mermaid
sequenceDiagram
    participant M as Moderator
    participant U as User Service (BanSaga)
    participant C as Channel
    participant S as Streaming

    M->>U: BanUserCommand
    Note over U: Step 1: user is banned
    U-->>U: Publish UserBannedEvent
    U->>C: RemoveUserFromChannelsCommand (attempt 1)
    C-->>U: UserRemovedFromChannelsEvent
    U->>S: TerminateUserStreamsCommand (attempt 1)
    S-->>U: UserStreamsTerminatedEvent
    Note over U: Saga completed
```

### Failure in step 1

```mermaid
sequenceDiagram
    participant M as Moderator
    participant U as User Service (BanSaga)
    M->>U: BanUserCommand (unknown user, no reason or already banned)
    U-->>U: Publish UserBanFailedEvent
    Note over U: Saga failed. Nothing changed
```

### Failure in step 2 or 3

```mermaid
sequenceDiagram
    participant U as User Service (BanSaga)
    participant C as Channel
    loop up to 3 attempts
        U->>C: RemoveUserFromChannelsCommand (attempt n)
        Note over U: DeferLocal StepTimeout (attempt n)
        alt failure reply
            C-->>U: ChannelRemovalFailedEvent (attempt n)
        else no reply in time
            U-->>U: StepTimeout (attempt n)
        end
        Note over U: Defer next attempt by 1 s, then 2 s
    end
    Note over U: Give up. NeedsOperator = true. Go on to step 3
```

### Compensation (unban)

```mermaid
sequenceDiagram
    participant M as Moderator
    participant U as User Service (UnbanUserHandler)
    participant C as Channel
    M->>U: UnbanUserCommand
    alt ban saga still running
        Note over U: Rejected (HTTP 409)
    else ban saga finished
        Note over U: Lift the ban
        U-->>U: Publish UserUnbannedEvent
        U->>C: RestoreChannelMembershipCommand
        alt restored
            C-->>U: ChannelMembershipRestoredEvent
        else failed
            C-->>U: ChannelMembershipRestoreFailedEvent
            Note over U: MembershipRestoreFailed + NeedsOperator
        end
    end
```

## Task 02: Implementation

Paths are under `apps/user-profiles-microservice`.

| Part | File |
|---|---|
| Saga | `src/UserService.Application/Sagas/Ban/BanSaga.cs` |
| Saga data (correlated on `SagaId`) | `BanSagaData.cs` |
| Compensation | `UnbanUserHandler.cs`, `RestoreResultHandler.cs` |
| Read model | `BanSagaState.cs`, `InMemorySagaStateRepository.cs` |
| Rebus setup | `src/UserService.Api/Program.cs`, `src/UserService.Messaging/RebusServiceCollectionExtensions.cs` |
| Stubs | `src/SagaStubs.Worker/ChannelStubHandler.cs`, `StreamingStubHandler.cs` |
| Queues | `src/UserService.Messages/Bans/SagaQueues.cs`: `user-service`, `channel-stub`, `streaming-stub` |
| Tests | `BanSagaTests.cs`, `UnbanAndRestoreTests.cs` (Rebus `SagaFixture` and `FakeBus`) |

Step timeout:

- Every step command (first attempt, start of step 3 and each retry) defers a `StepTimeout` to the saga itself with `DeferLocal`. It carries the step and the attempt number.
- The default is 5 s, set in `BanSaga:StepTimeout` (`BanSagaOptions`). For a retry the delay is the backoff plus the timeout, so the timer starts when the command is sent.
- When the timeout arrives it is ignored if the saga is finished, the step is decided or the attempt is old. Otherwise it goes through the same retry and give-up code as a failure reply.
- Worst case for one step is 3 times the timeout plus 3 s backoff (18 s with the default). After that the step gives up, so the saga always ends and unban is no longer blocked.

Limits:

- Saga data, deferred retries and timeouts are in memory. A restart of `user-service` loses running sagas, pending retries and pending timeouts.
- The stubs do no real work.
- The `MessagePosted` flow still uses EasyNetQ. Only the saga uses Rebus.

## Run

The saga is part of the stack, see [README.md](README.md#run). The stubs fail on demand:

| Variable | Meaning | Default |
|---|---|---|
| `CHANNEL_FAIL_FIRST_ATTEMPTS` | Channel stub fails the first N attempts per saga and operation | 0 |
| `STREAMING_FAIL_FIRST_ATTEMPTS` | Same for the streaming stub. 99 means always | 0 |

Set them by recreating the stubs:

```bash
cd apps/user-profiles-microservice
CHANNEL_FAIL_FIRST_ATTEMPTS=2 STREAMING_FAIL_FIRST_ATTEMPTS=99 \
  docker compose up -d --force-recreate --no-deps channel-stub streaming-stub
```

## Verify

Define `tok` from the [README](README.md#token-helper), then these helpers. Use a new user id for each scenario, because a user can only be banned once.

```bash
newuser() {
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
newuser $U
SID=$(ban $U); sleep 3; saga $SID
```

Expected: `create 201`, and a saga state with `"userBanned":true`, `"channelsRemoved":true`, `"streamsTerminated":true`, `"isCompleted":true`, `"needsOperator":false`.

### B. Failing steps: retry and give up

```bash
CHANNEL_FAIL_FIRST_ATTEMPTS=2 STREAMING_FAIL_FIRST_ATTEMPTS=99 \
  docker compose up -d --force-recreate --no-deps channel-stub streaming-stub
sleep 6
U=aaaaaaaa-0000-0000-0000-000000000002
newuser $U
SID=$(ban $U); sleep 12; saga $SID
docker compose logs user-service | grep -E "Retrying|Giving up|operator" | tail -6 | cut -c1-200
```

Expected state: `"channelAttempts":3`, `"channelsRemoved":true` (it worked on attempt 3), `"streamAttempts":3`, `"streamsGaveUp":true`, `"isCompleted":true`, `"needsOperator":true`. The log shows `Retrying in 00:00:01` and `Retrying in 00:00:02` for both steps, then `Giving up on stream termination ... Operator action needed`.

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

Expected: `unban 202`, `"membershipRestoreFailed":true`, `"needsOperator":true`. With 99 the channel step also gave up in step 2, so `needsOperator` was true before the unban too.

### E. Rejected requests

- Ban the same user again (`ban $U` with a banned user). `saga` then shows `"isFailed":true`.
- A user token on the ban route gets `403`:
  ```bash
  curl -s -o /dev/null -w "%{http_code}\n" -X POST localhost:8080/internal/users/$U/ban -H "Authorization: Bearer $TU" -H "Content-Type: application/json" -d '{"reason":"x"}'
  ```

### F. Unit tests

```bash
cd apps/user-profiles-microservice
dotnet test tests/UserService.Application.Tests --filter "FullyQualifiedName~Sagas"
```

Expected: all pass. They cover retry with backoff, giving up, old attempts, duplicate commands, unban and restore results.

Reset the stubs afterwards: `docker compose up -d --force-recreate --no-deps channel-stub streaming-stub`.
