# 10. Admin sign-in

## Context

The admin API can replay events, requeue dead letters, and, in later cards, decide where every event goes. Until now it answered `401` to everyone, because nothing could check who was calling.

The portfolio plan settles the kind of sign-in: a bearer token (JWT) from any OpenID Connect issuer that the deployment names, with seven scopes. It left open where the keys that check a token come from. Jeff decided that on January 2, 2027: HookR trusts one issuer, and fetches the keys from the address that issuer publishes.

## Decision

### 1. One issuer, named in configuration

| Setting | Required | Meaning |
| --- | --- | --- |
| `HookR:Admin:Issuer` | With `Audience` | The issuer, written exactly as its tokens write it in `iss`. `https` only. |
| `HookR:Admin:Audience` | With `Issuer` | The audience a token must name in `aud`. |

- With neither, every admin route answers `401`, and startup logs one warning.
- With only one, or with an issuer that isn't a plain `https` address, startup fails.

HookR reads `{Issuer}/.well-known/openid-configuration`, and then the keys from the address in that document. Both must be `https`. It keeps the keys, reads them again from time to time, and reads them early when a token names a key it doesn't know.

These two settings are the only way in. ASP.NET Core also reads bearer settings from `Authentication:Schemes`, and by default it accepts the issuer that the key document names. HookR replaces both, so neither can add an issuer or a key.

### 2. What makes a token valid

| Check | Rule |
| --- | --- |
| Signature | `RS256`, `PS256`, or `ES256`, with one of the issuer's keys. A key, a certificate, or a key address inside the token is ignored. |
| Issuer | Exactly the configured text, slash included |
| Audience | Exactly the configured text, slash included |
| Lifetime | `exp` is required, and `nbf` counts when it is there. One minute of slack, on the injected `TimeProvider`. |

Every failure gets the same `401`, and the answer doesn't say why.

### 3. Scopes

| Scope | Allows |
| --- | --- |
| `events:read` | Reading events, deliveries, dead letters, and statistics |
| `events:replay` | Replaying events and requeuing dead letters |
| `subscriptions:read` | Reading subscriptions |
| `subscriptions:write` | Creating, changing, and deleting subscriptions |
| `data:erase` | Erasing one subject's stored data |
| `audit:read` | Reading the audit log |
| `events:rebuild` | Replaying with new idempotency keys |

A token carries them in `scope` or in `scp`, as one text with spaces or as a list. Names match exactly. No scope includes another.

Each scope has its own policy, and each route names one. A valid token without the route's scope gets `403`. A test lists every route under `/api/v1` and fails if one has no scope. Today's two routes, replay and requeue, need `events:replay`. The other scopes wait for their routes.

### 4. Logging

Each call to an admin route logs the method, the route, the answer, and the token's `sub`. The `sub` comes only from a token that passed every check, because a refused token can claim to be anyone. The token is never logged.

### Rejected

- **Keys listed in configuration.** Sign-in would need no outbound call, but each key change at the issuer would need a deployment here, and a missed one locks everyone out. This is the choice to make if HookR may make no outbound call.
- **Several issuers.** Each one is another party that can let someone in, and nothing needs a second one yet.
- **Reading the issuer or a key address from the token.** Anyone can then write a token that names their own keys.
- **API keys kept by HookR.** HookR would have to store, rotate, and revoke them. An issuer already does.
- **Saying in the answer why a token failed.** It helps someone guessing more than it helps an operator, who can read the issuer's settings.

## Status

Accepted.

## Consequences

- **HookR calls the issuer.** The network must allow it. If the keys can't be read, no token is accepted, and every admin route answers `401` until they can. Receiving and delivering webhooks doesn't depend on it.
- **The issuer decides who gets which scope.** HookR keeps no list of users, and a token that leaked works until it expires. Keep lifetimes short.
- **The issuer has to add the scopes to its tokens.** A token without them signs in and gets `403` everywhere.
- **A key the issuer withdrew is accepted until HookR next reads the keys.** ASP.NET Core does that every 12 hours by default.
- **`events:read` will show stored events.** They can hold personal data, so give it as carefully as the write scopes.
- **The log of admin calls isn't the audit log.** That comes with its own card, and it can't be changed afterwards.
- **Rate limits aren't part of this.** Nothing slows down someone who keeps guessing.
