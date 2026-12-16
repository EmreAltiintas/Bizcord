# Evidence: lost reply in the ban saga, with and without step timeout

Measured on 2026-12-16 with the stack from `docker compose up -d --build` in `apps/user-profiles-microservice`.

- before: commit `c95c260` (stubs can drop a reply, no step timeout yet)
- after: branch `feat/ban-saga-step-timeout` at `88ee321` (step timeout, default 5 s)

| Scenario | Version | Observed behavior | Time to completed saga | Unban |
|---|---|---|---|---|
| Streaming stub drops every reply | before | `isCompleted` stays false, `streamAttempts` stays 1 | never (checked for 64 s) | 409 |
| Streaming stub drops every reply | after | 3 attempts, each "No answer within 00:00:05", then gives up. `isCompleted` true, `needsOperator` true | 18.8 s (server: 18.3 s) | 202 |
| Channel stub drops every reply | before | `isCompleted` stays false, `channelAttempts` stays 1, step 3 never starts | never (checked for 65 s) | 409 |
| Channel stub drops every reply | after | 3 attempts, then gives up and goes on to step 3. `isCompleted` true, `needsOperator` true | 19.9 s (server: 19.0 s) | 202 |

How the time was measured: the clock starts at the ban request. The script polls `GET sagas/{id}` about every 1.1 s and takes the first poll that shows `"isCompleted":true`. The server value is `completedAt` minus `startedAt` from the saga state. The expected value is about 18 s (3 x 5 s timeout plus 1 s and 2 s backoff).

Test failure that is not caused by the change: `MessagePostedIntegrationTests.MessagePostedEvent_IsConsumed_AndResultEventPublished` fails with `TaskCanceledException` on this branch and on `1c42d10` (main before the change). It needs a running RabbitMQ. All other tests pass (162 passed, 1 failed, 0 skipped on the branch).

## Setup used in every run

The gateway on port 8080 is the entry point. Tokens come from the gateway faucet, as in `docs/saga.md`.

```bash
tok() { curl -s -X POST localhost:8080/faucet -H "Content-Type: application/json" \
  -d "{\"claims\":$1}" | sed -n 's/.*"value":"\([^"]*\)".*/\1/p'; }
TM=$(tok '{"sub":"33333333-3333-3333-3333-333333333333","role":"internal-service"}')
TU=$(tok "{\"sub\":\"$U\",\"scope\":\"user-profiles.write\"}")
curl -s -o /dev/null -w "create %{http_code}\n" -X POST localhost:8080/users/me \
  -H "Authorization: Bearer $TU" -H "Content-Type: application/json" -d '{"displayName":"Saga test"}'
curl -s -w "\nHTTP %{http_code}" -X POST localhost:8080/internal/users/$U/ban \
  -H "Authorization: Bearer $TM" -H "Content-Type: application/json" -d '{"reason":"spam"}'
curl -s localhost:8080/internal/sagas/$SID -H "Authorization: Bearer $TM"          # once per second
curl -s -w "\nHTTP %{http_code}\n" -X POST localhost:8080/internal/users/$U/unban -H "Authorization: Bearer $TM"
```

Each run used a new user id. After each run: `docker compose down`, and the variables were unset.

## 1. Streaming drops the reply, before

```bash
export STREAMING_DROP_REPLY_ATTEMPTS=99     # in the worktree of c95c260
docker compose up -d --build
```

Output (ban, then the last poll after 64.7 s, then unban):

```text
create 201
HTTP 202   {"sagaId":"a112bfae-956a-4018-8f9c-ce16f017840b"}
..."userBanned":true,"channelsRemoved":true,"channelAttempts":1,"streamsTerminated":false,
"streamAttempts":1,"streamsGaveUp":false,"isCompleted":false,"isFailed":false,
"needsOperator":false,"completedAt":null,"isInProgress":true
unban: HTTP 409  "A ban saga for this user is still running."
```

## 2. Streaming drops the reply, after

```bash
export STREAMING_DROP_REPLY_ATTEMPTS=99     # on feat/ban-saga-step-timeout
docker compose up -d --build
```

Output:

```text
create 201
HTTP 202   {"sagaId":"3463123e-3b9a-49ed-9213-5c8e869c5449"}
COMPLETED at 18.8s since ban request
..."channelsRemoved":true,"streamsTerminated":false,"streamAttempts":3,"streamsGaveUp":true,
"isCompleted":true,"isFailed":false,"needsOperator":true,
"startedAt":"2026-12-16T09:33:37.873532+00:00","completedAt":"2026-12-16T09:33:56.1742038+00:00"
unban: HTTP 202
```

`docker compose logs user-service`:

```text
Stream termination failed ... (attempt 1 of 3, reason: No answer within 00:00:05). Retrying in 00:00:01
Stream termination failed ... (attempt 2 of 3, reason: No answer within 00:00:05). Retrying in 00:00:02
Giving up on stream termination ... after 3 attempts (reason: No answer within 00:00:05). ... Operator action needed
Ban saga ... completed, but an operator must follow up
```

## 3. Channel drops the reply, before

```bash
export CHANNEL_DROP_REPLY_ATTEMPTS=99 STREAMING_DROP_REPLY_ATTEMPTS=0     # in the worktree of c95c260
docker compose up -d --build
```

Output (last poll after 64.8 s, then unban):

```text
create 201
HTTP 202   {"sagaId":"22e09a17-341a-45fb-b98f-ee8e5add0c74"}
..."userBanned":true,"channelsRemoved":false,"channelAttempts":1,"channelsGaveUp":false,
"streamsTerminated":false,"streamAttempts":0,"isCompleted":false,"needsOperator":false,
"completedAt":null,"isInProgress":true
unban: HTTP 409  "A ban saga for this user is still running."
```

## 4. Channel drops the reply, after

```bash
export CHANNEL_DROP_REPLY_ATTEMPTS=99 STREAMING_DROP_REPLY_ATTEMPTS=0     # on feat/ban-saga-step-timeout
docker compose up -d --build
```

Output:

```text
create 201
HTTP 202   {"sagaId":"4a54feb5-e94f-450d-9bd7-def30459be86"}
COMPLETED at 19.9s since ban request
..."channelsRemoved":false,"channelAttempts":3,"channelsGaveUp":true,"streamsTerminated":true,
"streamAttempts":1,"isCompleted":true,"needsOperator":true,
"startedAt":"2026-12-16T09:36:39.8702227+00:00","completedAt":"2026-12-16T09:36:58.8310261+00:00"
unban: HTTP 202
```

`docker compose logs user-service`:

```text
Channel removal failed ... (attempt 1 of 3, reason: No answer within 00:00:05). Retrying in 00:00:01
Channel removal failed ... (attempt 2 of 3, reason: No answer within 00:00:05). Retrying in 00:00:02
Giving up on channel removal ... after 3 attempts (reason: No answer within 00:00:05). Operator action needed
Ban saga ... completed, but an operator must follow up
```

In this run step 3 still ran after the channel step gave up, so `streamsTerminated` is true.
