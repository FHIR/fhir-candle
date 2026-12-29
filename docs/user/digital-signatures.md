# Digital signatures (January 2027 Connectathon track)

fhir-candle can act as the signer, counter-signer, verifier, and host in the
**Digital Signatures** scenarios of the January 2027 FHIR Infrastructure
[testing track][track]. Three operations are available on R4, R4B, and R5:

| Operation | Purpose |
|---|---|
| `$sign` | Sign a `Bundle`, or package and sign one canonical resource |
| `$counter-sign` | Sign a `Bundle` together with its last signing `Provenance` |
| `$verify` | Check every signature embedded in a `Bundle` |

> **Test signatures only.** `$verify` checks integrity. It does not establish who
> signed, and it always reports `trusted: false`. Never use these operations for
> real signatures. See [Trust](#trust).

**Contents:** [Setup](#setup) ·
[1. Signed Bundle](#scenario-1-signed-bundle) ·
[2. Counter-signature](#scenario-2-counter-signature) ·
[3. Canonical distribution](#scenario-3-canonical-distribution) ·
[Recording results](#recording-results) ·
[Reading `$verify`](#reading-verify-output) ·
[Signature profile](#signature-profile) ·
[Limitations](#limitations) · [Trust](#trust)

## Setup

Start a server as described in [Getting started](getting-started.md). The
commands below need a POSIX shell (Git Bash works on Windows), `curl`, `grep`,
and `sed`. Run them in order, in one shell and an empty directory.

```bash
BASE="${BASE:-http://localhost:5826/fhir/r4}"   # or .../fhir/r4b, .../fhir/r5
JSON='application/fhir+json'

# post OPERATION FILE: send a JSON file to a system-level operation
post() {
  curl -sS -X POST "$BASE/$1" -H "Content-Type: $JSON" -H "Accept: $JSON" \
    --data-binary @"$2"
}

# verify LABEL FILE: one line per signature, then the overall result
verify() {
  echo "== $1"
  post '$verify' "$2" |
    grep -oE '"(format|valid|trusted)","value(String|Boolean)":("[^"]*"|true|false)|"(scope|status)","valueCode":"[^"]*"' |
    sed -E 's/"value[A-Za-z]+"://; s/"//g; s/,/=/' | paste -sd' ' - |
    sed 's/ format=/\nformat=/g; s/ \(valid=[a-z]* trusted\)/\n\1/'
}

# edit LABEL FILE SED-EXPRESSION: verify an edited copy, leaving FILE unchanged
edit() {
  sed "$3" "$2" > edited.json
  if cmp -s "$2" edited.json; then echo "== $1: NOTHING CHANGED"; return 1; fi
  verify "$1" edited.json
}
```

The edits use `sed` on purpose. Many JSON tools rewrite `1.10` as `1.1` when they
save, which silently performs check D.

## Scenario 1: signed Bundle

Create an unsigned `collection` Bundle:

```bash
cat > bundle.json <<'JSON'
{
  "resourceType": "Bundle",
  "type": "collection",
  "entry": [
    {
      "fullUrl": "urn:uuid:8a4b40ce-dedf-4ea4-97d4-b331f4900560",
      "resource": {
        "resourceType": "Observation",
        "status": "final",
        "code": { "text": "reading" },
        "valueQuantity": { "value": 1.10 }
      }
    }
  ]
}
JSON
```

Sign it, then verify it. `format` selects the **signature** format: `json`
(default), `xml`, or `both`. It is independent of the Bundle's own format, which
follows `Content-Type` and `Accept`.

```bash
post '$sign?format=both' bundle.json > signed.json
verify "original" signed.json
```

```text
== original
format=application/jose valid=true scope=bundle status=valid
format=application/pkcs7-signature valid=true scope=bundle status=valid
valid=true trusted=false
```

`$sign` returns the Bundle with a `Provenance` entry added. That entry targets
`#/` and holds the signatures. Nothing is stored on the server. `scope` says what
each signature covers; see [Reading `$verify` output](#reading-verify-output).

### Checks A–E

```bash
edit "A: change a data value" signed.json 's/"text":"reading"/"text":"edited"/'
edit "B: reorder members, add whitespace" signed.json \
  's/"status":"final","code":{"text":"reading"}/"code" : { "text":"reading" },  "status":"final"/'
edit "C: change one character of the first Signature.data" signed.json \
  's/"data":"./"data":"A/'
edit "D: change precision 1.10 to 1.1" signed.json 's/"value":1\.10/"value":1.1/'
edit "E: add an unsigned Provenance targeting #/" signed.json \
  's|"entry":\[|&{"resource":{"resourceType":"Provenance","target":[{"reference":"#/"}],"recorded":"2027-01-01T00:00:00Z","agent":[{"who":{"display":"other"}}]}},|'
```

What fhir-candle reports for its own signatures:

| Check | Track expects | JSON signature | XML signature | Why |
|---|---|---|---|---|
| A | Fail | Fail | Fail | Signed content changed |
| B | Pass | Pass | Pass | Canonicalization removes the difference |
| C | Fail | Fail | Fail | Only the edited signature fails; with `both`, the other still passes |
| D | Record only | **Pass** | **Fail** | JSON canonicalization normalizes numbers; XML keeps the text `1.10` (see [below](#check-d-json-signatures-and-number-precision)) |
| E | Record only | Pass | Pass | Every `Provenance` targeting `#/` is left out of the payload (see [below](#check-e-what-the-signature-leaves-out)) |

#### Check D: JSON signatures and number precision

JSON signatures use the number rules of [RFC 8785][jcs], which treat every number
as an IEEE 754 double. Two numbers that round to the same double are the same
signed content. A JSON signature therefore does not protect:

- trailing zeros, such as `1.10` and `1.1`, which can carry clinical precision;
- digits beyond what a double can hold (about 15 to 17 significant digits).

```bash
edit "D2: change a digit beyond double precision" signed.json \
  's/"value":1\.10/"value":1.10000000000000000001/'
```

The JSON signature passes and the XML signature fails, as in check D. Use an XML
signature when the exact decimal text matters.

#### Check E: what the signature leaves out

The payload excludes **every** `Provenance` entry with a target of `#/`, not only
the one that holds the signature. Such an entry can be added, changed, or removed
without affecting a signature over `#/`. A valid result therefore does not vouch
for any of them, or show that none was added or removed. A counter-signature
covers one more entry: the prior signing `Provenance` that it targets.

The signing `Provenance` is also outside its own signature. `$verify` compares
some of its metadata with signed values, but not all of it:

| Changed in the signing `Provenance` | JSON signature | XML signature |
|---|---|---|
| `who` (agent or signature) | Fail | Fail |
| `Signature.when` or `occurredDateTime`, one only | Fail | Fail |
| Both of those, consistently | Fail | **Pass** |
| Purpose, consistently in `Signature.type` and `agent.type` | Fail | **Pass** |
| `recorded`, or an added element such as `activity` | **Pass** | **Pass** |

Counter-signing closes this gap for the first `Provenance`, because the
counter-signature covers all of it.

### Submit the Bundle in the other format

Signatures of either format survive conversion of the Bundle:

```bash
curl -sS -X POST "$BASE/\$convert" -H "Content-Type: $JSON" \
  -H "Accept: application/fhir+xml" --data-binary @signed.json > signed.xml
curl -sS -X POST "$BASE/\$verify" -H "Content-Type: application/fhir+xml" \
  -H "Accept: $JSON" --data-binary @signed.xml; echo
```

### Storing the Bundle breaks this signature

A signature over `#/` includes `Bundle.id` and `Bundle.meta`. Storing the Bundle
with an ordinary `PUT` or `POST` changes both, so both signatures fail after it is
read back, even though no clinical content changed:

```bash
sed 's/{"resourceType":"Bundle",/&"id":"stored",/' signed.json > to-store.json
curl -sS -X PUT "$BASE/Bundle/stored" -H "Content-Type: $JSON" \
  -H "Accept: $JSON" --data-binary @to-store.json -o /dev/null -w 'PUT %{http_code}\n'
curl -sS "$BASE/Bundle/stored" -H "Accept: $JSON" > stored.json
verify "ordinary signed Bundle after PUT and GET" stored.json
```

Setting `Bundle.id` before signing is not enough, because the server still sets
`Bundle.meta`. Exchange the file itself instead. The signature in
[scenario 3](#scenario-3-canonical-distribution) survives storage because it
covers only the canonical, not the container.

## Scenario 2: counter-signature

`$counter-sign` adds a second `Provenance` with two targets: `#/`, and the
`fullUrl` of the last signing `Provenance` in the Bundle. It covers the unsigned
Bundle plus that whole `Provenance`, including its signatures. The formats of the
two signatures do not have to match.

```bash
post '$sign?format=json' bundle.json > first.json
post '$counter-sign?format=json' first.json > countered.json
verify "JSON over JSON" countered.json

post '$counter-sign?format=xml' first.json > mixed.json
verify "XML over JSON" mixed.json

edit "A after counter-signing: both fail" countered.json \
  's/"text":"reading"/"text":"edited"/'
```

The first signature reports `scope=bundle` and the counter-signature reports
`scope=bundle-and-provenance`. To see which signature is covered, read the
`target` parts in the raw output:

```bash
post '$verify' countered.json; echo
```

The second signature lists `#/` and a `urn:uuid:…`. That URN is the `fullUrl` of
the first signature's entry.

### Later addition

The track also asks what happens when someone adds a time-stamp or other unsigned
data to the first signature *after* it was counter-signed. fhir-candle cannot
create time-stamps, so this example adds an `id` to the first `Signature` instead:

```bash
edit "later addition to the first Signature" countered.json \
  's/"signature":\[{/&"id":"later-addition",/'
```

| Addition | First signature | Counter-signature |
|---|---|---|
| Data on the first `Signature` element, outside `Signature.data` | Pass | **Fail** |
| An extra element inside the first XML signature (in `Signature.data`) | **Fail** | **Fail** |

The counter-signature fails because it covers the entire first `Provenance`. In
the second row, the first signature reports `unsupported-profile`, because
fhir-candle accepts only `SignedInfo`, `SignatureValue`, and `KeyInfo`. That is a
limit of this verifier, so another verifier may accept the first signature.

## Scenario 3: canonical distribution

### Author: sign

Post a `StructureDefinition`, `ValueSet`, or `CodeSystem` that has a `url`:

```bash
cat > canonical.json <<'JSON'
{
  "resourceType": "StructureDefinition",
  "id": "track-patient",
  "url": "https://example.org/StructureDefinition/track-patient",
  "name": "TrackPatient",
  "status": "draft",
  "kind": "resource",
  "abstract": false,
  "type": "Patient",
  "baseDefinition": "http://hl7.org/fhir/StructureDefinition/Patient",
  "derivation": "constraint",
  "differential": {
    "element": [{ "id": "Patient", "path": "Patient", "short": "Original" }]
  }
}
JSON
post '$sign?format=both' canonical.json > package.json
verify "signed canonical" package.json
```

The result is a new `collection` Bundle with exactly two entries: the canonical
and its `Provenance`. The track asks the author to document these points:

| Question | Answer for fhir-candle |
|---|---|
| Where is the signature? | In `Provenance.signature`, in the second entry of the Bundle. The canonical itself is not modified. |
| What is signed? | The whole canonical resource, including `id`, `meta`, `text`, and `snapshot` |
| What is excluded? | Everything outside that resource: `Bundle.id`, `Bundle.meta`, `Bundle.timestamp`, the `Provenance` entry, and any other entries |
| Which canonicalization? | As named in each `Signature.targetFormat`; see [Signature profile](#signature-profile) |

No element *inside* the canonical is excluded.

### Consumer: find the signature

1. In the Bundle, find the `Provenance` entry that has a `signature`.
2. Read its single `target.reference`.
3. Find the entry whose `fullUrl` equals that reference. That resource is what
   was signed.

A target of `#/` means the whole Bundle was signed instead (scenario 1).

Discovery only works inside the Bundle. If a host serves the canonical on its own
(`GET [base]/StructureDefinition/track-patient`), the response has no signature
and no link to one, so the consumer needs the signed Bundle from somewhere else.

### Host: distribute

Host the signed Bundle and read it back. The host adds `Bundle.id` and
`Bundle.meta`, and the signature still passes:

```bash
sed 's/{"resourceType":"Bundle",/&"id":"signed-canonical",/' package.json > hosted.json
curl -sS -X PUT "$BASE/Bundle/signed-canonical" -H "Content-Type: $JSON" \
  -H "Accept: $JSON" --data-binary @hosted.json -o /dev/null -w 'PUT %{http_code}\n'
curl -sS "$BASE/Bundle/signed-canonical" -H "Accept: $JSON" > read.json
verify "after REST read" read.json
```

Then try changes a host might make to the canonical itself. Every one of these
breaks both signatures:

```bash
edit "A: element changed" package.json 's/"short":"Original"/"short":"Changed"/'
edit "resource id reassigned" package.json 's/"id":"track-patient"/"id":"host-assigned"/'
edit "resource meta added" package.json \
  's/"id":"track-patient",/&"meta":{"versionId":"1"},/'
edit "narrative generated" package.json \
  's|"id":"track-patient",|&"text":{"status":"generated","div":"<div xmlns=\\"http://www.w3.org/1999/xhtml\\">Generated</div>"},|'
edit "snapshot generated" package.json \
  's/"differential":/"snapshot":{"element":[{"id":"Patient","path":"Patient"}]},&/'
```

And changes to the container:

```bash
edit "Bundle.timestamp added" package.json \
  's/"type":"collection",/&"timestamp":"2027-01-10T00:00:00Z",/'
edit "another entry added" package.json \
  's|"entry":\[|&{"fullUrl":"urn:uuid:11111111-1111-4111-8111-111111111111","resource":{"resourceType":"Basic","code":{"text":"other"}}},|'
URN=$(grep -oE 'urn:uuid:[0-9a-f-]{36}' package.json | head -1)
edit "fullUrl and target both renamed" package.json \
  "s|$URN|https://example.org/StructureDefinition/track-patient|g"
```

| Host change | JSON signature | XML signature |
|---|---|---|
| **Canonical:** `id`, `meta`, narrative, or snapshot added or changed | Fail | Fail |
| **Container:** `Bundle.id`, `Bundle.meta`, or `Bundle.timestamp` added | Pass | Pass |
| **Container:** another entry added, with its own `fullUrl` | Pass | Pass |
| **Container:** `Bundle.type` changed | Fail (`unsupported-target`) | Fail (`unsupported-target`) |
| **Container:** `fullUrl` renamed in the entry only | Fail (`unsupported-target`) | Fail (`unsupported-target`) |
| **Container:** `fullUrl` renamed in the entry and in `Provenance.target` | Pass | Fail |

The `unsupported-target` rows are packaging rules of this verifier. The signed
resource has not changed, so record them separately from real integrity failures.
In the last row, the XML signature contains the target URI and the JSON signature
does not.

**Extra entries are unsigned.** These signatures report `scope=canonical-resource`:
they cover only the canonical named in `target`. Anyone can add, change, or remove
other unsigned entries (each with its own `fullUrl`), and every `valid` value,
including the overall one, stays `true`. Trust the result only for the entry that
`target` names, not for the rest of the Bundle.

**Do not store the canonical by itself and expect its signature to survive.**
fhir-candle adds `meta.versionId` and `meta.lastUpdated` to every resource it
stores. Rebuilding the signed Bundle from that stored copy fails, like the
"resource meta added" case.

### Routes

| Route | Support |
|---|---|
| REST read of the signed Bundle | Shown above |
| REST read of the canonical alone | No signature is returned, and `meta` is added |
| FHIR package (`.tgz`) or re-packaged copy | fhir-candle does not create or verify signed packages. Extract the signed Bundle and post it to `$verify`; use the table above to predict the effect of the publisher's changes. |

## Recording results

The track asks for the signer system, verifier system, signature format, the
canonicalization named in `Signature.targetFormat`, and whether the Bundle was the
provided example or the signer's own. Copy this template:

```markdown
## Digital Signatures: <signer> → <verifier>

- Date / recorder:
- Track / scenario: January 2027 FHIR Infrastructure / signed Bundle | counter-signature | canonical distribution
- Signer system, version or commit:
- Verifier system, version or commit:
- FHIR version:
- Bundle source: provided example | signer's own
- Format signed / format submitted to the verifier: JSON | XML / JSON | XML
- Signature format (Signature.sigFormat):
- Canonicalization (exact Signature.targetFormat):
- Signer's certificate obtained separately and compared: Y | N

| Check | Track expects | Verified (Y/N) | Reported scope, status or error | Notes |
|---|---|---|---|---|
| Original, unchanged | Pass | | | |
| Converted to the other format | Record | | | |
| A: change one data value | Fail | | | |
| B: reorder members / whitespace | Pass | | | |
| C: change one character of Signature.data | Fail | | | |
| D: change precision, 1.10 to 1.1 | Record | | | |
| E: add unsigned Provenance targeting #/ | Record | | | |

### Counter-signature

- First signature format / counter-signature format:
- First signer / counter-signer:
- Verifier identified the covered signature (Provenance fullUrl):

| Check | First signature (Y/N) | Counter-signature (Y/N) | Notes |
|---|---|---|---|
| Original, unchanged | | | |
| A (both must fail) | | | |
| Later addition (say what was added, and where) | | | |

### Canonical distribution

- Canonical type, url, version:
- Where the signature is attached:
- Elements excluded from the signature:
- Host system:

| Route | Host changes (id, meta, narrative, snapshot, container) | Signature found (Y/N) | Verified (Y/N) | Change that broke it |
|---|---|---|---|---|
| REST read | | | | |
| FHIR package | | | | |
| Re-packaged copy | | | | |

Check A failed after distribution (Y/N):
```

Use one copy per signer, verifier, and signature format. For a Bundle with two
signatures, record each separately, because their results can differ (check D).
The track collects discussion in its [Zulip topic][zulip].

## Reading `$verify` output

`$verify` returns `200 OK` with a `Parameters` resource, **even when a signature
is invalid**. Check the parameters, not the HTTP status.

| Parameter | Meaning |
|---|---|
| `signature` (one per signature) | Parts: `fullUrl` of its `Provenance`, `format`, `targetFormat`, `valid`, `scope`, `status`, and each `target` |
| `valid` | `true` only if at least one signature was found and all of them passed |
| `trusted` | Always `false` |

| `scope` | What the signature covers |
|---|---|
| `bundle` | The Bundle, without any `Provenance` that targets `#/` |
| `bundle-and-provenance` | The same Bundle plus one prior signing `Provenance` (a counter-signature) |
| `canonical-resource` | One canonical resource. Other entries in the Bundle are **unsigned**. |
| `unresolved` | Nothing could be matched to the targets, so nothing was checked |

`scope` comes from the targets and is reported even when the signature fails. It
means "verified" only when `valid` is `true` for the same signature.

| `status` | Meaning |
|---|---|
| `valid` | The signature matches the content and the signature metadata |
| `invalid` | A check failed, or the signature could not be parsed |
| `unsupported-format` | `sigFormat` or `targetFormat` is not supported |
| `unsupported-target` | The targets do not match one of the three layouts described above |
| `unsupported-algorithm` | A signature, digest, or XML canonicalization algorithm is not supported |
| `unsupported-profile` | The signature uses a structure or critical header that is not supported |
| `key-unavailable` | The signature does not embed its certificate |

The `unsupported-*` and `key-unavailable` statuses also set `valid` to `false`,
but they mean "not checked". Record them as not supported, not as evidence that
the content changed.

### Errors

All three operations accept only `POST [base]/$operation`, with the resource
itself as the body (not wrapped in `Parameters`). Input that an operation cannot
use returns `400 Bad Request` with an `OperationOutcome` that gives the reason:

```bash
curl -sS -X POST "$BASE/\$sign?format=pdf" -H "Content-Type: $JSON" \
  -H "Accept: $JSON" --data-binary @bundle.json -w '\nHTTP %{http_code}\n'
```

Check the HTTP status before using the output of `$sign` or `$counter-sign`.

## Signature profile

Details for implementers whose signatures do not verify here, or the reverse.

| | JSON signature | XML signature |
|---|---|---|
| `sigFormat` | `application/jose` | `application/pkcs7-signature` |
| Structure | Detached compact JWS, RS256, certificate in `x5c` | Detached XML DSig, RSA-SHA256, certificate in `KeyInfo` |
| `targetFormat` media type | `application/fhir+json` | `application/fhir+xml` |
| `canonicalization` | `http://hl7.org/fhir/canonicalization/json-xml` | `http://hl7.org/fhir/canonicalization/xml` |
| Payload | Canonical JSON; for a counter-signature, a JSON array of Bundle then `Provenance` | One `Reference` with a SHA-256 digest per target; the digest input starts with `<?xml version="1.0" encoding="UTF-8"?>` |
| Signed purpose and time | `srCms` and `sigT` in the protected header | None |

`$verify` accepts more than `$sign` produces:

- `sigFormat` may be `application/signature+xml` for an XML signature.
- A JSON signature may use plain JSON canonicalization,
  `http://hl7.org/fhir/canonicalization/json`. The narrative `div` is then signed
  as an ordinary string, without XML canonicalization. This is verify-only:
  `$sign` and `$counter-sign` always use `json-xml`. If the protected header has a
  `canon` value, it must match `targetFormat`.
- In `targetFormat`, the canonicalization URL may be quoted or unquoted, and
  `charset=utf-8` is allowed.

For `$verify` to report `valid`, the metadata must also agree:

- `Provenance.agent` has exactly one entry. `agent.who.identifier.value` and
  `Signature.who.identifier.value` both equal the subject of the embedded
  certificate.
- `Signature.type` has exactly one `urn:iso-astm:E1762-95:2013` code, and
  `agent.type` has the same one. For JSON signatures, `srCms` must be present and
  match it.
- `Signature.when` equals `Provenance.occurredDateTime`, and `sigT` if present.

See [check E](#check-e-what-the-signature-leaves-out) for what these checks do not
cover.

### Restricted XML canonicalization

XML signatures use inclusive [Canonical XML 1.0][c14n] without comments
(`http://www.w3.org/TR/2001/REC-xml-c14n-20010315`), limited to a subset of XML.
fhir-candle canonicalizes only complete XML documents and rejects features whose
handling can depend on the surrounding document or the canonicalization version.

Signed content must not contain:

- `xml:id` or `xml:base` attributes;
- elements with a namespace prefix;
- relative namespace URIs;
- a document type declaration (DTD).

The same limits apply to the narrative `div` in `json-xml` signatures, but not in
plain `json` ones. With such content, `$sign` returns `400` and `$verify` reports
`invalid`, even if another implementation accepts the signature.

An XML signature from another system must also have this form:

| Part | Requirement | Otherwise |
|---|---|---|
| `Signature` | Exactly `SignedInfo`, `SignatureValue`, `KeyInfo`; no `xml:*` attributes. A prefix such as `ds:` is fine. | `unsupported-profile` |
| `CanonicalizationMethod` | The Canonical XML 1.0 URI above; not 1.1, exclusive, or "with comments" | `unsupported-algorithm` |
| `SignatureMethod`, `DigestMethod` | RSA-SHA256, SHA-256 | `unsupported-algorithm` |
| `Reference` | One per `Provenance.target`, in the same order, with the same `URI` | `invalid` |
| Inside `Reference` | Only `DigestMethod` and `DigestValue`; no `Transforms` | `unsupported-profile` |

### Relationship to R6

The profile follows the embedded-`Provenance` rules on the R6 CI build's
[Digital Signatures page][r6]. That page is still changing: its balloter note says
the worked example is based on the now-removed `Bundle.signature`, needs to be
reworked before the next ballot, and is invalid for now. **Do not use that example
as a test vector.** Known difference: R6 names Canonical XML 1.1, while
fhir-candle's XML signatures declare Canonical XML 1.0. For content within the
[restrictions above](#restricted-xml-canonicalization), the two versions are
intended to give the same bytes. The declared algorithm still differs, so
`$verify` reports `unsupported-algorithm` for a signature that declares 1.1.

### Not supported: native JAdES

The track's optional native JAdES exercise is based on a separate
[JAdES proposal][jades], not on the R6 page. fhir-candle does not implement it:

| | fhir-candle | JAdES proposal |
|---|---|---|
| Serialization | Compact JWS, `application/jose` | JWS JSON serialization, `application/jose+json` |
| Counter-signature | A new `Provenance` | `cSig` inside the first signature; no new `Provenance` |
| Later time-stamp | Breaks the counter-signature | Intended not to break it |

`$verify` reports `unsupported-format` for `application/jose+json`. Record that as
"not supported", not as a failed signature.

## Limitations

- `$sign` accepts `collection`, `document`, and `message` Bundles, or a single
  `StructureDefinition`, `ValueSet`, or `CodeSystem`.
- `$counter-sign` does not accept the canonical package from scenario 3, because
  that signature does not target `#/`.
- Only RSA with SHA-256 is supported, with keys of 2048 to 8192 bits. There is no
  ECDSA, XAdES, or time-stamping. Canonicalizations not listed in
  [Signature profile](#signature-profile) are not supported.
- Signed XML and narrative content is
  [restricted](#restricted-xml-canonicalization).
- A canonical signature does not cover other entries in its Bundle.
- You cannot supply your own key or certificate.
- The track page had not yet published its provided example when this guide was
  written. Record fhir-candle's Bundles as the signer's own.

## Trust

`valid: true` means the content matches a signature made with the key in the
**embedded** certificate. Anyone can create a new certificate with any name, edit
the content, and sign it again, and the result is also `valid`.

- **fhir-candle's identities are not real.** It creates two self-signed
  certificates, `CN=Candle test author` and `CN=Candle test reviewer`, when first
  needed. They last 30 days and are replaced when the server restarts. Older
  signatures still verify because they carry their certificate.
- **Both keys belong to one server.** A counter-signature from fhir-candle does
  not show that a second party reviewed anything.
- **Anyone who can call `$sign` can get a signature** over content they choose.
- **`$verify` does not check** the certificate chain, revocation, or validity
  dates.

To attribute a signature to a track participant, get their certificate or its
fingerprint through a separate channel and compare it with the embedded one.

## See also

- [Track page: 202701 FHIR Infrastructure Testing][track]
- [R6 CI build: Digital Signatures][r6]
- [Operations index](operations/README.md)

[track]: https://confluence.hl7.org/pages/viewpage.action?pageId=498545261
[r6]: https://build.fhir.org/signatures.html
[jcs]: https://www.rfc-editor.org/rfc/rfc8785
[c14n]: https://www.w3.org/TR/2001/REC-xml-c14n-20010315
[jades]: https://docs.google.com/document/d/1xh70h90QqUqrJ83CcKkCbndALtEX7t7JWZS5sqLEBJk/edit?tab=t.0
[zulip]: https://chat.fhir.org/#narrow/channel/179280-fhir.2Finfrastructure-wg/topic/C44.20FHIR-I.20Digital.20Signature.20Testing.20Thread/with/647568328
