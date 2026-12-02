# Reliability (week 44)

Tasks: T01 failure points, T02 reliability measures.

## T01: Failure points

The full analysis is in [FAILURE_POINTS.md](../apps/user-profiles-microservice/FAILURE_POINTS.md). It lists 11 failure points (FP-01 to FP-11) with location, consequence, severity and a proposed pattern.

The user service has no `HttpClient`, no database and no third-party API. Its only outbound dependency is RabbitMQ, so the failure points are about the broker integration. Profile data is in memory.

| ID | Failure point | Severity | Measure | Status |
|---|---|---|---|---|
| FP-01 | Startup fails if RabbitMQ is down | High | Retry with backoff, subscribe in the background | Mitigated |
| FP-02 | Update and publish are not atomic | High | Outbox | Open |
| FP-03 | All data lost on restart | High | Database | Open |
| FP-04 | Failed consumer messages are not retried | Medium | Retry, then error queue | Mitigated |
| FP-05 | Publish has no timeout and no breaker | Medium | Timeout and circuit breaker | Mitigated |
| FP-06 | No health checks | Medium | Liveness and readiness endpoints | Mitigated |
| FP-07 | Events for unknown profiles are dropped silently | Medium | Dead letter or log | Open |
| FP-08 | Redelivery gives duplicate result events | Medium | Idempotent consumer | Mitigated |
| FP-09 to FP-11 | Concurrency, config fallback, locking | Low | | Open |

### Failure points added by the Rebus saga

These were found while building the saga, and are not in `FAILURE_POINTS.md`.

| Failure point | Consequence | Measure |
|---|---|---|
| A stub or service never answers a command | The saga waits on that step forever | Not handled. A watchdog is described in [SAGA-DESIGN.md](../apps/user-profiles-microservice/SAGA-DESIGN.md) but not built |
| A step answers with a failure | One failed attempt would end the saga | Retry up to 3 times with backoff (1 s, 2 s), then `NeedsOperator` |
| Duplicate or old replies (at-least-once delivery) | A step could run twice | Replies for a decided step or an old `Attempt` are ignored |
| Saga data and deferred retries are in memory | A restart loses running sagas and pending retries | Not handled. Needs a persistent Rebus saga and timeout store |
| Broker down at start | Rebus would block the host start | `RebusStartService` starts the bus in the background with retry |

## T02: Measures

Library: Polly 8 for retry, timeout and circuit breaker (the service has no `HttpClient` to attach a handler to), Rebus for the saga retries. Values are bound from the `Resilience` section in `apps/user-profiles-microservice/src/UserService.Api/appsettings.json`.

| FP | Pattern | Where | Config |
|---|---|---|---|
| FP-01 | Retry with exponential backoff and jitter, unlimited attempts, capped delay | `MessageSubscriptionService`, `RebusStartService` | `Resilience:Subscribe:InitialDelay` 2 s, `MaxDelay` 30 s |
| FP-04 | Retry with limit and backoff, then rethrow so the broker error queue takes the message | `RetryingMessageHandler<T>` | `Resilience:Handler:MaxRetryAttempts` 3, `Delay` 1 s |
| FP-05 | Timeout per publish plus circuit breaker | `ResilientMessageClient` | `Resilience:Publish`: `Timeout` 5 s, `FailureRatio` 0.5, `MinimumThroughput` 5, `SamplingDuration` 30 s, `BreakDuration` 15 s |
| FP-06 | Health checks | `Program.cs`, `MessagingHealthCheck` | `/health/live` has no checks. `/health/ready` is unhealthy until subscribed and Rebus started, or while the publish circuit is open |
| FP-08 | Idempotent consumer | `MessagePostedHandler` | Remembers the last 10 000 message ids |
| Saga | Retry with backoff using deferred messages | `BanSaga` | 3 attempts per step |

There is no fallback on publish. The only publisher is the message handler, and a fallback would hide the lost result event. The exception goes to the handler retry and then to the error queue.

Not handled: FP-02, FP-03, FP-07, FP-09, FP-10, FP-11. Reasons are in [RELIABILITY.md](../apps/user-profiles-microservice/RELIABILITY.md).

## How to run

The measures are active in the normal stack, see [README.md](README.md#run). Config values are in `appsettings.json` and can be overridden with environment variables, for example `Resilience__Handler__MaxRetryAttempts=5`.

## How to verify

### 1. Broker down at startup (FP-01, FP-06)

```bash
cd apps/user-profiles-microservice
docker compose stop rabbitmq
docker compose up -d --no-deps --force-recreate user-service
sleep 15
curl -s -o /dev/null -w "live %{http_code}\n"  localhost:8080/health/user-service/live
curl -s -o /dev/null -w "ready %{http_code}\n" localhost:8080/health/user-service/ready
docker compose logs user-service | grep "retrying" | tail -3
```

Expected: `live 200`, `ready 503`, and log lines like `Broker subscription failed (attempt 1), retrying in 00:00:01.69`. The service starts and answers although the broker is down.

### 2. Broker comes back

```bash
docker compose start rabbitmq
for i in $(seq 1 20); do sleep 5; curl -s -o /dev/null -w "%{http_code}\n" localhost:8080/health/user-service/ready; done
```

Expected: `503` for a few rounds, then `200`. In a run for this document it took about 10 seconds.

Note that `ready` does not turn unhealthy when the broker disappears after a successful start. It only reports the startup state and an open publish circuit.

### 3. Retry, circuit breaker, idempotent consumer (unit tests)

Handler retry, the dead letter path and the circuit breaker cannot be triggered reliably by hand, because the failure must happen inside the handler or the publish call. They are covered by tests:

```bash
cd apps/user-profiles-microservice
dotnet test tests/UserService.Messaging.Tests
dotnet test tests/UserService.Api.Tests --filter "FullyQualifiedName~MessagePostedHandlerTests|FullyQualifiedName~MessageSubscriptionServiceTests"
```

Expected: all pass. Relevant tests: `ResilientMessageClientTests.Publish_ThrowsTimeout_WhenInnerHangs`, `Publish_OpensCircuit_AfterRepeatedFailures_AndStopsCallingInner`, `RetryingMessageHandlerTests.Handle_Rethrows_AfterMaxRetries_SoBrokerCanDeadLetter`, `MessagePostedHandlerTests.Handle_IgnoresRedelivery_OfAlreadyProcessedMessage`.

That a rethrown exception ends in the broker's error queue has not been verified against a running broker.

### 4. Retry in the saga

Stop a stub step from succeeding and watch the retries. See [saga.md](saga.md#how-to-verify), scenario B.
