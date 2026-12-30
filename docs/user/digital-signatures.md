# Digital signatures (January 2027 Connectathon track)

fhir-candle can act as the signer, counter-signer, verifier, and host in the
**Digital Signatures** scenarios of the January 2027 FHIR Infrastructure
[testing track][track]. Three operations are available on R4, R4B, and R5:

| Operation | Purpose |
|---|---|
| `$sign` | Sign a `Bundle`, or package and sign one canonical resource |
| `$counter-sign` | Counter-sign the last signature in a `Bundle`, or add a time-stamp to it (JAdES) |
| `$verify` | Check every signature, counter-signature, and time-stamp embedded in a `Bundle` |

> **Test signatures only.** `$verify` checks integrity. It does not establish who
> signed, and it always reports `trusted: false`. Never use these operations for
> real signatures. See [Trust](#trust).

**Contents:** [Setup](#setup) ·
[1. Signed Bundle](#scenario-1-signed-bundle) ·
[2. Counter-signature](#scenario-2-counter-signature) ·
[3. Canonical distribution](#scenario-3-canonical-distribution) ·
[Native JAdES](#native-jades) ·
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
save, which silently performs check D and breaks a
[JAdES signature](#native-jades).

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
(default), `xml`, `both` (JSON and XML), or `jades`. The first three are independent
of the Bundle's own format, which follows `Content-Type` and `Accept`. `jades` needs
a JSON Bundle and is described in [Native JAdES](#native-jades).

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

What fhir-candle reports for its own signatures (for JAdES, see
[Checks A–E with JAdES](#checks-ae-with-jades)):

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

The JSON signature passes and the XML signature fails, as in check D. Use an XML or
[JAdES](#native-jades) signature when the exact decimal text matters.

#### Check E: what the signature leaves out

For JSON and XML signatures, the payload excludes **every** `Provenance` entry with
a target of `#/`, not only the one that holds the signature. Such an entry can be
added, changed, or removed without affecting a signature over `#/`. A valid result therefore does not vouch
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

JSON and XML signatures survive conversion of the Bundle (JAdES signatures do not):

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
two signatures do not have to match. For the native JAdES form, see
[Counter-sign](#counter-sign).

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
data to the first signature *after* it was counter-signed. JSON and XML signatures
here cannot hold a time-stamp, so this example adds an `id` to the first `Signature`
instead. JAdES signatures can: see
[Add a time-stamp later](#add-a-time-stamp-later).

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

## Native JAdES

The track's optional native JAdES exercise is based on a separate
[JAdES proposal][jades]. That proposal is a discussion draft, not part of R6, so
its rules and its canonicalization URL may still change. fhir-candle implements
[part of it](#differences-from-the-proposal), next to the formats above:

| | Compact JWS or XML (scenarios 1 and 2) | Native JAdES |
|---|---|---|
| Request | `format=json`, `xml`, or `both` | `format=jades` (not included in `both`) |
| Bundle format | JSON or XML | JSON only, for the request and the response |
| Numbers | JSON signature: normalized; XML signature: exact text | Exact text, such as `1.10` or `1e3` |
| Counter-signature | A new `Provenance` that covers the Bundle and the first `Provenance` | Inside the first signature; covers only that signature's value |
| Later time-stamp | Not available | Added inside the first signature; breaks nothing |

These commands need the [setup](#setup) and `bundle.json` from
[scenario 1](#scenario-1-signed-bundle).

> **Keep the original JSON text.** The signature covers each number exactly as it
> is written. A tool that parses and saves the Bundle can turn `1.10` into `1.1`,
> or `1e3` into `1000`, and break the signature. Do not pass a signed Bundle
> through `jq` (even `jq .`), a JSON formatter, or a FHIR library before you verify
> it. Send files with `curl --data-binary`, as `post` does. Whitespace and member
> order may change.

### Sign and verify

```bash
post '$sign?format=jades' bundle.json > jades.json
verify "JAdES original" jades.json
grep -o '"value":1[^}]*' jades.json
```

```text
== JAdES original
format=application/jose+json valid=true scope=bundle status=valid
valid=true trusted=false
"value":1.10
```

As in scenario 1, `$sign` adds one `Provenance` that targets `#/`. To time-stamp
the new signature in the same request, add `timestamp=true`:

```bash
post '$sign?format=jades&timestamp=true' bundle.json > jades-stamped.json
verify "JAdES with a time-stamp" jades-stamped.json
```

### Counter-sign

```bash
post '$counter-sign?format=jades' jades.json > jades-countered.json
verify "JAdES counter-signed" jades-countered.json
```

```text
== JAdES counter-signed
format=application/jose+json valid=true scope=bundle status=valid
format=application/jose+json valid=true scope=signature-value status=valid
valid=true trusted=false
```

The Bundle still has one signing `Provenance`. The counter-signature is a `cSig`
in the unprotected `etsiU` header of the first signature, so only
`Signature.data` changes. If the Bundle has several JAdES signatures, the last one
is counter-signed. It must be valid, or the request returns `400`.

`scope=signature-value` means that the counter-signer signed the first signature's
value, **not the Bundle**. It is linked to the content only through the first
signature, so read the two results together.

`timestamp=true` also works here. It time-stamps the new counter-signature, not
the first signature:

```bash
post '$counter-sign?format=jades&timestamp=true' jades.json > jades-countered-stamped.json
verify "JAdES with a time-stamped counter-signature" jades-countered-stamped.json
```

### Add a time-stamp later

`timestamp=only` adds a time-stamp to the first signature without counter-signing.
Here it is added *after* the counter-signature:

```bash
post '$counter-sign?format=jades&timestamp=only' jades-countered.json > jades-later.json
verify "time-stamp added after counter-signing" jades-later.json
post '$verify' jades-later.json |
  grep -oE '"(target|evidencePath|subject|tsaSubject)","valueString":"[^"]*"|"identityMatch","valueBoolean":(true|false)'
```

```text
== time-stamp added after counter-signing
format=application/jose+json valid=true scope=bundle status=valid
format=application/jose+json valid=true scope=signature-value status=valid
format=application/timestamp-token valid=true scope=timestamp status=valid
valid=true trusted=false
"target","valueString":"#/"
"subject","valueString":"CN=Candle JAdES author"
"identityMatch","valueBoolean":true
"evidencePath","valueString":"#/etsiU/0"
"subject","valueString":"CN=Candle JAdES reviewer"
"evidencePath","valueString":"#/etsiU/1"
"tsaSubject","valueString":"CN=Candle Test TSA"
```

Both signatures still pass, unlike in the
[scenario 2 later addition](#later-addition). Each `evidencePath` is the position
of the item: `#/etsiU/0` is the first item inside the signature over `#/`, and
`#/etsiU/0/etsiU/0` would be a time-stamp inside that counter-signature. The other
parts are explained in [Reading `$verify` output](#reading-verify-output).

Now edit the Bundle:

```bash
edit "A after counter-signing and time-stamping" jades-later.json \
  's/"text":"reading"/"text":"edited"/'
```

```text
== A after counter-signing and time-stamping
format=application/jose+json valid=false scope=bundle status=invalid
format=application/jose+json valid=true scope=signature-value status=valid
format=application/timestamp-token valid=true scope=timestamp status=valid
valid=false trusted=false
```

Only the first signature fails, because the counter-signature and the time-stamp
cover its value, which has not changed. In scenario 2 both signatures fail. For
JAdES, use the overall `valid`, never a counter-signature or time-stamp alone.

### Checks A–E with JAdES

```bash
edit "JAdES A: change a data value" jades.json 's/"text":"reading"/"text":"edited"/'
edit "JAdES B: reorder members, add whitespace" jades.json \
  's/"status":"final","code":{"text":"reading"}/"code" : { "text":"reading" },  "status":"final"/'
edit "JAdES C: change one character of Signature.data" jades.json \
  's/"data":"./"data":"A/'
edit "JAdES D: change precision 1.10 to 1.1" jades.json 's/"value":1\.10/"value":1.1/'
edit "JAdES E: add an unsigned Provenance targeting #/" jades.json \
  's|"entry":\[|&{"resource":{"resourceType":"Provenance","target":[{"reference":"#/"}],"recorded":"2027-01-01T00:00:00Z","agent":[{"who":{"display":"other"}}]}},|'
```

| Check | Track expects | Compact JSON | XML | JAdES |
|---|---|---|---|---|
| A: data value | Fail | Fail | Fail | Fail |
| B: order and whitespace | Pass | Pass | Pass | Pass |
| C: `Signature.data` | Fail | Fail | Fail | Fail |
| D: `1.10` to `1.1` | Record only | **Pass** | Fail | **Fail** |
| E: unsigned `Provenance` | Record only | Pass | Pass | **Fail** |

- **D** fails because numbers keep their exact text. Any other spelling, such as
  `1.100` or `1.1e0`, also fails.
- **E** fails because JAdES leaves out only a `Provenance` that targets `#/` **and**
  has a signature with `data`. An unsigned one is ordinary signed content.

A signed `Provenance` can still be added or removed without breaking the other
signatures. `$verify` checks each one that is present, but cannot tell that one was
removed. Within the signing `Provenance`, `recorded` and added elements such as
`activity` are not protected, and a JAdES counter-signature does not protect them
either.

### Scope and limits

- **JSON Bundles only.** `$sign?format=jades` rejects a single canonical resource,
  so use the other formats for scenario 3. Converting a JAdES-signed Bundle to XML
  makes `$verify` return `400`.
- **Storage still breaks the signature.** It covers `Bundle.id` and `Bundle.meta`,
  as in [scenario 1](#storing-the-bundle-breaks-this-signature).
- **Duplicate member names** in the JSON are rejected.
- **No mixing with the other formats.** `$sign` and `$counter-sign` return `400` if
  the Bundle already has a signature over `#/` of the other kind: JAdES on one side,
  JSON or XML on the other. Always pass `format=jades` to counter-sign a JAdES
  signature, because the default is `json`. To use another format, start from the
  unsigned Bundle.
- **Test time-stamps only.** They come from a built-in test authority that uses the
  server's own clock. See [Trust](#trust).
- **At most 32 items** (counter-signatures and time-stamps) per signature, with
  limited nesting.

For the exact header and metadata rules, see [JAdES profile](#jades-profile).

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
- Counter-signature form: Provenance | JAdES cSig | none
- Canonicalization (exact Signature.targetFormat):
- Signer's certificate obtained separately and compared: Y | N
- JAdES only: identityMatch / tsaSubject / genTime:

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
| A (Provenance form: both must fail; JAdES cSig: record each) | | | |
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
signatures, record each separately, because their results can differ (check D). For
JAdES, write "not applicable" for conversion to XML and for canonical distribution.
The track collects discussion in its [Zulip topic][zulip].

## Reading `$verify` output

`$verify` returns `200 OK` with a `Parameters` resource, **even when a signature
is invalid**. Check the parameters, not the HTTP status.

| Parameter | Meaning |
|---|---|
| `signature` (one per signature, JAdES counter-signature, or time-stamp) | Parts: `fullUrl` of its `Provenance`, `format`, `targetFormat` (not for items inside a JAdES signature), `valid`, `scope`, `status`, and each `target`. JAdES items have [more parts](#extra-parts-for-jades). |
| `valid` | `true` only if at least one signature was found and every item passed |
| `trusted` | Always `false` |

| `scope` | What the signature covers |
|---|---|
| `bundle` | The Bundle, without any `Provenance` that targets `#/` (JAdES: without any *signed* one) |
| `bundle-and-provenance` | The same Bundle plus one prior signing `Provenance` (a counter-signature) |
| `canonical-resource` | One canonical resource. Other entries in the Bundle are **unsigned**. |
| `signature-value` | JAdES counter-signature: only the value of the signature that contains it, **not** the Bundle |
| `timestamp` | JAdES time-stamp: only the value of the signature that contains it |
| `unsigned-properties` | Data inside a JAdES signature that is malformed or not supported |
| `unresolved` | Nothing could be matched to the targets, so nothing was checked |

`scope` comes from the targets and is reported even when the signature fails. It
means "verified" only when `valid` is `true` for the same signature.

| `status` | Meaning |
|---|---|
| `valid` | The signature matches the content and the signature metadata |
| `invalid` | A check failed, or the signature could not be parsed |
| `unsupported-format` | `sigFormat` or `targetFormat` is not supported |
| `unsupported-target` | The targets do not match one of the three layouts described above |
| `unsupported-algorithm` | A signature, digest, or XML canonicalization algorithm, or a JAdES key type, is not supported |
| `unsupported-profile` | The signature uses a structure or critical header that is not supported |
| `key-unavailable` | The signature does not embed its certificate |

The `unsupported-*` and `key-unavailable` statuses also set `valid` to `false`,
but they mean "not checked". Record them as not supported, not as evidence that
the content changed.

### Extra parts for JAdES

| Part | On | Meaning |
|---|---|---|
| `evidencePath` | Counter-signature, time-stamp, or unsupported item | Position inside the signature. It replaces `target`. |
| `subject`, `x5t#S256` | Signature, counter-signature | Name and SHA-256 fingerprint (base64url) of the embedded certificate |
| `commitment`, `iat` | Signature, counter-signature | Signed purpose and signing time, as claimed by the signer |
| `integrity` | Signature, counter-signature | The cryptographic signature matches. `valid` also needs the metadata to match. |
| `identityMatch` | First signature only | Whether the certificate subject matches an `agent` of the `Provenance`, and `Signature.who` if present |
| `tsaSubject`, `genTime` | Valid time-stamp | Name of the time-stamp issuer, and the time in the token |
| `atOrAfterIat` | Valid time-stamp | `genTime` is not earlier than `iat` of the time-stamped signature |
| `signerCertificateInPeriod` | Valid time-stamp | `genTime` is within the validity dates of that signature's certificate |

> **`identityMatch`, `atOrAfterIat`, and `signerCertificateInPeriod` do not change
> `valid`.** A signature whose `Provenance` names someone else still reports
> `valid=true`, with `identityMatch=false`. Check these parts yourself. Compact JSON
> and XML signatures report `invalid` in that case.

The signature parts are missing when the status is `unsupported-*` or
`key-unavailable`, or when the signature cannot be parsed.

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

Details for implementers whose signatures do not verify here, or the reverse. This
first part is about JSON and XML signatures; [JAdES](#jades-profile) has its own
rules.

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

### JAdES profile

A test profile with the structure of JAdES baseline B-B, or B-T when time-stamped.
fhir-candle makes no claim of full ETSI conformance.

| Part | Value |
|---|---|
| `sigFormat` | `application/jose+json` |
| `targetFormat` | `application/fhir+json;canonicalization=http://hl7.org/fhir/canonicalization/json-lexical` |
| Structure | Flattened JWS JSON serialization, detached (no `payload` member) |
| Algorithm | ES256 with a P-256 key |
| Protected header, first signature | `alg`, `x5c` (one certificate), `x5t#S256`, `iat`, `srCms` (one purpose), `canon` |
| Protected header, counter-signature | The same without `canon` |
| Unprotected header | Absent, or only a non-empty `etsiU` with base64url-encoded `cSig` and `sigTst` items |
| Purpose | Author (`1.2.840.10065.1.12.1.1`) for the first signature; verification (`1.2.840.10065.1.12.1.5`) for a counter-signature |

What each part covers:

- **First signature:** the Bundle without signed `Provenance` entries that target
  `#/`. Members are sorted and whitespace is removed as in [RFC 8785][jcs], but
  numbers keep their original text. The narrative `div` is an ordinary string.
- **`cSig`:** the *decoded* 64-byte value of the parent signature.
- **`sigTst`:** the parent's `signature` member exactly as it appears in the JWS: its
  *base64url text*, as ASCII bytes. The RFC 3161 token holds the SHA-256 hash of that
  text. This follows ETSI TS 119 182-1 §5.3.4. The text is hashed as is, so `sigTst`
  has no `canonAlg` member, and `$verify` reports one that does as
  `unsupported-profile`.

The two inputs differ. A verifier that hashes the decoded bytes for `sigTst`, or
checks `cSig` against the text, rejects a correct signature.

`$sign` produces exactly this. `$verify` also accepts, from other systems:

- string `typ`, `kid`, and `cty` header members, which it ignores;
- up to 8 certificates in `x5c`. It uses the first and does not check the chain;
- another purpose, if it is an OID (`urn:oid:…`). It is reported as `commitment`;
- several `agent` entries, and a quoted or unquoted canonicalization URL.

For `$verify` to report `valid`:

- The signature and `x5t#S256` match.
- An `agent` has a `type` with the signed purpose code. `Signature.type`, if present,
  includes the same code.
- `Signature.when`, if present, is the same second as `iat`.

These are *not* required:

- **A matching name.** See [`identityMatch`](#extra-parts-for-jades).
- **`Provenance.occurredDateTime`.** It is not compared with `iat`.
- **A different key for the counter-signature.** Compare the `x5t#S256` parts to see
  whether one key made both signatures.

Another system's JAdES signature can use features that are not supported here. The
status then says so instead of `invalid`:

| Not supported | `status` |
|---|---|
| Another `targetFormat` | `unsupported-format` |
| Any target other than a single `#/` | `unsupported-target` |
| `alg` other than `ES256`, or a key that is not P-256 | `unsupported-algorithm` |
| No `x5c` certificate, or one without an EC key | `key-unavailable` |
| A required header member is missing, another one such as `crit` is present, or `canon` differs | `unsupported-profile` |
| An `etsiU` item other than `cSig` or `sigTst`, or one that is not base64url-encoded | `unsupported-profile`, with `scope=unsigned-properties` |
| A `sigTst` with more than one token, or with extra members such as `canonAlg` | `unsupported-profile`, with `scope=timestamp` |

An unsupported `etsiU` item does not change the result of the signature that contains
it, but the overall `valid` is `false`.

#### Differences from the proposal

| Topic | Proposal | fhir-candle |
|---|---|---|
| Serialization of `Signature.data` | Compact, or flattened or general JSON | Flattened JSON for JAdES; compact stays a separate format with its own rules |
| Existing compact and XML signatures | The new exclusion, `canon`, and time rules apply more widely | Unchanged: they still leave out every `Provenance` that targets `#/`, and compact still uses `sigT` |
| What is excluded | A `Provenance` that targets `#/` and has a digital signature | The same, but any `Signature` with `data` counts; its format is not considered |
| Targets | `#/`, several targets, `#`, and variants such as `#static` | `#/` only |
| `etsiU` content | Time-stamps, counter-signatures, validation data, archive time-stamps | `sigTst` and `cSig` only, so no B-LT or B-LTA |
| Algorithms and purposes | Examples use ES256 | ES256 only. `$sign` and `$counter-sign` use the two purposes above; `$verify` accepts any purpose OID. |

## Limitations

- `$sign` accepts `collection`, `document`, and `message` Bundles, or a single
  `StructureDefinition`, `ValueSet`, or `CodeSystem`.
- `format=jades` accepts only JSON Bundles; see its
  [scope and limits](#scope-and-limits).
- `$counter-sign` does not accept the canonical package from scenario 3, because
  that signature does not target `#/`.
- JSON and XML signatures support only RSA with SHA-256, with keys of 2048 to 8192
  bits. JAdES signatures support only ES256.
- There is no XAdES. Time-stamps are available only for JAdES. Canonicalizations not
  listed in [Signature profile](#signature-profile) are not supported.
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

- **fhir-candle's identities are not real.** It creates self-signed certificates
  when first needed and replaces them when the server restarts:
  `CN=Candle test author` and `CN=Candle test reviewer` (30 days) for JSON and XML,
  and `CN=Candle JAdES author` and `CN=Candle JAdES reviewer` (one year) for JAdES.
  Older signatures still verify because they carry their certificate.
- **Time-stamps prove nothing about time.** The issuer is a self-signed
  `CN=Candle Test TSA` inside the same server, using the server's clock. `$verify`
  checks that a token matches the signature and reports `tsaSubject`, but does not
  check whether to trust that issuer.
- **Both keys belong to one server.** A counter-signature from fhir-candle does
  not show that a second party reviewed anything.
- **Anyone who can call `$sign` can get a signature** over content they choose.
- **`$verify` does not check** the certificate chain, revocation, or whether a
  certificate has expired.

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
