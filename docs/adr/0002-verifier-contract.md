# 2. Verifier contract

## Context

HookR verifies each inbound webhook before it stores anything (plan, Request flow, step 2). v0.1.0 ships six signature schemes: GitHub, Shopify, Stripe, Slack, Standard Webhooks, and Generic HMAC. They differ in headers, signed content, encoding, and whether they sign a timestamp, but they share one job: given the raw request and the source's secrets, say whether a secret produced the signature.

Two constraints shape the contract:

- **Rotation.** A source holds an ordered list of secrets, each with an optional expiry, and HookR records which secret matched (plan, Security, first bullet). Rotating a secret must not reject webhooks signed with the old one.
- **Request path.** Ingest verifies, writes the inbox and outbox in one transaction, and returns `202 Accepted`. Nothing slow may run on that path.

Cards M2-02 to M2-06 each implement one scheme against this contract, so it must be settled before they start.

## Decision

`HookR.Core.Verification` holds the contract; `HookR.Verifiers` holds the implementations and shared HMAC helpers.

```csharp
public interface IWebhookVerifier
{
    string Scheme { get; }  // "github", "shopify", "stripe", "slack", "standard-webhooks", "generic-hmac"
    VerificationResult Verify(WebhookRequest request, IReadOnlyList<SigningSecret> secrets);
}

public sealed record WebhookRequest(
    ReadOnlyMemory<byte> Body,
    IReadOnlyDictionary<string, string> Headers,  // built with StringComparer.OrdinalIgnoreCase
    Uri? RequestUri);

public sealed record SigningSecret(ReadOnlyMemory<byte> Key, DateTimeOffset? ExpiresAt)
{
    public bool IsUsableAt(DateTimeOffset now);  // no expiry, or expiry after now
}

public sealed record VerificationResult(
    bool IsValid,
    VerificationFailure? Failure,
    int? MatchedSecretIndex,      // feeds the "which secret matched" metric
    DateTimeOffset? SignedAt)     // the provider's signed timestamp, when it signs one
{
    public static VerificationResult Valid(int matchedSecretIndex, DateTimeOffset? signedAt = null);
    public static VerificationResult Failed(VerificationFailure failure, DateTimeOffset? signedAt = null);
}

public enum VerificationFailure
{
    MissingSignature, MalformedSignature, SignatureMismatch,
    MissingTimestamp, MalformedTimestamp, TimestampOutsideTolerance,
    NoUsableSecret
}
```

Behavior every verifier follows:

1. Secrets are tried in order. A secret whose `ExpiresAt` is at or before now, from the injected `TimeProvider`, is skipped. An empty list, or a list where every secret has expired, gives `NoUsableSecret`.
2. A verifier reads only the raw body bytes and never decodes them as text.
3. Signatures are compared with `CryptographicOperations.FixedTimeEquals` on decoded bytes. A signature that does not decode (bad hex, bad base64, wrong length) is `MalformedSignature`; one that decodes but matches no secret is `SignatureMismatch`.
4. A verifier never throws for malformed input. A malformed request is a failed result.
5. A verifier logs nothing. Logging belongs to the ingest pipeline, which never logs bodies, secrets, or signatures.

`HmacSignature` in `HookR.Verifiers` gives every HMAC scheme the same primitives: compute a MAC over a prefix and the body without copying the body, compare in constant time, and decode hex or base64 to an exact digest length, returning false instead of throwing.

The `Valid` and `Failed` factories and `SigningSecret.IsUsableAt` are additions to the card's starting point. They keep the result's invariants (a valid result has no failure; a failure has no matched secret) and the expiry rule in one place each, instead of in six verifiers.

## Status

Accepted. Jeff merged the pull request for card M2-01 (hookr PR 6) on December 13, 2026.

## Consequences

- Each verifier is a small, synchronous, pure function of its inputs and the clock, tested against published vectors with a fake clock.
- The pipeline owns secret loading, caching, and rotation; a verifier stays unaware of where secrets live. Secret stores (configuration, AWS Secrets Manager) change without touching verifiers.
- Which secret matched is available on every valid result, so the rotation metric needs no change to verifiers.
- The failure reasons are internal. The ingest route answers every failure with the same `401`, so a caller learns nothing about why.

### Rejected

- **An async interface** (`ValueTask<VerificationResult> VerifyAsync`). Verification is CPU-only work over bytes already in memory. An async signature would invite I/O, such as fetching a secret per request, onto the request path, and would add a state machine for no benefit. If a future scheme needs I/O (fetching a provider's public key), its keys are loaded and cached outside the verifier and passed in.
- **Verifiers that read secrets themselves** (injecting a secret store into each verifier). That couples six classes to storage, puts I/O on the hot path, and makes rotation and the matched-secret metric each verifier's problem. Passing the ordered list in keeps verifiers pure and testable with fixtures alone.
- **Throwing on malformed input.** A malformed signature is an expected attacker input, not an exceptional condition. Exceptions cost more and risk an unhandled path that leaks detail.
- **A `bool` result.** The pipeline needs the failure reason for metrics and the matched secret for rotation, so a bare `bool` is not enough.
