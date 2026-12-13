# Verifier test vectors

Each fixture is a published signature example from the provider, copied exactly, with its source URL and the date it was read. Verifier tests must pass these before any test HookR writes for itself, so a verifier cannot pass only by agreeing with its own mistakes.

`eng/ci/check_vectors.py` recomputes every fixture with an independent HMAC (Python standard library) in the `ci-tooling` CI job. A fixture whose expected value does not match its inputs fails CI.

## Fixtures

| Provider | Fixture | Kind | Source |
| --- | --- | --- | --- |
| GitHub | `github/docs-hello-world.json` | Official | [GitHub Docs, Validating webhook deliveries](https://docs.github.com/en/webhooks/using-webhooks/validating-webhook-deliveries) |
| Stripe | `stripe/stripe-dotnet-event-test-signature.json` | Official | [stripe-dotnet `EventUtilityTest.cs`](https://github.com/stripe/stripe-dotnet/blob/master/src/StripeTests/Services/Events/EventUtilityTest.cs) and its [body file](https://github.com/stripe/stripe-dotnet/blob/master/src/StripeTests/Resources/event_test_signature.json) |
| Slack | `slack/docs-slash-command.json` | Official | [Slack docs, Verifying requests from Slack](https://docs.slack.dev/authentication/verifying-requests-from-slack/), repeated in the [official Python SDK test](https://github.com/slackapi/python-slack-sdk/blob/main/tests/slack_sdk/signature/test_signature_verifier.py) |
| Standard Webhooks | `standard-webhooks/sign-known-answer.json` | Official | [Reference library test `test_sign_function`](https://github.com/standard-webhooks/standard-webhooks/blob/main/libraries/python/tests/test_webhooks.py) |
| Standard Webhooks | `standard-webhooks/binary-payload.json` | Official | Same file, `BINARY_PAYLOAD_SIGNATURE` |
| Generic HMAC | `generic-hmac/rfc4231-tc6.json` | Official | [RFC 4231](https://www.rfc-editor.org/rfc/rfc4231), section 4.7 |
| Generic HMAC | `generic-hmac/rfc4231-tc2.json` | Official | [RFC 4231](https://www.rfc-editor.org/rfc/rfc4231), section 4.3 |
| Shopify | `shopify/derived-from-github-docs.json` | Derived | [Shopify Dev Docs, Verify webhook deliveries](https://shopify.dev/docs/apps/build/webhooks/verify-deliveries) |

All sources were read on December 13, 2026.

## Gaps and how they are covered

- **Shopify** publishes the algorithm but no fixed example. Its fixture reuses GitHub's official vector, because both sign the raw body with HMAC-SHA256 and differ only in encoding (base64 instead of hex). The expected header is GitHub's published digest re-encoded, so it still anchors to a published value.
- **Stripe** publishes no fixed example in its docs. The vector comes from Stripe's own .NET SDK test suite.
- **Generic HMAC** is HookR's own scheme, so the primitive is anchored to RFC 4231. Two cross-checks belong in its tests: configured as `v0:{timestamp}:{body}` with prefix `v0=` and hex encoding, it must accept the Slack fixture; configured as `{body}` with prefix `sha256=` and hex encoding, it must accept the GitHub fixture.
- **Twilio and AWS SNS** arrive in v0.2.0 (M19). Add their fixtures in that milestone, from the provider's published examples only.

## Rules for adding a fixture

1. Copy the values exactly from a page the provider publishes: its docs, its official SDK tests, or a standard's reference library. Never compute a new "expected" value with HookR's code.
2. Record `source.url`, `source.publisher`, and `source.retrieved`. If the value is derived, set `kind` to `derived` and fill `derivedFrom` with the official value it comes from.
3. Put raw request bodies that must keep their exact bytes in a `bodies/` folder. `.gitattributes` stops line-ending conversion under `tests/fixtures/`.
4. Run `python3 eng/ci/check_vectors.py`. If you cannot make a published value verify, stop and ask; do not edit the value.

These files hold example secrets from public documentation, never real ones. `.gitleaks.toml` allows this folder and nothing else.
