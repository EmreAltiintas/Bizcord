# Reliability (week 44)

Task 01: failure points. Task 02: reliability measures.

## Task 01: Failure points

The full analysis is in [FAILURE_POINTS.md](../apps/user-profiles-microservice/FAILURE_POINTS.md): 11 failure points (FP-01 to FP-11) with location, consequence, severity and a proposed pattern.

The service has no `HttpClient`, database or third-party API. Its only outbound dependency is RabbitMQ, so the failure points are about the broker. Profile data is in memory.

| ID | Failure point | Measure | Status |
|---|---|---|---|
| FP-01 | Startup fails if RabbitMQ is down | Retry with backoff, subscribe in the background | Done |
| FP-02 | Update and publish are not atomic | Outbox | Open |
| FP-03 | All data is lost on restart | Database | Open |
| FP-04 | Failed consumer messages are not retried | Retry, then error queue | Done |
| FP-05 | Publish has no timeout or breaker | Timeout and circuit breaker | Done |
| FP-06 | No health checks | Liveness and readiness endpoints | Done |
| FP-07 | Events for unknown profiles are dropped silently | Dead letter or log | Open |
| FP-08 | Redelivery gives duplicate result events | Idempotent consumer | Done |
| FP-09 to FP-11 | Concurrency, config fallback, locking (low severity) | | Open |

Failure points found while building the saga (not in `FAILURE_POINTS.md`):

| Failure point | Consequence | Measure |
|---|---|---|
| A service never answers a command | The saga waits forever | Not handled. A watchdog is described in [SAGA-DESIGN.md](../apps/user-profiles-microservice/SAGA-DESIGN.md) but not built |
| A step answers with a failure | One failure would end the saga | Retry 3 times with backoff, then `NeedsOperator` |
| Duplicate or old replies | A step could run twice | Replies for a decided step or an old attempt are ignored |
| Saga data and retries are in memory | A restart loses running sagas | Not handled. Needs a persistent Rebus store |
| Broker down at start | Rebus would block the host start | `RebusStartService` starts the bus in the background with retry |

## Task 02: Measures

Polly 8 is used for retry, timeout and circuit breaker. Values come from the `Resilience` section in `apps/user-profiles-microservice/src/UserService.Api/appsettings.json`.

| FP | Pattern | Where | Config |
|---|---|---|---|
| FP-01 | Retry with exponential backoff and jitter | `MessageSubscriptionService`, `RebusStartService` | `Subscribe`: 2 s to 30 s |
| FP-04 | Retry, then rethrow so the broker error queue takes the message | `RetryingMessageHandler<T>` | `Handler`: 3 attempts, 1 s |
| FP-05 | Timeout and circuit breaker on publish | `ResilientMessageClient` | `Publish`: timeout 5 s, failure ratio 0.5, minimum 5 calls, break 15 s |
| FP-06 | Health checks | `Program.cs`, `MessagingHealthCheck` | `/health/live` has no checks. `/health/ready` is unhealthy until subscribed and Rebus is started, or while the circuit is open |
| FP-08 | Idempotent consumer | `MessagePostedHandler` | Remembers the last 10 000 message ids |
| Saga | Retry with backoff using Rebus deferred messages | `BanSaga` | 3 attempts per step |

There is no fallback on publish. A fallback would hide a lost result event. The exception goes to the handler retry and then to the error queue.

The reasons for FP-02, 03, 07, 09, 10 and 11 being open are in [RELIABILITY.md](../apps/user-profiles-microservice/RELIABILITY.md).

## Run

The measures are active in the normal stack, see [README.md](README.md#run). Any value can be overridden with an environment variable, for example `Resilience__Handler__MaxRetryAttempts=5`.

## Verify

### 1. Broker down at startup

```bash
cd apps/user-profiles-microservice
docker compose stop rabbitmq
docker compose up -d --no-deps --force-recreate user-service
sleep 15
curl -s -o /dev/null -w "live %{http_code}\n"  localhost:8080/health/user-service/live
curl -s -o /dev/null -w "ready %{http_code}\n" localhost:8080/health/user-service/ready
docker compose logs user-service | grep "retrying" | tail -3
```

Expected: `live 200`, `ready 503` and log lines like `Broker subscription failed (attempt 1), retrying in 00:00:01.69`. The service starts although the broker is down.

### 2. Broker comes back

```bash
docker compose start rabbitmq
for i in $(seq 1 20); do sleep 5; curl -s -o /dev/null -w "%{http_code}\n" localhost:8080/health/user-service/ready; done
```

Expected: `503` for a few rounds, then `200` (about 10 seconds in my run).

`ready` does not turn unhealthy if the broker disappears after a successful start. It reports the startup state and an open publish circuit.

### 3. Retry, circuit breaker, idempotent consumer

These need a failure inside the handler or the publish call, which cannot be triggered by hand. They are covered by unit tests:

```bash
cd apps/user-profiles-microservice
dotnet test tests/UserService.Messaging.Tests
dotnet test tests/UserService.Api.Tests --filter "FullyQualifiedName~MessagePostedHandlerTests|FullyQualifiedName~MessageSubscriptionServiceTests"
```

Expected: all pass. Relevant tests: `Publish_ThrowsTimeout_WhenInnerHangs`, `Publish_OpensCircuit_AfterRepeatedFailures_AndStopsCallingInner`, `Handle_Rethrows_AfterMaxRetries_SoBrokerCanDeadLetter`, `Handle_IgnoresRedelivery_OfAlreadyProcessedMessage`.

I have not checked against a running broker that a rethrown exception ends in the error queue.

### 4. Retry in the saga

See scenario B in [saga.md](saga.md#verify).
