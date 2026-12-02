# Logging sidecar (week 47)

Task 01: implement a sidecar for logging.

## Design decisions

| Decision | Why | Alternatives |
|---|---|---|
| Fluentd runs as a separate container and reads the other containers' logs (Sidecar pattern) | The services only write to stdout. Log collection stays out of the application code | A logging library in each service that sends to a log store |
| Docker `json-file` logging driver on every service | Fluentd can tail the files Docker writes | The `fluentd` Docker driver, which needs Fluentd running before the other containers |
| Fluentd tails `/var/lib/docker/containers/*/*-json.log` (read only mount) | One config covers all containers | One tail per service |
| The "central system" is Fluentd's own stdout | There is no log store in the project. This shows collection and forwarding | Elasticsearch or Loki |
| A `grep` filter drops Fluentd's own output lines | Fluentd's stdout is also a Docker log file, so it would read itself in a loop | none |
| Named volume `fluentd-pos` for read positions | A restart does not replay lines | No position file |

Config: `apps/user-profiles-microservice/fluentd/fluent.conf`. Service: `fluentd` in `docker-compose.yaml` (image `fluent/fluentd:v1.17-1`, runs as root because the log files are only readable by root).

## Limits

- It needs `/var/lib/docker/containers` to be visible to the Docker daemon (Docker Desktop and Linux).
- Lines are raw Docker JSON, tagged with the container id and not the service name.
- Output goes to stdout only. Nothing is stored or searchable.
- Only lines written after Fluentd starts are collected.

## Run

Fluentd is part of the stack, see [README.md](README.md#run).

## Verify

1. Fluentd is running:
   ```bash
   cd apps/user-profiles-microservice
   docker compose ps fluentd
   ```
2. Create log lines in the gateway and the user service:
   ```bash
   curl -s localhost:8080/health/user-service/ready
   curl -s -o /dev/null localhost:8080/users/me
   ```
3. Run a ban (scenario A in [saga.md](saga.md#verify)), then look for the saga lines from three containers:
   ```bash
   docker compose logs fluentd | grep -E "Ban saga .* completed|Removed user .* from all channels|Ended active streams" | cut -c1-200
   ```
   Expected: lines like `bizcord-fluentd  | 2026-... docker.fluentd.log.containers.<container id>-json.log: {"log":"      Ban saga ... completed\n","stream":"stdout"}`.
4. Gateway lines are forwarded too:
   ```bash
   docker compose logs fluentd | grep -c "Ocelot"
   ```
   Expected: a number greater than 0.
