# Develop & test

## Checks and commands

Requirements: .NET 10 SDK (`global.json` asks for 10.0.100 and rolls forward; the host has 10.0.115), Docker for the image and the Redis integration test, Python 3.12 for the docs check. The commands below are the ones the shared pipeline (`platform-demo-workflows`, `service-ci-dotnet`) runs, so a failure can be reproduced without pushing. `Running locally` above has the run commands.

| Step | Command | Result on 2026-12-05 (host SDK 10.0.115) |
|---|---|---|
| Format | `dotnet tool restore && dotnet format --verify-no-changes --verbosity diagnostic` | exit 0 |
| Build | `CI=true dotnet build cartservice.sln --configuration Release /warnaserror` (locked restore) | 0 warnings, 0 errors |
| Unit tests | `CI=true dotnet test tests/cartservice.tests.csproj --configuration Release --filter "FullyQualifiedName!~Integration&FullyQualifiedName!~E2E"` | 191 passed |
| Integration tests | `REDIS_ADDR=<address>:6379 dotnet test tests/cartservice.tests.csproj` against a throwaway container | 197 passed, 5 skipped (the E2E tests) on each of: `redis:7-alpine`, `valkey:8.1.12-alpine`, Valkey with TLS and a password, a 3 node Valkey cluster with TLS and an ACL user (see below) |
| End-to-end tests | `GRPC_HOST=<address>:7070 dotnet test tests/cartservice.tests.csproj --filter FullyQualifiedName~E2E` against the built image | 5 passed |
| Vulnerable packages | `dotnet list src/cartservice.csproj package --vulnerable --include-transitive` | no vulnerable packages |
| Image | `docker build --platform linux/amd64 --build-arg SERVICE_VERSION=final-test --build-arg SERVICE_COMMIT=<sha> -t <tag> .` | built; user `10001:10001`, healthcheck healthy, with `--read-only`, exit 0 on stop |
| Image scan | `trivy image --severity CRITICAL,HIGH --exit-code 1 <tag>` (Trivy 0.76.0, database of 2026-12-04) | 0 findings |
| Secret scan | `gitleaks` through the pre-commit hook on each commit | passed |
| Workflow lint | `actionlint` | no findings |
| Docs | `mkdocs build --strict` (mkdocs 1.6.1 + mkdocs-techdocs-core 1.7.1) and `python3 -I tools/check-md-links.py .` from `platform-demo-workflows` | both passed (46 links, 0 broken) |
| Not run on 2026-12-05 | the pipeline's Semgrep job, the full gitleaks history scan, shellcheck (no shell script changed), the whole shop with `local/` (last run 2026-11-22, before these changes), anything on AWS | |

## Redis with TLS and cluster mode

The same integration tests cover a TLS server and a cluster; only the environment differs:

```bash
# TLS + password with a private CA; sslHost names the certificate when connecting by IP address
SSL_CERT_FILE=<ca.crt> REDIS_ADDR='<ip>:6379,ssl=true,sslHost=<name in the certificate>,password=<password>' \
  dotnet test tests/cartservice.tests.csproj
```

The local shop has a TLS Valkey with a password (`local/compose.secure.yaml` in the workspace, certificates from `local/secure/gen-secrets.sh`). For cluster mode, 2026-12-05: three `valkey/valkey:8.1.12-alpine` containers on a Docker network with `port 0`, `tls-port 6379`, `tls-cluster yes`, `cluster-enabled yes` and a certificate naming the configuration host, joined with `valkey-cli --tls --cluster create`. The cases and their results are in [ADR 4](adr/0004-redis-connection-tls-and-cluster-mode.md).

## Running locally

Requirements: .NET 10 SDK, Docker, a Redis, [`grpcurl`](https://github.com/fullstorydev/grpcurl).

```bash
# 1. Redis
docker run -d --name cart-redis -p 6379:6379 redis:7-alpine

# 2. run from source
cd src && REDIS_ADDR=localhost:6379 dotnet run

# or via Docker
docker build -t cart-service:local .
docker run --rm --network host -e REDIS_ADDR=localhost:6379 cart-service:local

# tests
dotnet test tests/cartservice.tests.csproj
```

### Manual gRPC testing (reflection is on)

```bash
grpcurl -plaintext -d '{"user_id":"u1","item":{"product_id":"OLJCESPC7Z","quantity":2}}' \
  localhost:7070 hipstershop.CartService/AddItem

grpcurl -plaintext -d '{"user_id":"u1"}' localhost:7070 hipstershop.CartService/GetCart
grpcurl -plaintext -d '{"user_id":"u1"}' localhost:7070 hipstershop.CartService/EmptyCart

grpcurl -plaintext localhost:7070 grpc.health.v1.Health/Check   # NOT_SERVING if Redis is down
```

## Project structure

```
├── src/
│   ├── Program.cs                 # DI, Redis cache, gRPC + reflection, JSON logs, OTel (traces/metrics/logs), endpoints
│   ├── JsonLog.cs, JsonLogFormatter.cs  # the one stdout log shape (OBS-30)
│   ├── SessionFingerprint.cs, RedactedException.cs  # no user id in logs and spans (ADR 5)
│   ├── ServiceIdentity.cs         # name, version chain, commit, environment, instance id
│   ├── TelemetryConfig.cs, TelemetryExtensions.cs  # OTLP on/off contract, resource, build_info, export deadlines
│   ├── HealthProbe.cs             # `cartservice healthcheck` (container HEALTHCHECK, TCP connect)
│   ├── ProfilingConfig.cs         # PYROSCOPE_ADDR rule as a function (the "starting" line); the entrypoint applies the same rule
│   ├── RequestIdInterceptor.cs    # x-request-id -> logging scope
│   ├── appsettings.json           # Kestrel endpoints (7070 h2); log level comes from LOG_LEVEL
│   ├── cartservice.csproj         # net10.0, TreatWarningsAsErrors, package refs
│   ├── protos/cart.proto          # service contract
│   ├── services/
│   │   ├── CartService.cs         # gRPC handlers
│   │   └── HealthCheckService.cs  # grpc.health.v1 implementation (pings Redis)
│   └── store/
│       ├── ICartStore.cs
│       ├── RedisSettings.cs       # REDIS_ADDR parsed once at startup
│       ├── RedisConnection.cs     # opens the connection, logs why it fails
│       └── RedisCartStore.cs      # IDistributedCache-backed store
├── container/entrypoint.sh        # image entrypoint: loads the Pyroscope .NET profiler only when PYROSCOPE_ADDR is valid
├── Dockerfile                     # sdk:10.0 builder + profiler stage -> aspnet:10.0 runtime
├── cartservice.sln
├── global.json / .editorconfig
└── tests/                         # unit tests, tests/Integration (Redis), tests/E2E (a running service, skipped when it is not reachable)
└── docs/                          # TechDocs pages (mkdocs.yml in the root), docs/adr/ = decisions
```
