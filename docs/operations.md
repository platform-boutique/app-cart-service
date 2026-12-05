# Operations

## Health

`grpc.health.v1.Health/Check` on the gRPC port (`7070`) pings Redis and answers `SERVING` or `NOT_SERVING`. That is what you want for readiness but not for liveness: restarting cart pods does not fix a Redis outage and would cause a restart storm. Use the gRPC check for readiness and a TCP check on port 7070 for liveness (the probes in [Kubernetes](kubernetes.md)). The image `HEALTHCHECK` is a TCP connect to the gRPC port, so it does not check Redis.

```bash
grpcurl -plaintext localhost:7070 grpc.health.v1.Health/Check   # NOT_SERVING if Redis is down
```

## Shutdown

The host drains in-flight calls for at most 3 s on SIGTERM (`TelemetryExtensions.ShutdownTimeout`). The longest call is bounded by `REDIS_TIMEOUT_MS` (default 2 s), so it finishes inside the drain; with a value above about 2.5 s a call in flight at SIGTERM can be cut off. After the drain the telemetry is flushed (every OTLP export has a 2 s deadline) and the Redis connection is closed.

`docker stop` of the built image on 2026-12-05 (exit code 0 every time):

| Situation | Stop took |
|---|---|
| telemetry off, idle | 0.2 s |
| telemetry off, Redis frozen, one call in flight (answered `DEADLINE_EXCEEDED`) | 6.7 s |
| collector host unresolvable, logs not pushed, idle | 4.0 s |
| collector host unresolvable, logs pushed, idle | 6.6 s |
| profiler on, Pyroscope host unresolvable, idle | 6.3 s |
| collector and Pyroscope unresolvable, logs not pushed, Redis frozen, one call in flight | 16.4 s |

So `terminationGracePeriodSeconds: 30` with a preStop sleep of up to 5 s leaves room; do not go below 25 s with that preStop.

## Scaling and replicas

The service is stateless and can be scaled. All state is in Redis, and `AddItem` is a non-atomic read-modify-write, so two concurrent adds for the same user can lose an update ([ADR 1](adr/0001-redis-cart-without-ttl.md)).

## Failure behaviour

| Failure | Behaviour |
|---|---|
| `REDIS_ADDR` unset or not parsable | one JSON error line (`startup failed`, without the string), exit 1 |
| Redis down at start | the process starts (lazy connection), health is `NOT_SERVING`, RPCs fail with `UNAVAILABLE` or `DEADLINE_EXCEEDED` until Redis is back; `Redis connection attempt failed` names the reason |
| Redis lost while running | `Redis connection lost` (warning), calls fail with `DEADLINE_EXCEEDED`; the client reconnects by itself (`Redis connection restored`) |
| Wrong password, untrusted certificate or wrong host name | as "Redis down at start"; the reason (`WRONGPASS`, `UntrustedRoot`, `RemoteCertificateNameMismatch`) is in the `stack` of `Redis connection attempt failed` |
| Redis slow | `DEADLINE_EXCEEDED` (`cart storage did not answer in time`) after `REDIS_TIMEOUT_MS` |
| Caller cancelled or its deadline passed | `CANCELLED` |
| Stored value cannot be parsed | `INTERNAL` (`internal error`) |
| Invalid input | `INVALID_ARGUMENT`, the message names the field and never echoes the value |
| Collector unreachable | the service keeps serving |

## Runbook

| Symptom | Check |
|---|---|
| Cart empty after adding | the frontend's cookies are `Secure` (HTTPS or `localhost` only), then Redis and the key (the raw `user_id`, no prefix) |
| `UNAVAILABLE cart storage unavailable` | the `Redis connection attempt failed` line and `REDIS_ADDR`; the Redis exception is in the server log and on the span |
| Lines of one visitor | filter on `session`, the first 8 hex characters of the SHA-256 of the user id (`printf %s "$id" \| sha256sum \| cut -c1-8`) |
| Many `DEADLINE_EXCEEDED` | Redis latency; `REDIS_TIMEOUT_MS` (50 to 30000, default 2000) |
| Carts never expire | by design, there is no TTL; wipe Redis to clear them |
| Process exits at start | `REDIS_ADDR` missing or not parsable (see the `startup failed` line) |

There is no dashboard or alert rule for this service in the repository yet (the dashboards are an open task).
