# `$validate` implementation note

This note describes how the structural `$validate` operation is implemented, for
contributors. For the caller-facing contract, see the
[`$validate` operation reference](../user/operations/validate.md). The
implementation lives in
`src/FhirStore.CommonVersioned/Operations/OpValidate.cs`.

## Cached, version-correct `ModelInspector`

Validation needs a Firely `ModelInspector` for the *correct FHIR version*. Because
`OpValidate` is compiled once per version (see [Architecture](architecture.md)),
it resolves the inspector from the version-specific model assembly:

- A `static readonly ModelInspector? _inspector` is initialized once via
  `ModelInfo.ModelInspector`.
- `typeof(Patient).Assembly` resolves to the concrete version-specific Firely
  model DLL (`Hl7.Fhir.R4` / `R4B` / `R5`), **not** `Hl7.Fhir.Base`, so the
  inspector reports the right FHIR version.

The initialization is wrapped in a helper that **swallows** the (very unlikely)
init failure, logs once to `stderr`, and leaves the field `null` — rather than
letting a `TypeInitializationException` make the entire FHIR type unreachable.

## Guards and target resolution

The existing shared dispatchers (`DoSystemOperation`, `DoTypeOperation`, and
`DoInstanceOperation`) reject **GET `$validate` only** after their existing
operation, level, resource-type, and instance-existence guards succeed. The
check is before `SourceObject` handling, `SourceContent` parsing, interaction
hooks, and `OpValidate.DoOperation`. Even a non-FHIR `SourceObject` or malformed
raw GET body is therefore rejected by the method guard, not with 415.

The dispatcher returns `false`, **405 Method Not Allowed**, no `Resource`,
and exactly one OperationOutcome issue:

- severity: `error`
- code: `not-supported`
- diagnostic: `$validate only supports POST; GET is not allowed.`

It calls `BuildOutcomeForRequest` with explicit
`OperationOutcome.IssueType.NotSupported`; the builder's default `exception`
code is not this contract. The existing operation wrappers serialize the
Outcome and leave `SerializedResource` empty. No Common response fields were
added.

The three HTTP GET operation actions retain their earlier tenant/resource
and authorization checks. Only after store dispatch reports this `$validate`
405 do they set `HeaderNames.Allow` to exactly `POST`, then call the normal
`AddFhirResponse`. Negotiated FHIR JSON/XML is preserved. Default,
`return=representation`, and `return=OperationOutcome` select the error
Outcome; `return=minimal` still selects an empty body but retains `Allow: POST`.
The GET actions still do not read request bodies.

Earlier rejections are not replaced by 405: an unauthorized HTTP request
remains 401, a missing instance remains 404 even with a supplied body, and
unknown operations, unsupported resource types, and missing HTTP tenants
retain their boundary-specific errors. In particular, HTTP early
tenant/resource errors remain plain text rather than invented FHIR outcomes.
An unsupported type URL is not a route for generic direct dispatch (501);
the explicit type/instance operation wrappers retain their resource-type
404 guard. The one exception is a type-level invocation of an operation defined
for every resource type (see "Type-level invocation on store-less types"
below): `GET /Parameters/$validate` reaches the method guard and is 405.

This is the approved O1 repair of a **pre-existing POST-only contract defect**,
not an SDK6-origin regression or evidence that 405 was historical behavior.
It does not enforce `AllowGet`/`AllowPost` generically or change other
operations. The existing PATCH boundary is also unchanged: HTTP routing
returns 405 with an empty body and GET/POST Allow values, while generic
direct dispatch returns 501.

For **POST**, target resolution and structural validation are unchanged.
`DoOperation` resolves the validation target in priority order — `Parameters`
body `resource` parameter → bare body resource → instance focus — and returns
**422** with an `error`/`invalid` outcome when none is present.

If `_inspector` is `null` (the startup init failed), the operation returns a
clear **500** `OperationOutcome` instead of throwing.

The URL and the body's wire type are different concerns. Use the system
(`/$validate`), type (`/Patient/$validate`, for example), or instance
(`/Patient/{id}/$validate`) routes. Each accepts a Parameters **body**.

## Type-level invocation on store-less types

`$validate`'s OperationDefinition (`Resource-validate`) applies to every
resource type, so `POST [base]/Parameters/$validate` is a valid type-level
invocation even though Parameters (like OperationOutcome and
SubscriptionStatus) has no REST resource store. `IFhirStore.SupportsTypeOperation`
(used by the GET/POST type-operation controller actions) and
`DoTypeOperation` accept a resource type without a store when the operation
allows type-level execution, declares no resource restriction
(`SupportedResources` is empty), and the type is a concrete resource type of
the tenant's FHIR version. The operation then runs with a `null` resource
store. Today `$validate` is the only operation that qualifies.

This is scoped to that dispatch only: CRUD, search, instance-level
operations, and operations restricted to specific resource types still
return 404 for Parameters. Generic direct dispatch from a URL
(`FhirRequestContext` URL parsing) is unchanged and still only routes types
that have a store (501 otherwise). The Parameters URL is not a body-unwrapping
shortcut: the body is resolved exactly as on any other route, so
`/Parameters/$validate` validates the `resource` parameter of a Parameters
wrapper (which may itself be a Parameters resource).

## POST parsing before validation

For POST, the three operation dispatchers (`DoSystemOperation`,
`DoTypeOperation`, and `DoInstanceOperation`) parse `$validate` bodies with
`ValidationParsing.TryDeserializeForValidation`. It uses the same
`BACKWARDSCOMPATIBLE` deserializers as ordinary parsing, but through the SDK's
`TryDeserializeResource` API: the partial instance is kept and every parse
issue (`CodedException`, normally `ExtendedCodedException`) is attached to it
as a `ValidationParseIssues` annotation. Other operations and
create/update/exchange parsing are unchanged.

An earlier version parsed `$validate` bodies with the SDK `OSTRICH` (lenient)
deserializer. That silently dropped content the POCO cannot hold — for
example `"active": {"id": "1"}` (an object where a primitive belongs), an
object item in `given`, or a `_given` object paired with a `given` array — so
the validator never saw it and returned "All OK". The SDK `NOOVERFLOW` preset
behaves the same way for these shapes, so it is not used either.

`OpValidate` reports the parse issues together with the structural
validator's issues (see "Issue assembly" below).

### Alignment-only nulls in repeating primitives (JSON)

Before parsing, `ValidationParsing.RemoveAlignmentOnlyNulls` drops trailing
positions of a repeating primitive that are null in both the value array and
the `_name` array, and then drops a `_name` array that contains only nulls.
R4 JSON (json.html, "JSON representation of primitive elements") says: "JSON
null values are used to fill out both arrays so that the id and/or extension
are aligned with the matching value in the first array." A position that is
null in both arrays is filler that describes no element. Without this pass,
the SDK turns that filler into a null list entry (PVAL104), or rejects an
all-null `_name` array (JSON125). Positions with content in either array are
never touched. A null in a value array that has no `_name` array is not
alignment, so it is still reported. An array that is null at every position
of both arrays is left for the parser to report.

Malformed POST JSON or XML is a separate pre-operation rejection: the dispatcher
returns **415** with an `error`/`invalid` outcome when no resource can be
parsed. This is not the validator's 200-with-issues result. A bodyless POST
system/type invocation or a parseable POST Parameters body with no target is
**422**. At an existing instance, the same no-target body falls back to the
stored focus; a missing URL instance is rejected by instance dispatch as
**404** before validation.

## "Validation issues are 200, not 4xx"

This is a deliberate design decision following FHIR convention: once a parseable
target exists, validation results are conveyed through `OperationOutcome`
**issues**, not through HTTP status. So both success and validation *failures*
return **200**. Success is reported as a single `information` "All OK" issue. The
accepted-but-ignored `mode` / `profile` parameters are surfaced as additional
`information` issues appended to the same outcome.

The validation call is:

```csharp
target.Validate(_inspector, NarrativeValidationKind.FhirXhtml, validator: null, validateRecursively: true);
```

## Issue assembly

`ValidationIssues.Collect` builds the outcome's issues from three sources,
de-duplicated by (error code, expression). This matters because the
deserializer also runs the SDK's PVAL checks, so the same PVAL issue often
arrives from both parsing and `Validate()`:

1. **Parse issues** from the body annotation. They are used only when the
   target came from the body, either directly or as the wrapped `resource`
   parameter. Paths are re-rooted at the target: for example
   `Parameters.parameter[0].resource.active` becomes `Patient.active`, and the
   deserializer's `$this` becomes the root type. Array-level JSON issues
   (JSON121 empty array, JSON125 all-null array) are reported with a trailing
   index that matches no entry, so the index is removed and the issue points at
   the array itself (`Patient.name`).
2. **Validator issues** from `CodedValidationException`: severity, code,
   diagnostics, and an `expression` from `InstancePath` (or `MemberName`).
3. **Shape checks** that the POCO validator does not make:
   - Null entries in a repeating element are reported **per entry**
     (`Patient.name[0]`). The SDK's list-level PVAL104 issue for the same list
     is suppressed.
   - **ele-1** (`hasValue() or (children().count() > id.count())`): an element
     with only an `id` and no value, extension, or other child is an error, as
     in `"given": [null, "x"], "_given": [{"id": "a"}, null]`, which is invalid
     at `Patient.name[0].given[0]`.

   A shape issue at the same expression as a parse issue is not repeated.

Expressions are FHIRPath. Each choice-type (`value[x]`-style) element is typed
from the instance, for parse and validator issues alike: for example
`Parameters.parameter[0].value.ofType(boolean)` or
`Observation.value.ofType(Quantity).value`. A segment that cannot be resolved
on the partial instance (unknown or dropped content) is kept as reported.

The SDK-independent compatibility tests pin issue count, severity, code, and
offending element relationships. Because of the de-duplication above, those
counts are unchanged now that parse issues are included. The synthetic missing Observation.code
expects `error`/`required`; an invalid boolean and non-FHIR XHTML narrative
expect `error`/`value`. These mappings correspond to SDK 6.2.1's
`CodedValidationException` definitions (PVAL105/102, PVAL123/124, and PVAL115),
not expectations generated by parsing a response. Vendor diagnostic prose
is required to be nonempty, not byte-for-byte fixed. Candle's "All OK",
ignored-parameter notes, and no-target message remain exact expectations.

The inspector-init catch/null guard and its `error`/`exception` 500 mapping
remain unchanged. Tests do not mutate its static readonly inspector or add a
failure-injection API; the synthetic corpus does not claim to execute an
actual inspector initialization failure.

## Follow-up

This is a v1 **structural** validator. Profile, terminology (binding), and
slicing validation are out of scope and are tracked as a follow-up in
`scratch/0601-01/plan.md`.

## See also

- [`$validate` operation reference](../user/operations/validate.md)
- [Operations and hooks](operations-and-hooks.md)
