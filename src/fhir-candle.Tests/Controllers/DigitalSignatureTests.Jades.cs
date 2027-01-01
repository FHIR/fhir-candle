// <copyright file="DigitalSignatureTests.Jades.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

extern alias candleR4;
extern alias coreR4;

using FhirCandle.Models;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace fhir.candle.Tests.Controllers;

public sealed partial class DigitalSignatureTests
{
    private static JsonNode Author(JsonNode bundle) => bundle["entry"]![1]!["resource"]!["signature"]![0]!;

    private static JsonNode Detached(JsonNode bundle) =>
        JsonNode.Parse(Convert.FromBase64String(Author(bundle)["data"]!.ToString()))!;

    private static JsonNode UnsignedProperty(JsonNode jws, int index) =>
        JsonNode.Parse(Base64Url.DecodeFromChars(jws["header"]!["etsiU"]![index]!.ToString()))!;

    private static string CheckEs256(JsonNode jws, string encodedPayload)
    {
        Assert.Null(jws["payload"]);
        string header = jws["protected"]!.ToString();
        JsonNode fields = JsonNode.Parse(Base64Url.DecodeFromChars(header))!;
        Assert.Equal("ES256", fields["alg"]!.ToString());
        Assert.Null(fields["sigT"]);
        Assert.Null(fields["crit"]);
        Assert.True(fields["iat"]!.GetValue<long>() > 0);
        byte[] der = Convert.FromBase64String(fields["x5c"]![0]!.ToString());
        string thumb = Base64Url.EncodeToString(SHA256.HashData(der));
        Assert.Equal(thumb, fields["x5t#S256"]!.ToString());
        using X509Certificate2 cert = X509CertificateLoader.LoadCertificate(der);
        using ECDsa key = cert.GetECDsaPublicKey()!;
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(header + "." + encodedPayload),
            Base64Url.DecodeFromChars(jws["signature"]!.ToString()), HashAlgorithmName.SHA256));
        return thumb;
    }

    /// <summary>Exercise native detached signatures, lexical A-E and later independent RFC 3161 evidence over HTTP.</summary>
    [Theory]
    [InlineData("R4")]
    [InlineData("R4B")]
    [InlineData("R5")]
    public async Task JadesTrack(string version)
    {
        await using CandleWebApplicationFactory host = Host(version);
        HttpClient client = host.Client;
        string path = "/fhir/" + version.ToLowerInvariant() + "/";
        string sign = path + "$sign?format=jades";
        string counter = path + "$counter-sign?format=jades";
        string signed = await Send(client, sign, Source);
        Assert.Contains("1.10", signed);
        await Check(client, path, signed, "original", true);
        await Check(client, path, signed.Replace("reading", "edited"), "A", false);
        JsonObject bundle = new(JsonNode.Parse(signed)!.AsObject().Reverse().Select(p =>
            KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        await Check(client, path, bundle.ToJsonString().Replace("{", "{ \n "), "B", true);
        JsonNode author = Author(bundle);
        string data = author["data"]!.ToString();
        author["data"] = (data[0] == 'A' ? "B" : "A") + data[1..];
        await Check(client, path, bundle.ToJsonString(), "C outer base64", false);
        author["data"] = data;
        JsonNode altered = Detached(bundle);
        altered["signature"] = Base64Url.EncodeToString(new byte[64]);
        author["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(altered.ToJsonString()));
        await Check(client, path, bundle.ToJsonString(), "C", false);
        author["data"] = data;
        await Check(client, path, signed.Replace("1.10", "1.1"), "D", false);
        bundle["entry"]!.AsArray().Add(JsonNode.Parse("""{"resource":{"resourceType":"Provenance","target":[{"reference":"#/"}],"recorded":"2026-01-01T00:00:00Z","agent":[{"who":{"display":"other"}}]}}"""));
        await Check(client, path, bundle.ToJsonString(), "E", false);

        bundle["entry"]!.AsArray().RemoveAt(1);
        string existing = await Send(client, sign, bundle.ToJsonString());
        await Check(client, path, existing, "pre-existing unsigned Provenance", true);
        await Check(client, path, existing.Replace("other", "edited"), "edited unsigned Provenance", false);

        string exponent = await Send(client, sign, Source.Replace("1.10", "1e3"));
        JsonNode changed = JsonNode.Parse(exponent)!;
        JsonNode quantity = changed["entry"]![0]!["resource"]!["valueQuantity"]!;
        Assert.Equal("1e3", quantity["value"]!.ToJsonString());
        await Check(client, path, exponent, "exponent", true);
        quantity["value"] = 1000;
        await Check(client, path, changed.ToJsonString(), "changed exponent", false);

        string reviewed = await Send(client, counter, signed);
        await Check(client, path, reviewed, "reviewed", true, true);
        string stamped = await Send(client, counter + "&timestamp=only", reviewed);
        await Check(client, path, stamped, "stamped", true, true, true);
        await Check(client, path, stamped.Replace("reading", "edited"), "edited", false, true, true);
        JsonNode result = JsonNode.Parse(stamped)!;
        Assert.Equal(2, result["entry"]!.AsArray().Count);
        JsonNode original = Detached(result);
        Assert.Equal(Detached(JsonNode.Parse(signed)!)["signature"]!.ToString(), original["signature"]!.ToString());
        const string Canonical = """
            {"entry":[{"fullUrl":"urn:uuid:8a4b40ce-dedf-4ea4-97d4-b331f4900560","resource":{"code":{"text":"reading"},"resourceType":"Observation","status":"final","valueQuantity":{"value":1.10}}}],"resourceType":"Bundle","type":"collection"}
            """;
        string thumb = CheckEs256(original, Base64Url.EncodeToString(Encoding.UTF8.GetBytes(Canonical)));
        JsonNode property = UnsignedProperty(original, 0);
        JsonNode review = property["cSig"]!;
        string value = original["signature"]!.ToString();
        Assert.NotEqual(thumb, CheckEs256(review, value));
        byte[] der = Convert.FromBase64String(UnsignedProperty(original, 1)["sigTst"]!["tstTokens"]![0]!["val"]!.ToString());
        Assert.True(Rfc3161TimestampToken.TryDecode(der, out Rfc3161TimestampToken? token, out int consumed));
        Assert.Equal(der.Length, consumed);
        Assert.True(token.VerifySignatureForData(Encoding.ASCII.GetBytes(value), out _));
        Assert.False(token.VerifySignatureForData(Base64Url.DecodeFromChars(value), out _));

        review["signature"] = value;
        original["header"]!["etsiU"]![0] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(property.ToJsonString()));
        Author(result)["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(original.ToJsonString()));
        await Check(client, path, result.ToJsonString(), "wrong reviewer signature", true, false, true);
    }

    /// <summary>Reject mismatched metadata, unsupported JWS shapes and transplanted or excessive evidence.</summary>
    [Fact]
    public async Task InvalidJades()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        HttpClient client = host.Client;
        const string Path = "/fhir/r4/";
        const string Sign = Path + "$sign?format=jades";
        const string Counter = Path + "$counter-sign?format=jades";
        string signed = await Send(client, Sign, Source);
        await Check(client, Path, signed.Replace("json-lexical", "json"), "canon mismatch", false);
        JsonNode bundle = JsonNode.Parse(signed)!;
        Author(bundle)["when"] = "2000-01-01T00:00:00Z";
        await Check(client, Path, bundle.ToJsonString(), "time mismatch", false);
        bundle = JsonNode.Parse(signed)!;
        JsonNode jws = Detached(bundle);
        async Task VerifyMutation(string label, params bool[] expected)
        {
            Author(bundle)["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(jws.ToJsonString()));
            await Check(client, Path, bundle.ToJsonString(), label, expected);
        }

        jws["payload"] = "";
        await VerifyMutation("attached", false);
        jws.AsObject().Remove("payload");
        jws["header"] = new JsonObject { ["etsiU"] = new JsonArray(new JsonObject { ["xVals"] = new JsonArray() }) };
        await VerifyMutation("unsupported evidence", true, false);
        Assert.Contains("unsupported-profile", await Send(client, Path + "$verify", bundle.ToJsonString()));
        jws["header"] = new JsonObject { ["etsiU"] = new JsonArray("!") };
        await VerifyMutation("invalid base64url", true, false);
        JsonNode other = Detached(JsonNode.Parse(await Send(client, Sign + "&timestamp=true", Source))!);
        jws["header"] = other["header"]!.DeepClone();
        await VerifyMutation("unrelated TSA token", true, false);

        JsonNode nested = Detached(JsonNode.Parse(await Send(client, Counter, signed))!);
        JsonNode reviewer = UnsignedProperty(nested, 0)["cSig"]!;
        JsonNode previous = reviewer.DeepClone();
        for (int i = 0; i < 6; i++)
        {
            JsonObject property = new() { ["cSig"] = previous };
            previous = reviewer.DeepClone();
            previous["header"] = new JsonObject
            {
                ["etsiU"] = new JsonArray(Base64Url.EncodeToString(Encoding.UTF8.GetBytes(property.ToJsonString()))),
            };
        }

        jws["header"] = previous["header"]!.DeepClone();
        await VerifyMutation("bounded chain", true, true, false, false, false, false);

        foreach ((string url, string body) in new[]
        {
            (Counter, Source), (Sign + "&timestamp=only", Source), (Counter, bundle.ToJsonString()),
            (Sign, """{"resourceType":"Patient","active":true}"""),
        })
        {
            using HttpResponseMessage response = await client.PostAsync(url, new StringContent(body, Encoding.UTF8, Json));
            await AssertBadRequest(response);
        }

        string both = await Send(client, Counter + "&timestamp=true", signed);
        await Check(client, Path, both, "reviewer timestamp", true, true, true);
        string report = await Send(client, Path + "$verify", both);
        Assert.Contains("signature-value", report);
        Assert.Contains("timestamp", report);
        Assert.Contains("CN=Candle JAdES reviewer", report);
        Assert.Contains("CN=Candle Test TSA", report);
        Assert.Contains("genTime", report);
        Assert.Contains("atOrAfterIat", report);
        Assert.Contains("signerCertificateInPeriod", report);
    }

    /// <summary>Reject extensions that would normalize lexical JSON or bind mutable native evidence.</summary>
    [Fact]
    public async Task RejectMixedFormats()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        const string Path = "/fhir/r4/";
        string native = await Send(host.Client, Path + "$sign?format=jades", Source.Replace("1.10", "1e3"));
        string legacy = await Send(host.Client, Path + "$sign", Source);
        JsonNode legacyCounter = JsonNode.Parse(await Send(host.Client, Path + "$counter-sign", legacy))!["entry"]![2]!.DeepClone();
        JsonNode mixed = JsonNode.Parse(native)!;
        legacyCounter["resource"]!["target"]![1]!["reference"] = mixed["entry"]![1]!["fullUrl"]!.ToString();
        mixed["entry"]!.AsArray().Add(legacyCounter);
        string report = await Send(host.Client, Path + "$verify", mixed.ToJsonString());
        Assert.Contains("unsupported-target", Parts(report, "signature")[1].ToJsonString());

        foreach (string operation in new[] { "$sign", "$counter-sign" })
        {
            foreach (string format in new[] { "", "?format=xml", "?format=both", "?format=jades" })
            {
                using HttpResponseMessage response = await host.Client.PostAsync(Path + operation + format,
                    new StringContent(format == "?format=jades" ? legacy : native, Encoding.UTF8, Json));
                await AssertBadRequest(response);
                Assert.Contains("Cannot mix JAdES", await response.Content.ReadAsStringAsync());
            }
        }
    }

    /// <summary>Native verification reports unsupported inputs separately from failed cryptographic checks.</summary>
    [Fact]
    public async Task NativeVerificationStatuses()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        const string Path = "/fhir/r4/";
        string signed = await Send(host.Client, Path + "$sign?format=jades", Source);
        foreach ((string field, string status) in new[]
        {
            ("alg", "unsupported-algorithm"), ("crit", "unsupported-profile"),
            ("x5c", "key-unavailable"), ("target", "unsupported-target"),
        })
        {
            JsonNode bundle = JsonNode.Parse(signed)!;
            JsonNode jws = Detached(bundle);
            JsonObject header = JsonNode.Parse(Base64Url.DecodeFromChars(jws["protected"]!.ToString()))!.AsObject();
            switch (field)
            {
                case "alg": header["alg"] = "none"; break;
                case "crit": header["crit"] = new JsonArray("canon"); break;
                case "x5c": header.Remove("x5c"); break;
                case "target": bundle["entry"]![1]!["resource"]!["target"]![0]!["reference"] = "#unknown"; break;
            }

            jws["protected"] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header.ToJsonString()));
            Author(bundle)["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(jws.ToJsonString()));
            string report = await Send(host.Client, Path + "$verify", bundle.ToJsonString());
            Assert.False(Parts(report, "valid").Single()["valueBoolean"]!.GetValue<bool>());
            Assert.Contains(status, Parts(report, "signature").Single().ToJsonString());
        }
    }

    /// <summary>Simulate a pre-hook replacing or mutating the model with the same entry count.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectDivergentJadesModel(bool replace)
    {
        using candleR4::FhirCandle.Storage.VersionedFhirStore store = new();
        store.Init(new TenantConfiguration
        {
            FhirVersion = FhirCandle.Utils.FhirReleases.FhirSequenceCodes.R4,
            ControllerName = "r4",
            BaseUrl = "http://localhost/fhir/r4",
        });
        Bundle original = (Bundle)
            coreR4::Hl7.Fhir.Serialization.FhirJsonDeserializer.OSTRICH.DeserializeResource(Source);
        FhirRequestContext context = new(store, "POST", "http://localhost/fhir/r4/$sign?format=jades", original)
        {
            SourceContent = Source, SourceFormat = Json, UrlQuery = "format=jades",
        };
        Bundle body = replace ? (Bundle)original.DeepCopy() : original;
        body.Entry[0].Resource!.Id = "modified";
        candleR4::FhirCandle.Operations.OpSign operation = new();
        Assert.False(operation.DoOperation(context, store, null, null, body, out FhirResponseContext response));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("pre-operation", ((OperationOutcome)response.Outcome!).Issue.Single().Diagnostics);
    }

    /// <summary>Independent flattened JWS with the proposal's optional Signature fields omitted.</summary>
    [Theory]
    [InlineData("R4")]
    [InlineData("R4B")]
    [InlineData("R5")]
    public async Task ProposalInterop(string version)
    {
        await using CandleWebApplicationFactory host = Host(version);
        string path = "/fhir/" + version.ToLowerInvariant() + "/";
        const string Canon = "http://hl7.org/fhir/canonicalization/json-lexical";
        const string Name = "C=US, O=Example Hospital, CN=Dr Alice Author";
        const string Purpose = "1.2.840.10065.1.12.1.1";
        const string Payload = """{"resourceType":"Bundle","type":"document"}""";
        using ECDsa rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest rootRequest = new("CN=Test Issuer", rootKey, HashAlgorithmName.SHA256);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 root = rootRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));

        JsonNode IndependentJws(string subject, string purpose, string payload)
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256);
            using X509Certificate2 certificate = request.Create(root, now.AddDays(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(12));
            JsonObject header = new()
            {
                ["alg"] = "ES256",
                ["x5t#S256"] = Base64Url.EncodeToString(SHA256.HashData(certificate.RawData)),
                ["x5c"] = new JsonArray(Convert.ToBase64String(certificate.RawData), Convert.ToBase64String(root.RawData)),
                ["iat"] = now.ToUnixTimeSeconds(),
                ["srCms"] = JsonNode.Parse($$$"""[{"commId":{"id":"urn:oid:{{{purpose}}}"}}]"""),
            };
            if (purpose == Purpose)
            {
                header["canon"] = Canon;
            }

            string encoded = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header.ToJsonString()));
            byte[] signature = key.SignData(Encoding.ASCII.GetBytes(encoded + "." + payload), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return new JsonObject { ["protected"] = encoded, ["signature"] = Base64Url.EncodeToString(signature) };
        }

        JsonNode jws = IndependentJws("CN=Dr Alice Author, O=Example Hospital, C=US", Purpose,
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes(Payload)));
        JsonObject property = new()
        {
            ["cSig"] = IndependentJws("CN=Independent witness", "1.2.840.10065.1.12.1.2", jws["signature"]!.ToString()),
        };
        jws["header"] = new JsonObject
        {
            ["etsiU"] = new JsonArray(Base64Url.EncodeToString(Encoding.UTF8.GetBytes(property.ToJsonString()))),
        };
        string data = Convert.ToBase64String(Encoding.UTF8.GetBytes(jws.ToJsonString()));
        string bundle = $$$$"""
            {"resourceType":"Bundle","type":"document","entry":[{"fullUrl":"urn:uuid:558d6d23-6afb-40c8-842f-c99f9fde5303",
              "resource":{"resourceType":"Provenance","target":[{"reference":"#/"}],"occurredDateTime":"2026-09-23T22:34:52Z",
              "agent":[{"type":{"coding":[{"system":"urn:iso-astm:E1762-95:2013","code":"{{{{Purpose}}}}"}]},
                "who":{"identifier":{"system":"http://example.org/certificates","value":"{{{{Name}}}}"}}}],
              "signature":[{"targetFormat":"Application/FHIR+JSON; charset=UTF-8; Canonicalization=\"{{{{Canon}}}}\"",
                "sigFormat":"application/jose+json","data":"{{{{data}}}}"}]}}]}
            """;
        if (version != "R5")
        {
            bundle = bundle.Replace("\"occurredDateTime\"", "\"recorded\":\"2026-09-23T22:34:52Z\",\"occurredDateTime\"");
        }

        string report = await Send(host.Client, path + "$verify", bundle);
        Assert.True(Parts(report, "valid").Single()["valueBoolean"]!.GetValue<bool>(), report);
        Assert.False(Parts(report, "trusted").Single()["valueBoolean"]!.GetValue<bool>());
        JsonNode[] results = Parts(report, "signature");
        Assert.Equal(2, results.Length);
        Assert.Contains("CN=Independent witness", results[1].ToJsonString());
        Assert.Contains("urn:oid:1.2.840.10065.1.12.1.2", results[1].ToJsonString());
        Assert.Contains("x5t#S256", results[0].ToJsonString());
        Assert.Contains("iat", results[0].ToJsonString());
        static bool Flag(JsonNode record, string name) => record["part"]!.AsArray()
            .Single(part => part!["name"]!.ToString() == name)!["valueBoolean"]!.GetValue<bool>();
        Assert.True(Flag(results[0], "identityMatch"));
        report = await Send(host.Client, path + "$verify", bundle.Replace(Name, "C=US, CN=Dr Alice Author, O=Example Hospital"));
        JsonNode author = Parts(report, "signature")[0];
        Assert.False(Flag(author, "identityMatch"));
        Assert.True(Flag(author, "integrity"));
        Assert.True(Flag(author, "valid"));
    }
}
