# 4. One connection string for plain Redis, TLS and cluster mode

Status: accepted (2026-12-05).

## Context

The cluster setup replaces the in-cluster Redis with ElastiCache Serverless (engine Valkey): TLS is always on, every environment has its own user, and the client has to speak cluster mode. The service must still run against a plain Redis locally.

## Decision

Everything about the connection comes from `REDIS_ADDR`, a StackExchange.Redis configuration string, kept in a Secret when it holds a password: `host:6379,ssl=true,user=<user>,password=<password>`. There are no separate TLS, user, password or CA variables and no cluster switch: the client detects cluster mode itself.

The string is parsed once at startup (`RedisSettings`):

- a string that does not parse stops the service with an error that does not repeat it;
- `IncludeDetailInExceptions` is switched off, because the client otherwise writes the keys of commands (user ids) into its exception texts.

The cache client opens the connection through `RedisConnection`, which logs a failed attempt and a lost or restored connection. Without it a wrong password or an untrusted certificate only showed as `TaskCanceledException`, because the RPC deadline (2 s) ends the wait before the client gives up.

The certificate is verified by the runtime's defaults: the chain against the system trust store, the name against the host of `REDIS_ADDR` (also for the other nodes of a cluster, even when they announce IP addresses). A private CA is supplied with the standard OpenSSL variable `SSL_CERT_FILE` (a PEM file); the system certificate directory stays trusted. The service has no switch that skips verification.

## What was verified

On 2026-12-05 against `valkey/valkey:8.1.12-alpine` containers; details in [Develop & test](../development.md).

| Case | Result |
|---|---|
| TLS and password, private CA in `SSL_CERT_FILE` | works |
| No CA, another CA | refused (`UntrustedRoot`) |
| Host name not in the certificate | refused (`RemoteCertificateNameMismatch`) |
| Wrong password | refused (`WRONGPASS`) |
| Cluster mode, 3 primaries, TLS, an ACL user | works; carts on all three nodes; nodes announcing IP addresses and host names both tried |
| Commands sent | `HMGET` and `HMSET` on one key each, plus the client's own handshake (`AUTH`, `CLIENT`, `INFO`, `CLUSTER NODES`, `ECHO`, one `GET`); no `SCAN`, `KEYS`, `SELECT`, `MULTI` or scripts, so nothing spans hash slots |
| Health ping | `HMGET` of the key `health-ping` |
| `defaultDatabase=1` in cluster mode | fails: do not set a database |
| ACL user `+@read +@write +@connection -@dangerous +info +cluster\|nodes ~*` | works (`CONFIG GET` and `SUBSCRIBE` are denied and the client carries on) |
| The same without `+cluster\|nodes` | most commands fail (the client cannot learn the slot map) |

## Consequences

- No code is specific to AWS. ElastiCache certificates are issued by a public Amazon CA and the runtime image trusts the Amazon root certificates, so `SSL_CERT_FILE` should not be needed there. **Not verified against ElastiCache**, and neither is ElastiCache Serverless itself (its proxy, its ports, its access strings): that is a test in dev, with a primary plus replica setup as the fallback.
- The password must not contain a comma: the connection string is split at commas.
- `AddItem` stays a non-atomic read and write ([ADR 1](0001-redis-cart-without-ttl.md)).
