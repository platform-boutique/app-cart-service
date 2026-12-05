# 5. Logs and spans carry a session fingerprint, never the user id

Status: accepted (decided 2026-12-04).

## Context

For an anonymous visitor `user_id` is the value of the session cookie, which the frontend treats as a credential, and it is the Redis key of the cart. cart-service logged it on every call, also pushed it as a log attribute, and the Redis client could put it into exception texts. The service cannot tell a session id from an account id.

## Decision

Every value of `user_id` is logged as `session`: the first 8 hex characters of its SHA-256, the same as the frontend and checkout-service, so the lines of one visitor still join across services. Exception texts of the Redis client carry no keys ([ADR 4](0004-redis-connection-tls-and-cluster-mode.md)), and an exception text that still names the user id is rewritten before it is logged or added to a span.

## Consequences

- A log line cannot be turned back into a cart key. To find the lines of a known session, compute its fingerprint.
- Two ids can share a fingerprint (32 bits); it is a correlation hint, not an identity.
- The cart itself, in Redis and in the gRPC messages, still carries the user id.
