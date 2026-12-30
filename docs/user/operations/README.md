# Operations

fhir-candle exposes a set of FHIR operations. Each page below documents an
operation by its **code**, covering scope, invocation levels, parameters,
response semantics, and worked examples.

## General operations

- [`$validate`](validate.md) — structural validation of a resource.
- [`$convert`](convert.md) — parse and re-serialize a resource (format
  conversion via content negotiation).
- [`$test-if-fhir`](test-if-fhir.md) — report whether a payload is parseable
  FHIR.
- [`$feature-query`](feature-query.md) — query the server's supported capability
  features.

## Digital signatures (test only)

- [`$sign`](../digital-signatures.md#scenario-1-signed-bundle) — sign a `Bundle`
  or package and sign a canonical resource.
- [`$counter-sign`](../digital-signatures.md#scenario-2-counter-signature) —
  counter-sign the last signature in a `Bundle`.
- [`$sign` and `$counter-sign` with `format=jades`](../digital-signatures.md#native-jades)
  — native JAdES signatures, counter-signatures, and test time-stamps, for JSON
  Bundles only.
- [`$verify`](../digital-signatures.md#reading-verify-output) — check embedded
  signatures and time-stamps for integrity, not trust.

## Store management

- [`$reset-store`](reset-store.md) — delete all non-protected resources.

## Subscriptions

- [`$status`](status.md) — current status of one or more `Subscription`
  resources.
- [`$events`](events.md) — fetch prior notification events for a `Subscription`.
- [`$subscription-hook`](subscription-hook.md) — receive an incoming
  notification `Bundle` (notification sink).

See also the [Subscriptions reference implementation](../subscriptions-ri.md).
