// <copyright file="JadesProfile.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using Hl7.Fhir.Model;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FhirCandle.Operations;

internal static partial class SignatureProfile
{
    internal const string JoseJson = "application/jose+json";
    private const string Lexical = "http://hl7.org/fhir/canonicalization/json-lexical";
    internal const string LexicalTarget = "application/fhir+json;canonicalization=" + Lexical;
    private const string AuthorCode = "1.2.840.10065.1.12.1.1";
    private const string ReviewerCode = "1.2.840.10065.1.12.1.5";
    private static readonly Lazy<X509Certificate2> _jadesAuthor = new(() => CreateEcKey("author"));
    private static readonly Lazy<X509Certificate2> _jadesReviewer = new(() => CreateEcKey("reviewer"));
    internal static string JadesAuthor => _jadesAuthor.Value.Subject;

    private static X509Certificate2 CreateEcKey(string role)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new($"CN=Candle JAdES {role}", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    internal static bool IsJades(Signature signature) =>
        string.Equals(signature.SigFormat, JoseJson, StringComparison.OrdinalIgnoreCase);

    internal static bool IsInputError(Exception ex) => ex is ArgumentException or FormatException or InvalidOperationException
        or JsonException or CryptographicException or System.Xml.XmlException or KeyNotFoundException or OverflowException;

    internal static JsonObject ParseObject(byte[] bytes) =>
        JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
            ?? throw new ArgumentException("Expected a JSON object.");

    private static string Field(JsonObject obj, string name) =>
        obj[name]?.GetValue<string>() ?? throw new ArgumentException($"Missing {name}.");

    private static byte[] Decode(string text)
    {
        byte[] bytes = Base64Url.DecodeFromChars(text);
        return Base64Url.EncodeToString(bytes) == text ? bytes : throw new FormatException("Invalid base64url.");
    }

    private static byte[] Payload(Bundle bundle, JsonObject raw)
    {
        // Retain the wire tokens. Firely decimal serialization can change exponents and precision.
        JsonObject copy = raw.DeepClone().AsObject();
        if (copy["entry"] is JsonArray entries && entries.Count == bundle.Entry.Count)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (bundle.Entry[i].Resource is Provenance p && p.Target.Any(t => t.Reference == "#/") &&
                    p.Signature.Any(s => s.Data is { Length: > 0 }))
                {
                    entries.RemoveAt(i);
                }
            }

            if (entries.Count == 0)
            {
                copy.Remove("entry");
            }
        }
        else if (bundle.Entry.Count != 0 || copy.ContainsKey("entry"))
        {
            throw new ArgumentException("Inconsistent Bundle entries.");
        }

        using JsonDocument document = JsonDocument.Parse(copy.ToJsonString());
        return Encoding.UTF8.GetBytes(Json(document.RootElement, plain: true, lexical: true));
    }

    private static byte[] SigningInput(string header, byte[] payload) =>
        Encoding.ASCII.GetBytes(header + "." + Base64Url.EncodeToString(payload));

    private static JsonObject CreateJws(byte[] payload, DateTimeOffset now, bool counter, bool stamp)
    {
        X509Certificate2 certificate = (counter ? _jadesReviewer : _jadesAuthor).Value;
        JsonObject header = new()
        {
            ["alg"] = "ES256",
            ["x5c"] = new JsonArray(Convert.ToBase64String(certificate.RawData)),
            ["x5t#S256"] = Base64Url.EncodeToString(SHA256.HashData(certificate.RawData)),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["srCms"] = new JsonArray(new JsonObject
            {
                ["commId"] = new JsonObject
                {
                    ["id"] = "urn:oid:" + (counter ? ReviewerCode : AuthorCode),
                    ["desc"] = counter ? "Verification Signature" : "Author's Signature",
                },
            }),
        };
        if (!counter)
        {
            header["canon"] = Lexical;
        }

        string encoded = Encode(header);
        using ECDsa key = certificate.GetECDsaPrivateKey()!;
        string value = Base64Url.EncodeToString(key.SignData(SigningInput(encoded, payload), HashAlgorithmName.SHA256));
        JsonObject jws = new() { ["protected"] = encoded, ["signature"] = value };
        if (stamp)
        {
            Append(jws, JadesTimestamp.Issue(value));
        }

        return jws;
    }

    private static string Encode(JsonObject node) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(node));

    private static void Append(JsonObject jws, JsonObject property)
    {
        jws["header"] ??= new JsonObject { ["etsiU"] = new JsonArray() };
        jws["header"]!["etsiU"]!.AsArray().Add(Encode(property));
    }

    internal static byte[] SignJades(Bundle bundle, JsonObject raw, DateTimeOffset now, bool stamp) =>
        JsonSerializer.SerializeToUtf8Bytes(CreateJws(Payload(bundle, raw), now, false, stamp));

    internal static void ExtendJades(Bundle bundle, JsonObject raw, string? timestamp)
    {
        int index = bundle.Entry.FindLastIndex(e => e.Resource is Provenance p &&
            p.Target.Any(t => t.Reference == "#/") && p.Signature.Any(IsJades));
        if (index < 0 || bundle.Entry[index].Resource is not Provenance provenance)
        {
            throw new ArgumentException("Expected an embedded JAdES signature.");
        }

        int position = provenance.Signature.FindLastIndex(IsJades);
        Signature signature = provenance.Signature[position];
        if (!VerifyJades(new Parameters(), bundle, raw, bundle.Entry[index], provenance, signature))
        {
            throw new ArgumentException("Cannot extend an invalid or unsupported JAdES signature.");
        }

        JsonObject jws = ParseObject(signature.Data!);
        string value = Field(jws, "signature");
        Append(jws, timestamp == "only" ? JadesTimestamp.Issue(value) : new JsonObject
        {
            ["cSig"] = CreateJws(Decode(value), DateTimeOffset.UtcNow, true, timestamp == "true"),
        });
        signature.Data = JsonSerializer.SerializeToUtf8Bytes(jws);
        // The new evidence must also fit the verification limits.
        if (!VerifyJades(new Parameters(), bundle, raw, bundle.Entry[index], provenance, signature))
        {
            throw new ArgumentException("Invalid or excessive JAdES evidence.");
        }

        JsonNode node = raw["entry"]?[index]?["resource"]?["signature"]?[position]
            ?? throw new ArgumentException("Missing signature.");
        node["data"] = Convert.ToBase64String(signature.Data);
    }

    private sealed class UnsupportedJadesException(string status) : ArgumentException(status);

    private sealed record SignerInfo(string Subject, string Thumbprint, string Commitment, DateTimeOffset Issued,
        DateTimeOffset NotBefore, DateTimeOffset NotAfter, bool? IdentityMatch, bool Integrity);

    // Compare only the two complete renderings of this certificate. Never sort RDNs.
    private static bool MatchesSubject(X509Certificate2 certificate, string? name) =>
        name == certificate.Subject || name == certificate.SubjectName.Decode(X500DistinguishedNameFlags.UseCommas);

    private static bool CheckJws(JsonObject jws, byte[] payload, Provenance? provenance, Signature? signature,
        out SignerInfo signer)
    {
        bool counter = signature is null;
        string encoded = Field(jws, "protected");
        JsonObject header = ParseObject(Decode(encoded));
        if (header["alg"]?.GetValue<string>() != "ES256")
        {
            throw new UnsupportedJadesException("unsupported-algorithm");
        }

        if (header["x5c"] is not JsonArray { Count: > 0 } chain || chain[0] is not JsonValue leaf ||
            !leaf.TryGetValue(out string? certificateText) || string.IsNullOrEmpty(certificateText))
        {
            throw new UnsupportedJadesException("key-unavailable");
        }

        if (jws.Any(p => p.Key is not ("protected" or "signature" or "header")) ||
            header.Any(p => p.Key is not ("alg" or "x5c" or "x5t#S256" or "iat" or "srCms" or "canon" or "typ" or "kid" or "cty")) ||
            header.Any(p => (p.Key is "typ" or "kid" or "cty") && p.Value?.GetValueKind() != JsonValueKind.String) ||
            (counter && header.ContainsKey("canon")) || chain.Count > 8 ||
            !header.ContainsKey("x5t#S256") || (!counter && header["canon"]?.GetValue<string>() != Lexical) ||
            header["iat"] is not JsonValue time || !time.TryGetValue(out long seconds) ||
            header["srCms"] is not JsonArray { Count: 1 } commitments ||
            commitments[0]?["commId"] is not JsonObject commitment)
        {
            throw new UnsupportedJadesException("unsupported-profile");
        }

        DateTimeOffset when = DateTimeOffset.FromUnixTimeSeconds(seconds);
        byte[] der = Convert.FromBase64String(certificateText);
        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(der);
        using ECDsa key = certificate.GetECDsaPublicKey() ?? throw new UnsupportedJadesException("key-unavailable");
        foreach (JsonNode? additional in chain.Skip(1))
        {
            byte[] bytes = Convert.FromBase64String(additional?.GetValue<string>() ?? string.Empty);
            using X509Certificate2 intermediate = X509CertificateLoader.LoadCertificate(bytes);
            if (!intermediate.RawData.AsSpan().SequenceEqual(bytes))
            {
                throw new FormatException("Invalid x5c certificate.");
            }
        }

        if (key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
        {
            throw new UnsupportedJadesException("unsupported-algorithm");
        }

        string purpose = Field(commitment, "id");
        if (!purpose.StartsWith("urn:oid:", StringComparison.Ordinal) || purpose.Length == 8)
        {
            throw new UnsupportedJadesException("unsupported-profile");
        }

        string thumbprint = Base64Url.EncodeToString(SHA256.HashData(der));
        byte[] value = Decode(Field(jws, "signature"));
        bool integrity = value.Length == 64 && key.VerifyData(SigningInput(encoded, payload), value, HashAlgorithmName.SHA256);
        bool? identity = null;
        if (signature is not null)
        {
            identity = (signature.Who is null || MatchesSubject(certificate, (signature.Who as ResourceReference)?.Identifier?.Value)) &&
                provenance!.Agent.Any(a => MatchesSubject(certificate, a.Who?.Identifier?.Value));
        }

        signer = new(certificate.Subject, thumbprint, purpose, when, certificate.NotBefore, certificate.NotAfter, identity, integrity);
        return integrity && certificate.RawData.AsSpan().SequenceEqual(der) && Field(header, "x5t#S256") == thumbprint &&
            (signature is null || ((signature.When is null || signature.When.Value.ToUnixTimeSeconds() == seconds) &&
            (signature.Type.Count == 0 || signature.Type.Any(c => c.System == Astm && "urn:oid:" + c.Code == purpose)) &&
            provenance!.Agent.Any(a => a.Type?.Coding.Any(c => c.System == Astm && "urn:oid:" + c.Code == purpose) == true)));
    }

    internal static bool VerifyJades(Parameters report, Bundle bundle, JsonObject raw, Bundle.EntryComponent entry,
        Provenance provenance, Signature signature)
    {
        Parameters.ParameterComponent Record(string scope, bool passed, string path, string status = "invalid")
        {
            report.Parameter.Add(new()
            {
                Name = "signature",
                Part =
                [
                    new() { Name = "fullUrl", Value = new FhirString(entry.FullUrl ?? "unknown") },
                    new() { Name = "format", Value = new FhirString(scope == "timestamp" ? "application/timestamp-token" : JoseJson) },
                    new() { Name = "valid", Value = new FhirBoolean(passed) },
                    new() { Name = "scope", Value = new Code(scope) },
                    new() { Name = "status", Value = new Code(passed ? "valid" : status) },
                    new() { Name = scope is "bundle" or "unresolved" ? "target" : "evidencePath", Value = new FhirString(path) },
                    .. scope == "bundle" ? new Parameters.ParameterComponent[]
                    {
                        new() { Name = "targetFormat", Value = new FhirString(signature.TargetFormat ?? "unknown") },
                    } : [],
                ],
            });
            return report.Parameter[^1];
        }

        int remaining = 32;
        bool Visit(JsonObject jws, byte[] payload, string path, int depth)
        {
            string coverage = depth == 0 ? "bundle" : "signature-value";
            bool passed;
            SignerInfo signer;
            try
            {
                passed = CheckJws(jws, payload, depth == 0 ? provenance : null, depth == 0 ? signature : null,
                    out signer);
            }
            catch (UnsupportedJadesException ex)
            {
                Record(coverage, false, path, ex.Message);
                return false;
            }

            Parameters.ParameterComponent result = Record(coverage, passed, path);
            result.Part.AddRange([
                new() { Name = "subject", Value = new FhirString(signer.Subject) },
                new() { Name = "x5t#S256", Value = new FhirString(signer.Thumbprint) },
                new() { Name = "commitment", Value = new FhirString(signer.Commitment) },
                new() { Name = "iat", Value = new Instant(signer.Issued) },
                new() { Name = "integrity", Value = new FhirBoolean(signer.Integrity) },
            ]);
            if (signer.IdentityMatch is bool match)
            {
                result.Part.Add(new() { Name = "identityMatch", Value = new FhirBoolean(match) });
            }

            if (!jws.ContainsKey("header"))
            {
                return passed;
            }

            if (depth >= 4 || jws["header"] is not JsonObject { Count: 1 } header ||
                header["etsiU"] is not JsonArray { Count: > 0 } properties || properties.Count > remaining)
            {
                Record("unsigned-properties", false, path);
                return false;
            }

            remaining -= properties.Count;
            string value = Field(jws, "signature");
            for (int i = 0; i < properties.Count; i++)
            {
                string child = $"{path.TrimEnd('/')}/etsiU/{i}";
                string scope = "unsigned-properties";
                try
                {
                    if (properties[i] is JsonObject)
                    {
                        Record(scope, false, child, "unsupported-profile");
                        passed = false;
                        continue;
                    }

                    if (properties[i] is not JsonValue property || ParseObject(Decode(property.GetValue<string>())) is not { Count: 1 } item)
                    {
                        throw new ArgumentException("Invalid etsiU.");
                    }

                    if (item["cSig"] is JsonObject counter)
                    {
                        scope = "signature-value";
                        passed &= Visit(counter, Decode(value), child, depth + 1);
                    }
                    else if (item["sigTst"] is JsonObject stamp)
                    {
                        scope = "timestamp";
                        if (stamp.Count > 1 || stamp["tstTokens"] is JsonArray { Count: > 1 } ||
                            stamp["tstTokens"] is JsonArray { Count: 1 } tokens && tokens[0] is JsonObject { Count: > 1 })
                        {
                            Record(scope, false, child, "unsupported-profile");
                            passed = false;
                            continue;
                        }

                        bool valid = JadesTimestamp.Verify(stamp, value, out string? tsa, out DateTimeOffset generated);
                        Parameters.ParameterComponent timestamp = Record(scope, valid, child);
                        if (valid)
                        {
                            timestamp.Part.AddRange([
                                new() { Name = "tsaSubject", Value = new FhirString(tsa) },
                                new() { Name = "genTime", Value = new Instant(generated) },
                                new() { Name = "atOrAfterIat", Value = new FhirBoolean(generated >= signer.Issued) },
                                new() { Name = "signerCertificateInPeriod", Value = new FhirBoolean(
                                    generated >= signer.NotBefore && generated <= signer.NotAfter) },
                            ]);
                        }

                        passed &= valid;
                    }
                    else
                    {
                        Record(scope, false, child, "unsupported-profile");
                        passed = false;
                    }
                }
                catch (Exception ex) when (IsInputError(ex))
                {
                    Record(scope, false, child);
                    passed = false;
                }
            }

            return passed;
        }

        try
        {
            if (!SupportedTarget(signature, false, true, out _))
            {
                Record("bundle", false, "#/", "unsupported-format");
                return false;
            }

            if (provenance.Target is not [{ Reference: "#/" }])
            {
                Record("unresolved", false, provenance.Target.FirstOrDefault()?.Reference ?? "unknown", "unsupported-target");
                return false;
            }

            return Visit(ParseObject(signature.Data ?? []), Payload(bundle, raw), "#/", 0);
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            Record("bundle", false, "#/");
            return false;
        }
    }
}
