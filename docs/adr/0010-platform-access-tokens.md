# 0010. Platform access tokens are HS256 JWTs issued by Identity

**Status:** Proposed
**Date:** 2026-12-31
**Card:** UC-007, UC-011 · **SAD:** §6, §7
**Owner:** علي

## Context

ADR-0006 says Identity issues a token carrying the tenant, the roles and the enabled modules, and ADR-0007 has the Gateway decide from those claims. Neither fixes the token format, the signing key or the lifetime, and UC-007 needs something to issue.

## Decision

Identity issues a JWT signed with HMAC-SHA256 and one configured key (`Jwt:SigningKey`, at least 32 bytes, no default). Claims: `sub`, `tenant_id`, `phone`, `role` (`owner` or `staff`) and one `modules` value per enabled module. Issuer `sme-identity`, audience `sme-platform`, lifetime 12 hours (`Jwt:LifetimeMinutes`). The same key, over a different input, hashes one-time codes.

## Options considered

- **HS256 shared key (implemented)** — one secret, no key publishing. Any service that can check a token can also issue one.
- **RS256 or ES256 key pair** — only Identity can issue; the Gateway needs the public key. A change in two places (issuer and validation).
- **Opaque token with lookup** — revocable, but costs a call per request, which ADR-0007 rules out.

## Consequences

- Until accepted, nothing outside Identity depends on the format. UC-011 should settle it before the Gateway validates tokens.
- No refresh token and no revocation; ADR-0006 asks for refreshable sessions, which is still to do.
- Changing the key signs everyone out and invalidates codes in flight.
