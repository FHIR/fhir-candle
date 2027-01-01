* Work in Progress
  * **Dependencies and UI** Updated Firely SDK to 6.10.0, Fluent UI to 5.2.0, MailKit to 5.2.1, MCP to 2.5.0, and OpenTelemetry to 1.22.0. The resource picker, resource list, task table, and store tiles use the new Fluent UI grid sorting API and keep their previous default order.
  * **Digital signatures (test only):** added `$sign`, `$counter-sign`, and `$verify` on R4, R4B, and R5 for the January 2027 Connectathon track. `$sign` accepts a Bundle or a single `StructureDefinition`, `ValueSet`, or `CodeSystem`, and embeds JSON (JWS) or XML signatures in a `Provenance`. `$verify` checks integrity only and always reports `trusted: false`. See [digital signatures](docs/user/digital-signatures.md).
  * **Native JAdES (test only):** `format=jades` signs and counter-signs JSON Bundles, not single canonical resources, and preserves exact number text. `timestamp=true` time-stamps the new signature; `timestamp=only` on `$counter-sign` time-stamps the existing one. `$verify` reports signer, commitment, and time-stamp details; `identityMatch` is informational and does not affect `valid`. JAdES cannot be added to a Bundle that already has JSON or XML signatures over it, or the reverse. See [native JAdES](docs/user/digital-signatures.md#native-jades).

* v2026.1210.1315
  * **Validation:** `POST [base]/Parameters/$validate` is supported; other Parameters interactions remain `404`. `$validate` again reports JSON objects or arrays where a primitive belongs, which had been silently dropped since the SDK 6 migration. Issue expressions use FHIRPath `ofType()` for choice elements, e.g. `Parameters.parameter[0].value.ofType(boolean)`, and empty arrays and null entries point at the offending element. Null filler in `_x` arrays aligned with values is accepted, and an element with only an `id` fails ele-1. Temporal literals reject hour `24` and time without seconds, and accept leap seconds (`:60`) and more than nine fractional digits. Empty `base64Binary` is rejected. See [`$validate`](docs/user/operations/validate.md).
  * **Search:** date searches use the full implicit range of stored values. A `Period.end` or `Timing` event covers its whole precision (for example `2028-06` runs to the end of June). `Timing` merges events with `repeat.boundsPeriod`. A fractional-second value spans only its own precision (`.999` is one millisecond wide), and digits beyond tick resolution are truncated instead of rounded.
  * **Strict mode:** under `--strict`, a PUT whose body id is missing or differs from the URL id returns `400`, as the FHIR update rules require. The default still rejects a mismatch with `422`. See [strict mode](docs/user/strict-mode.md).

* v2026.1124.1345
  * **Runtime:** the tool targets .NET 10 and 11; .NET 8 and 9 are no longer supported. Building from source requires the .NET 11 SDK. Both container variants use .NET 11.
  * **Search:** type, system, and compartment searches page caller-visible matches with `_count` and `_offset`. Follow the `next` link with GET, including after a form POST. Totals and page boundaries exclude included resources. Fixed composite AND filters, decimal `ap` comparisons, and date ranges at UTC limits; reverse-chain searches reuse results within a type search.
  * **SMART:** reads, searches, and includes respect the issued grant and selected patient. Backend `system/` grants retain their requested actions; access tokens are tenant-specific and old tokens stop working after refresh. The FHIR Contents viewer now separates admin inspection without sign-in from the SMART caller's view.
  * **Bundles and validation:** transactions check entry permissions and required write bodies before execution, including in nested Bundles. This is not general rollback; batch entries still have independent outcomes. GET on an otherwise valid `$validate` route now returns `405` with `Allow: POST`.
  * **Storage:** `--max-resources` evicts the oldest eligible resource at insertion rather than on a timer. PUT preserves the reason for rejection; identifier lookups and stored ValueSet membership track successful mutations.
  * **Subscriptions:** delivery checks the current subscription revision, status, and UTC deadline. Trigger interaction filters apply before FHIRPath evaluation. `$events` replays retained events and accepts partial POST parameters; received-notification receipts expire after ten minutes.
  * **Subscriptions UI:** the tour now requests ten minutes from the time you post and uses the server-assigned subscription ID to show the received handshake Bundle. The tour and notification viewers no longer need an external input-mask script. The unfinished HTI-2 page is no longer listed or routable; the subscriptions tour remains available.
  * **Notifications:** delivery uses bounded per-tenant queues and a server-wide worker limit. A full queue refuses new notifications. Zulip operator credentials are restricted to the configured HTTPS site; subscriptions using another site must supply their own credentials. See [delivery limits and Zulip configuration](docs/user/subscriptions-ri.md).
  * **Package loading:** `fhir-pkg-lib` replaces `Firely.Fhir.Packages`. Automatic `latest` selection uses semantic version precedence across registries. Archive imports have configurable limits, and automatic selection refuses cache entries with conflicting version casing. See [loading initial data](docs/user/loading-data.md).
  * **CLI and UI:** omitted tenant options preserve external configuration. The executable reports argument and host failures through its exit status. The Fluent UI 5 migration retains existing theme preferences. Breadcrumbs and dark-mode links are easier to read, the navigation drawer no longer fills the screen, and the resource editor follows light/dark changes without reloading. Refresh and SMART caller controls now sit beside the resource format selector.
  * **Dependencies and tooling:** updated Firely SDK to 6.9.0 (R4/R4B/R5; R6 remains test-only), Fluent UI to 5.1.0, MailKit to 5.0.0, System.CommandLine to 3.0.0, MCP to 2.4.0, and OpenTelemetry to 1.21.0. Added a cross-version compatibility corpus and a [reproducible performance comparison](docs/technical/performance-comparison.md).
  * **Releases:** a published `v<version>` GitHub Release qualifies one tool package against the tagged source before NuGet trusted publishing and versioned standard/minimal container publication. Manual runs validate without publishing. See the [release process](docs/technical/releasing.md).

* v2026.708.1348 — PR #65
  * Fixed: type-level delete now requires search criteria.
  * Fixed: conditional update is gated on interaction (control-only requests are rejected).
  * Fixed: a control-only query on POST create is treated as a normal create.
  * Fixed: parse-lock on control-only writes (see issue #62).
  * Updated NuGet Dependencies

* v2026.623.2024 — PR #60
  * Added `--strict` mode (opt-in, default off):
    * per-tenant rule registry with rule composition and startup warnings;
    * `Prefer: handling=strict` search enforcement (`400` on unknown/malformed parameters);
    * POST/PUT resource-id semantics (client-id, regex validation, on-missing behavior) and PUT empty-body-id enforcement;
    * `CapabilityStatement` `url`/`fhirVersion` pinned under strict.
  * Added the `$validate` operation (target precedence, `mode`/`profile` handling, initialization guard).
  * Fixed — search: token `:not` now matches resources missing the element; default string search is accent-insensitive; spec-correct FHIR date-prefix interval semantics with a precision-aware `ap` window; `:missing=true` no longer crashes on date parameters.
  * Fixed — storage: POST always assigns a server id and PUT enforces URL/body id match; POST id-assignment now keys on the HTTP method.
  * Changed: documentation overhaul — new `docs/` tree (user, technical/architecture, operations, `$validate`, strict) with the README trimmed to a quick-start; search string-fold values are now cached (performance).
  * Dependencies: routine dependency updates.

* v2026.528.2036 — PR #58
  * Fixed: repeated query parameters are preserved, restoring correct AND semantics.
  * Fixed: create-failure outcomes and details are surfaced from storage.
  * Fixed: the subscription hook propagates bundle-create failure, and operation dispatchers honor `opResponse.StatusCode`.
  * Fixed issue #40: broken link to the subscriptions backport IG.
  * Dependencies: routine dependency updates.

* v2026.527.1737 — PR #52 (@zidad)
  * Fixed: omit empty `location`/`etag` from `Bundle.entry.response`.

* v2026.526.2054 — PR #50 (@berkant-k)
  * Fixed: `ResourceStore` now distinguishes and reports create (`201 Created`) vs update (`200 OK`) outcomes correctly.

* v2026.415.1643
  * Fix issue #46: Regression caused by CLI directory handling (docker images failing to find FHIR directory)
  * Fix issue #47: Regression caused by SDK 6.x migration (Search sort not working)

* v2026.414.2234
  * Added initial support for Model Context Protocol (MCP), currently focused on use to build FHIR Search requests.
  * Added implementation of a system-level `$reset-store` operation. The operation will delete all non-protected resources, but can optionally retain all conformance resources.
  * Added explicit tracking of `affectsState` for operations.
  * Updated to FHIR SDK v6 series
  * Added stubs for FHIR R6 support (not yet functional).
  * Fix issue #21: Conditional Updates using POST not PUT
  * Fix issue #43: Conditional Update Should be Supported
  * Added `net10.0` target framework
  * Updated NuGet Dependencies
    * `[net10.0]`
        * `Microsoft.AspNetCore.Components.Web                      10.0.6`
        * `Microsoft.Extensions.Configuration                       10.0.6`
        * `Microsoft.Extensions.Configuration.EnvironmentVariables  10.0.6`
        * `Microsoft.Extensions.Configuration.Json                  10.0.6`
        * `Microsoft.Extensions.Hosting.Abstractions                10.0.6`
    * `[net9.0]`
        * `BlazorMonaco                                             3.3.0  -> 3.4.0`
        * `Firely.Fhir.Packages                                     4.9.0 -> 5.0.2`
        * `Hl7.Fhir.R4                                              5.11.4 -> 6.1.1`
        * `Hl7.Fhir.R4B                                             5.11.4 -> 6.1.1`
        * `Hl7.Fhir.R5                                              5.11.4 -> 6.1.1`
        * `MailKit                                                  4.11.0 -> 4.15.1`
        * `Microsoft.AspNetCore.Components.Web                      9.0.3 -> 9.0.15`
        * `Microsoft.Extensions.Configuration                       9.0.3 -> 10.0.6`
        * `Microsoft.Extensions.Configuration.EnvironmentVariables  9.0.3 -> 10.0.6`
        * `Microsoft.Extensions.Configuration.Json                  9.0.3 -> 10.0.6`
        * `Microsoft.Extensions.Hosting.Abstractions                9.0.3 -> 10.0.6`
        * `Microsoft.FluentUI.AspNetCore.Components                 4.11.7 -> 4.14.0`
        * `Microsoft.FluentUI.AspNetCore.Components.Emoji           4.11.7 -> 4.14.0`
        * `Microsoft.FluentUI.AspNetCore.Components.Icons           4.11.7 -> 4.14.0`
        * `ModelContextProtocol                                     0.2.0-preview.2 -> 1.2.0`
        * `ModelContextProtocol.AspNetCore                          0.2.0-preview.2 -> 1.2.0`
        * `OpenTelemetry                                            1.11.2 -> 1.15.2`
        * `OpenTelemetry.Exporter.Console                           1.11.2 -> 1.15.2`
        * `OpenTelemetry.Exporter.OpenTelemetryProtocol             1.11.2 -> 1.15.2`
        * `OpenTelemetry.Extensions.Hosting                         1.11.2 -> 1.15.2`
        * `OpenTelemetry.Instrumentation.AspNetCore                 1.11.1 -> 1.15.1`
        * `System.CommandLine                                       2.0.0-beta4.22272.1 -> 2.0.6`
        * `System.CommandLine.NamingConventionBinder                2.0.0-beta4.22272.1 -> 2.0.0-beta5.25306.1`
    * `[net8.0]`
        * `BlazorMonaco                                             3.3.0  -> 3.4.0`
        * `Firely.Fhir.Packages                                     4.9.0 -> 5.0.2`
        * `Hl7.Fhir.R4                                              5.11.4 -> 6.1.1`
        * `Hl7.Fhir.R4B                                             5.11.4 -> 6.1.1`
        * `Hl7.Fhir.R5                                              5.11.4 -> 6.1.1`
        * `MailKit                                                  4.11.0 -> 4.15.1`
        * `Microsoft.AspNetCore.Components.Web                      8.0.14 -> 8.0.26`
        * `Microsoft.Extensions.Configuration                       8.0.14 -> 10.0.6`
        * `Microsoft.Extensions.Configuration.EnvironmentVariables  8.0.14 -> 10.0.6`
        * `Microsoft.Extensions.Configuration.Json                  8.0.14 -> 10.0.6`
        * `Microsoft.Extensions.Hosting.Abstractions                8.0.14 -> 10.0.6`
        * `Microsoft.FluentUI.AspNetCore.Components                 4.11.7 -> 4.14.0`
        * `Microsoft.FluentUI.AspNetCore.Components.Emoji           4.11.7 -> 4.14.0`
        * `Microsoft.FluentUI.AspNetCore.Components.Icons           4.11.7 -> 4.14.0`
        * `ModelContextProtocol                                     0.2.0-preview.2 -> 1.2.0`
        * `ModelContextProtocol.AspNetCore                          0.2.0-preview.2 -> 1.2.0`
        * `OpenTelemetry                                            1.11.2 -> 1.15.2`
        * `OpenTelemetry.Exporter.Console                           1.11.2 -> 1.15.2`
        * `OpenTelemetry.Exporter.OpenTelemetryProtocol             1.11.2 -> 1.15.2`
        * `OpenTelemetry.Extensions.Hosting                         1.11.2 -> 1.15.2`
        * `OpenTelemetry.Instrumentation.AspNetCore                 1.11.1 -> 1.15.1`
        * `System.CommandLine                                       2.0.0-beta4.22272.1 -> 2.0.6`
        * `System.CommandLine.NamingConventionBinder                2.0.0-beta4.22272.1 -> 2.0.0-beta5.25306.1`

* v2025.331
    * Added basic implementation of `$convert` operation.
    * Fixed regression caused by updating System.CommandLine: non-string type config values were not parsing correctly.
        * Added Unit Testing for configuraiton parsing.
    * Updated NuGet dependencies:
        * `[net9.0]`
            * `MailKit                                                  4.10.0 -> 4.11.0`
            * `Microsoft.AspNetCore.Components.Web                      9.0.2  -> 9.0.3`
            * `Microsoft.Extensions.Configuration                       9.0.2 -> 9.0.3`
            * `Microsoft.Extensions.Configuration.EnvironmentVariables  9.0.2 -> 9.0.3`
            * `Microsoft.Extensions.Configuration                       9.0.2 -> 9.0.3`
            * `Microsoft.Extensions.Configuration.EnvironmentVariables  9.0.2 -> 9.0.3`
            * `Microsoft.Extensions.Configuration.Json                  9.0.2 -> 9.0.3`
            * `Microsoft.Extensions.Logging                             9.0.2 -> 9.0.3`
            * `Microsoft.FluentUI.AspNetCore.Components                 4.11.4 -> 4.11.7`
            * `Microsoft.FluentUI.AspNetCore.Components.Emoji           4.11.4 -> 4.11.7`
            * `Microsoft.FluentUI.AspNetCore.Components.Icons           4.11.4 -> 4.11.7`
            * `Microsoft.Extensions.Hosting.Abstractions                9.0.2 -> 9.0.3`
            * `Microsoft.IdentityModel.JsonWebTokens                    8.5.0  -> 8.7.0`
            * `Microsoft.IdentityModel.Tokens                           8.4.0 -> 8.7.0`
            * `OpenTelemetry                                            1.11.1 -> 1.11.2`
            * `OpenTelemetry.Exporter.Console                           1.11.1 -> 1.11.2`
            * `OpenTelemetry.Exporter.OpenTelemetryProtocol             1.11.1 -> 1.11.2`
            * `OpenTelemetry.Extensions.Hosting                         1.11.1 -> 1.11.2`
            * `OpenTelemetry.Instrumentation.AspNetCore                 1.11.0 -> 1.11.1`
            * `System.IdentityModel.Tokens.Jwt                          8.4.0 -> 8.7.0`

        * `[net8.0]`
            * `MailKit                                                  4.10.0 -> 4.11.0`
            * `Microsoft.AspNetCore.Components.Web                      8.0.13 -> 8.0.14`
            * `Microsoft.Extensions.Configuration                       9.0.2 -> 9.0.3`
            * `Microsoft.Extensions.Configuration.EnvironmentVariables  9.0.2 -> 9.0.3`
            * `Microsoft.Extensions.Configuration.Json                  9.0.2 -> 9.0.3`
            * `Microsoft.Extensions.Logging                             9.0.2 -> 9.0.3`
            * `Microsoft.FluentUI.AspNetCore.Components                 4.11.4 -> 4.11.7`
            * `Microsoft.FluentUI.AspNetCore.Components.Emoji           4.11.4 -> 4.11.7`
            * `Microsoft.FluentUI.AspNetCore.Components.Icons           4.11.4 -> 4.11.7`
            * `Microsoft.Extensions.Hosting.Abstractions                9.0.2 -> 9.0.3`
            * `Microsoft.IdentityModel.JsonWebTokens                    8.5.0  -> 8.7.0`
            * `OpenTelemetry                                            1.11.1 -> 1.11.2`
            * `OpenTelemetry.Exporter.Console                           1.11.1 -> 1.11.2`
            * `OpenTelemetry.Exporter.OpenTelemetryProtocol             1.11.1 -> 1.11.2`
            * `OpenTelemetry.Extensions.Hosting                         1.11.1 -> 1.11.2`
            * `OpenTelemetry.Instrumentation.AspNetCore                 1.11.0 -> 1.11.1`
            * `Microsoft.IdentityModel.Tokens                           8.4.0 -> 8.7.0`
            * `System.IdentityModel.Tokens.Jwt                          8.4.0 -> 8.7.0`

* v2025.214
    * Improved performance of `_type` and `_id` search parameters.
    * Improved performance of `transaction` bundle unit tests.
    * Improved dianostic messages for failed parsing of operation FHIR content.
    * Updated NuGet dependencies:
        * `[net9.0]`
        * `Hl7.Fhir.R4                                     5.11.3 -> 5.11.4`
        * `Hl7.Fhir.R4B                                    5.11.3 -> 5.11.4`
        * `Hl7.Fhir.R5                                     5.11.3 -> 5.11.4`
        * `Microsoft.AspNetCore.Components.Web             9.0.1  -> 9.0.2`
        * `Microsoft.FluentUI.AspNetCore.Components        4.11.3 -> 4.11.4`
        * `Microsoft.FluentUI.AspNetCore.Components.Emoji  4.11.3 -> 4.11.4`
        * `Microsoft.FluentUI.AspNetCore.Components.Icons  4.11.3 -> 4.11.4`
        * `[net8.0]`
        * `Hl7.Fhir.R4                                     5.11.3 -> 5.11.4`
        * `Hl7.Fhir.R4B                                    5.11.3 -> 5.11.4`
        * `Hl7.Fhir.R5                                     5.11.3 -> 5.11.4`
        * `Microsoft.AspNetCore.Components.Web             8.0.12 -> 8.0.13`
        * `Microsoft.FluentUI.AspNetCore.Components        4.11.3 -> 4.11.4`
        * `Microsoft.FluentUI.AspNetCore.Components.Emoji  4.11.3 -> 4.11.4`
        * `Microsoft.FluentUI.AspNetCore.Components.Icons  4.11.3 -> 4.11.4`
    * Fixed issue with docker images warning about anti-forgery keys.
    * Added exposed default port to dockerfile.
    * Added support for `_summary=count` in searches.
    * Added unit tests for `_summary` flags.

* v2025.212
    * Improved transaction processing: resolving literal references that are searches for contents not in the bundle.
    * Fixed issue where some packages were loading examples when examples were excluded.
    * Work on HTI-2 proposed US Core Subscription testing.
    * Added support for `Resource.meta.tag` in `ParsedSubscription` objects.
    * Fixed issue with GET-based compartment search for all resource types (controller not allowing `*`).
    * Fixed issue where subscription status changes were not being reflected in the resource.
    * Added support for `_type` search parameter.

* v2025.210
    * Updated NuGet dependencies:
        * `� fhir-candle`
            * `  MailKit                                       4.9.0  -> 4.10.0`
            * `  OpenTelemetry                                 1.11.0 -> 1.11.1`
            * `  OpenTelemetry.Exporter.Console                1.11.0 -> 1.11.1`
            * `  OpenTelemetry.Exporter.OpenTelemetryProtocol  1.11.0 -> 1.11.1`
            * `  OpenTelemetry.Extensions.Hosting              1.11.0 -> 1.11.1`
            * `  OpenTelemetry.Instrumentation.AspNetCore      1.10.1 -> 1.11.0`
            * `  System.IdentityModel.Tokens.Jwt               8.3.1  -> 8.4.0`
        * `� fhir-candle.Tests`
            * `  Hl7.Fhir.R4                5.11.2  -> 5.11.3`
            * `  Hl7.Fhir.R4B               5.11.2  -> 5.11.3`
            * `  Hl7.Fhir.R5                5.11.2  -> 5.11.3`
            * `  Microsoft.NET.Test.Sdk     17.12.0 -> 17.13.0`
            * `  xunit.runner.visualstudio  3.0.1   -> 3.0.2`
        * `� FhirCandle.Common`
            * `  Microsoft.IdentityModel.Tokens  8.3.1 -> 8.4.0`
        * `� FhirCandle.R4`
            * `  Hl7.Fhir.R4   5.11.2 -> 5.11.3`
        * `� FhirCandle.R4B`
            * `  Hl7.Fhir.R4B  5.11.2 -> 5.11.3`
        * `� FhirCandle.R5`
            * `  Hl7.Fhir.R5   5.11.2 -> 5.11.3`
    * Updated Language version to 13.
    * Updated projects to multi-target .Net 8.0 and .Net 9.0.
        * Updated references specific to .Net 9.0:
            * `  Microsoft.AspNetCore.Components.Web  8.0.12 -> 9.0.1`
    * Updated docker image for multi-platform support (`linux/arm64` and `linux/amd64`).
    * Some additions for US Core Patient Data Feed subscriptions testing (WIP)

* v2025.206
    * Added support for compartment-based searching.
        * Default listeners automatically support compartments defined in core.
        * Clients can store `CompartmentDefinition` resources, which update or add to existing compartments.
    * Fixed issue with `FhirRequestContext` incorrectly allowing some `HEAD` requests that are not cacheable.
    * First pass of SMART scope-based filtering for search.
        * Limited to testing of `match` results.
        * Does **not** filter inclusions yet.
        * Does **not** test granular scopes yet.

* v2025.129
    * Added commit log
    * Added CSS fonts for monospace content.
    * Removed `FluentAssertions` (`6.12.0`) and replaced with `Shouldly` (`4.3.0`) due to license changes.
    * Changed FHIR JSON serialization and parsing to System.Text.Json versions.
    * Updated NuGet dependencies
        * Updated `BlazorMonaco` from `3.2.0` to `3.3.0`
        * Updated `Firely.Fhir.Packages` from `4.7.0` to `4.9.0`
        * Updated `Hl7.Fhir.R4` from `5.9.1` to `5.11.2`
        * Updated `Hl7.Fhir.R4B` from `5.9.1` to `5.11.2`
        * Updated `Hl7.Fhir.R5` from `5.9.1` to `5.11.2`
        * Updated `MailKit` from `4.7.1.1` to `4.9.0`
        * Updated `Microsoft.AspNetCore.Components.Web` from `8.0.8` to `8.0.12`
        * Updated `Microsoft.Extensions.Hosting.Abstractions` from `8.0.0` to `9.0.1`
        * Updated `Microsoft.FluentUI.AspNetCore.Components` from `4.9.3` to `4.11.3`
        * Updated `Microsoft.FluentUI.AspNetCore.Components.Emoji` from `4.6.0` to `4.11.3`
        * Updated `Microsoft.FluentUI.AspNetCore.Components.Icons` from `4.9.3` to `4.11.3`
        * Updated `Microsoft.IdentityModel.Tokens` from `8.0.2` to `8.3.1`
        * Updated `Microsoft.NET.Test.Sdk` from `17.10.0` to `17.12.0`
        * Updated `OpenTelemetry` from `1.9.0` to `1.11.0`
        * Updated `OpenTelemetry.Exporter.Console` from `1.9.0` to `1.11.0`
        * Updated `OpenTelemetry.Exporter.OpenTelemetryProtocol` from `1.9.0` to `1.11.0`
        * Updated `OpenTelemetry.Extensions.Hosting` from `1.9.0` to `1.11.0`
        * Updated `OpenTelemetry.Instrumentation.AspNetCore` from `1.9.0` to `1.11.0`
        * Updated `System.IdentityModel.Tokens.Jwt` from `8.0.2` to `8.3.1`
        * Updated `xunit` from `2.9.0` to `2.9.3`
        * Updated `xunit.runner.visualstudio` from `2.8.2` to `3.0.1`
    * Added initial support for `transaction` Bundle processing (note: rollback is NOT implemented).
    * Added support for processing `batch` and `transaction` bundles in pre-loaded content (instead of storing them).
    * Fixed issue causing the same folder content to be loaded twice in certain combinations of command line arguments.
    * Added GC collection after the initial content load to reduce memory usage.
    * Added support for `_sort` in search.
    * Merged [PR 20](https://github.com/FHIR/fhir-candle/commit/d8d7645e1b11ac918361238537f10135cc9ce5ab)
        * Initial fix for [Issue #18](https://github.com/FHIR/fhir-candle/issues/18) via configuration option.
        * Initial support for compartment searches.
    * Additional fix for [Issue #18](https://github.com/FHIR/fhir-candle/issues/18)
        * Modified FHIR Controller to not return a body when returning a `304` status.
    * Added initial support for reverse chaining.
    * Fixed issue with POSTed searches not reading parameters correctly.

* v2024.910 - [PR 14](https://github.com/FHIR/fhir-candle/commit/70a8b38a40649160b3711e9a5a7ad4307e8e9d9a)
    * [f220fcc](https://github.com/FHIR/fhir-candle/commit/f220fccc24647311d43fb7807d910cc1613f7f27) Fix: Inverted string search test in some combinations.
* v2024.909 - [PR 13](https://github.com/FHIR/fhir-candle/commit/31fbbecd122f38003d44d2ff2f284ed864a3ed96)
    * [77beafc](https://github.com/FHIR/fhir-candle/commit/77beafc36fbb1b5b80f76a27312032efe26aa729) Fix: Only allow source content loads from a single directory if there are no subdirectories for tenant/endpoint names.

* Previous content
    * See [commit log](https://github.com/FHIR/fhir-candle/commits/main/)
