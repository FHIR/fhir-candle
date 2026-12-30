// <copyright file="DigitalSignatureTests.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using FhirCandle.Configuration;
using FhirCandle.Models;
using FhirCandle.Utils;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Xunit;
using Xunit.Abstractions;

namespace fhir.candle.Tests.Controllers;

/// <summary>Track scenarios over Candle's real HTTP serialization and operation dispatch.</summary>
public sealed partial class DigitalSignatureTests(ITestOutputHelper output)
{
    private const string Json = "application/fhir+json";
    private const string Xml = "application/fhir+xml";
    private const string Source = """
        {"resourceType":"Bundle","type":"collection","entry":[{"fullUrl":"urn:uuid:8a4b40ce-dedf-4ea4-97d4-b331f4900560",
        "resource":{"resourceType":"Observation","status":"final","code":{"text":"reading"},"valueQuantity":{"value":1.10}}}]}
        """;

    private static CandleWebApplicationFactory Host(string version) => new(
    [
        new TenantConfiguration
        {
            FhirVersion = Enum.Parse<FhirReleases.FhirSequenceCodes>(version),
            ControllerName = version.ToLowerInvariant(),
            BaseUrl = "http://localhost/fhir/" + version.ToLowerInvariant(),
            AllowExistingId = true,
            AllowCreateAsUpdate = true,
        },
    ]);

    private static async Task<string> Send(HttpClient client, string path, string? body, string accept = Json, HttpMethod? method = null)
    {
        using HttpRequestMessage request = new(method ?? HttpMethod.Post, path);
        request.Headers.Accept.ParseAdd(accept);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, body.TrimStart().StartsWith('<') ? Xml : Json);
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        string content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, response.StatusCode + " " + content);
        return content;
    }

    private static JsonNode[] Parts(string report, string name) => JsonNode.Parse(report)!["parameter"]!.AsArray()
        .OfType<JsonNode>().Where(p => p["name"]!.ToString() == name).ToArray();

    private async Task Check(HttpClient client, string path, string body, string label, params bool[] expected)
    {
        string report = await Send(client, path + "$verify", body);
        JsonNode[] signatures = Parts(report, "signature");
        Assert.Equal(expected.Length, signatures.Length);
        Assert.False(Parts(report, "trusted").Single()["valueBoolean"]!.GetValue<bool>());
        Assert.Equal(expected.All(v => v), Parts(report, "valid").Single()["valueBoolean"]!.GetValue<bool>());
        for (int i = 0; i < signatures.Length; i++)
        {
            JsonArray parts = signatures[i]["part"]!.AsArray();
            output.WriteLine($"Signer=Candle Verifier=Candle Source=own {path} {label} {parts}");
            Assert.Equal(expected[i], parts.Single(p => p!["name"]!.ToString() == "valid")!["valueBoolean"]!.GetValue<bool>());
        }
    }

    /// <summary>Record A-E, format conversions and the effect of editing the first signature.</summary>
    [Theory]
    [InlineData("R4", "json")]
    [InlineData("R4", "xml")]
    [InlineData("R4", "both")]
    [InlineData("R4B", "json")]
    [InlineData("R4B", "xml")]
    [InlineData("R4B", "both")]
    [InlineData("R5", "json")]
    [InlineData("R5", "xml")]
    [InlineData("R5", "both")]
    public async Task BundleTrack(string version, string format)
    {
        await using CandleWebApplicationFactory host = Host(version);
        HttpClient client = host.Client;
        string path = "/fhir/" + version.ToLowerInvariant() + "/";
        string sign = path + "$sign?format=" + format;
        bool[] pass = format == "both" ? [true, true] : [true];
        bool[] fail = pass.Select(_ => false).ToArray();
        string signed = await Send(client, sign, Source);
        await Check(client, path, signed, "original", pass);
        await Check(client, path, signed.Replace("reading", "edited"), "A", fail);
        JsonObject reordered = new(JsonNode.Parse(signed)!.AsObject().Reverse().Select(p =>
            KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        await Check(client, path, reordered.ToJsonString().Replace("{", "{ \n "), "B", pass);
        JsonNode bundle = JsonNode.Parse(signed)!;
        JsonArray entries = bundle["entry"]!.AsArray();
        JsonNode first = entries[1]!["resource"]!["signature"]![0]!;
        string data = first["data"]!.ToString();
        first["data"] = Corrupt(data);
        await Check(client, path, bundle.ToJsonString(), "C", format == "both" ? [false, true] : fail);
        first["data"] = data;
        Assert.Contains("1.10", signed);
        await Check(client, path, signed.Replace("1.10", "1.1"), "D", format switch
        {
            "both" => [true, false], "json" => [true], _ => [false],
        });
        entries.Add(JsonNode.Parse("""{"resource":{"resourceType":"Provenance","target":[{"reference":"#/"}],"recorded":"2026-01-01T00:00:00Z","agent":[{"who":{"display":"other"}}]}}"""));
        await Check(client, path, bundle.ToJsonString(), "E", pass);

        string xml = await Send(client, sign, Source, Xml);
        await Check(client, path, xml, "JSON to XML", pass);
        await Check(client, path, xml.Replace("reading", "edited"), "XML A", fail);
        XDocument tree = XDocument.Parse(xml);
        await Check(client, path, tree.ToString(), "XML B", pass);
        foreach (XElement field in tree.Descendants(XName.Get("data", "http://hl7.org/fhir")))
        {
            field.SetAttributeValue("value", Corrupt(field.Attribute("value")!.Value));
        }

        await Check(client, path, tree.ToString(), "XML C", fail);
        string fromXml = await Send(client, sign, """
            <Bundle xmlns="http://hl7.org/fhir">
              <type value="collection"/>
              <entry>
                <fullUrl value="urn:uuid:8a4b40ce-dedf-4ea4-97d4-b331f4900560"/>
                <resource><Patient>
                  <text><status value="generated"/><div xmlns="http://www.w3.org/1999/xhtml"><p>Example</p></div></text>
                  <active value="true"/>
                </Patient></resource>
              </entry>
            </Bundle>
            """);
        await Check(client, path, fromXml, "XML to JSON", pass);
        string counter = await Send(client, path + "$counter-sign?format=" + format, xml);
        await Check(client, path, counter, "XML to JSON counter", [.. pass, .. pass]);
        await Check(client, path, counter.Replace("reading", "changed"), "counter A", [.. fail, .. fail]);
        JsonArray chain = JsonNode.Parse(counter)!["entry"]!.AsArray();
        string covered = chain[1]!["fullUrl"]!.ToString();
        Assert.Equal(covered, chain[2]!["resource"]!["target"]![1]!["reference"]!.ToString());
        Assert.Contains(covered, Parts(await Send(client, path + "$verify", counter), "signature").Last().ToJsonString());
        JsonNode edited = JsonNode.Parse(counter)!;
        edited["entry"]![1]!["resource"]!["signature"]![0]!["id"] = "later-addition";
        await Check(client, path, edited.ToJsonString(), "later addition", [.. pass, .. fail]);
    }

    private static async Task AssertBadRequest(HttpResponseMessage response)
    {
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Equal("OperationOutcome", JsonNode.Parse(body)!["resourceType"]!.ToString());
    }

    private static string Corrupt(string data)
    {
        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(data));
        if (decoded.StartsWith('<'))
        {
            XElement xml = XElement.Parse(decoded);
            XElement value = xml.Element(XName.Get("SignatureValue", SignedXml.XmlDsigNamespaceUrl))!;
            byte[] signature = Convert.FromBase64String(value.Value);
            signature[0] ^= 1;
            value.Value = Convert.ToBase64String(signature);
            decoded = xml.ToString(SaveOptions.DisableFormatting);
        }
        else
        {
            string[] parts = decoded.Split('.');
            byte[] signature = Base64Url.DecodeFromChars(parts[2]);
            signature[0] ^= 1;
            decoded = parts[0] + ".." + Base64Url.EncodeToString(signature);
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(decoded));
    }

    /// <summary>Verify peer signatures independently constructed with a fresh certificate and fixed payload bytes.</summary>
    [Fact]
    public async Task ExternalSignatures()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        const string Path = "/fhir/r4/";
        const string SourceJson = """{"resourceType":"Bundle","type":"collection"}""";
        JsonNode bundle = JsonNode.Parse(await Send(host.Client, Path + "$sign?format=both", SourceJson))!;
        JsonNode provenance = bundle["entry"]![0]!["resource"]!;
        JsonNode signatures = provenance["signature"]!;
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=Peer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        string x5c = Convert.ToBase64String(certificate.RawData);
        provenance["agent"]![0]!["who"]!["identifier"]!["value"] = certificate.Subject;
        foreach (JsonNode? signature in signatures.AsArray())
        {
            signature!["who"]!["identifier"]!["value"] = certificate.Subject;
        }

        signatures[0]!["targetFormat"] = "application/fhir+json;canonicalization=http://hl7.org/fhir/canonicalization/json";
        JsonNode header = JsonNode.Parse("""
            {"alg":"RS256","crit":["sigT"],"srCms":[{"commId":{"id":"urn:oid:1.2.840.10065.1.12.1.1"}}]}
            """)!;
        header["x5c"] = new JsonArray(x5c);
        header["sigT"] = signatures[0]!["when"]!.DeepClone();
        string protectedPart = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header.ToJsonString()));
        byte[] input = Encoding.ASCII.GetBytes(protectedPart + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(SourceJson)));
        string value = Base64Url.EncodeToString(rsa.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        signatures[0]!["data"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(protectedPart + ".." + value));

        string digest = Convert.ToBase64String(SHA256.HashData("""
            <?xml version="1.0" encoding="UTF-8"?><Bundle xmlns="http://hl7.org/fhir"><type value="collection"></type></Bundle>
            """u8));
        string info = $"""
            <ds:SignedInfo><ds:CanonicalizationMethod Algorithm="http://www.w3.org/TR/2001/REC-xml-c14n-20010315"></ds:CanonicalizationMethod><ds:SignatureMethod Algorithm="http://www.w3.org/2001/04/xmldsig-more#rsa-sha256"></ds:SignatureMethod><ds:Reference URI="#/"><ds:DigestMethod Algorithm="http://www.w3.org/2001/04/xmlenc#sha256"></ds:DigestMethod><ds:DigestValue>{digest}</ds:DigestValue></ds:Reference></ds:SignedInfo>
            """;
        const string Namespaces = """xmlns:ds="http://www.w3.org/2000/09/xmldsig#" xmlns:other="urn:example:other" """;
        byte[] canonical = Encoding.UTF8.GetBytes(info.Replace("<ds:SignedInfo>", $"<ds:SignedInfo {Namespaces.Trim()}>"));
        string signatureValue = Convert.ToBase64String(rsa.SignData(canonical, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        string envelope = $"""
            <ds:Signature {Namespaces}>{info}<ds:SignatureValue>{signatureValue}</ds:SignatureValue><ds:KeyInfo><ds:X509Data><ds:X509Certificate>{x5c}</ds:X509Certificate></ds:X509Data></ds:KeyInfo></ds:Signature>
            """;
        signatures[1]!["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(envelope));
        signatures[1]!["sigFormat"] = "application/signature+xml";
        await Check(host.Client, Path, bundle.ToJsonString(), "peer", true, true);
        foreach ((string invalid, string status) in new[]
        {
            ("""{"alg":"ES256"}""", "unsupported-algorithm"),
            ("""{"alg":"RS256","crit":["unknown"]}""", "unsupported-profile"),
            ("""{"alg":"RS256","kid":"unresolved"}""", "key-unavailable"),
        })
        {
            string compact = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(invalid)) + ".." + value;
            signatures[0]!["data"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(compact));
            Assert.Contains(status, await Send(host.Client, Path + "$verify", bundle.ToJsonString()));
        }
    }

    /// <summary>Verify both detached formats against fixed, independently serialized payloads.</summary>
    [Fact]
    public async Task DetachedBytes()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        string signed = await Send(host.Client, "/fhir/r4/$sign?format=both", """{"resourceType":"Bundle","type":"collection"}""");
        JsonNode signatures = JsonNode.Parse(signed)!["entry"]![0]!["resource"]!["signature"]!;
        string[] parts = Encoding.ASCII.GetString(Convert.FromBase64String(signatures[0]!["data"]!.ToString())).Split('.');
        Assert.Empty(parts[1]);
        JsonNode header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(header["x5c"]![0]!.ToString()));
        Assert.Equal(certificate.Subject, signatures[0]!["who"]!["identifier"]!["value"]!.ToString());
        Assert.Equal("urn:oid:1.2.840.10065.1.12.1.1", header["srCms"]![0]!["commId"]!["id"]!.ToString());
        using RSA rsa = certificate.GetRSAPublicKey()!;
        string payload = Base64Url.EncodeToString("""{"resourceType":"Bundle","type":"collection"}"""u8);
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + payload), Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        XmlDocument document = new() { XmlResolver = null };
        document.LoadXml(Encoding.UTF8.GetString(Convert.FromBase64String(signatures[1]!["data"]!.ToString())));
        SignedXml dsig = new();
        dsig.LoadXml(document.DocumentElement!);
        Reference reference = Assert.IsType<Reference>(Assert.Single(dsig.SignedInfo!.References));
        Assert.Equal("#/", reference.Uri);
        Assert.Equal(SHA256.HashData("""<?xml version="1.0" encoding="UTF-8"?><Bundle xmlns="http://hl7.org/fhir"><type value="collection"></type></Bundle>"""u8),
            reference.DigestValue);
        XmlDocument info = new() { XmlResolver = null };
        info.LoadXml(document.DocumentElement!.FirstChild!.OuterXml);
        XmlDsigC14NTransform transform = new();
        transform.LoadInput(info);
        using Stream input = (Stream)transform.GetOutput();
        Assert.True(rsa.VerifyData(input, dsig.SignatureValue!, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    /// <summary>Verify the sorted JSON array of two targets without using Candle's canonicalizer.</summary>
    [Fact]
    public async Task IndependentCounter()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        const string Original = """{"resourceType":"Bundle","type":"collection"}""";
        string signed = await Send(host.Client, "/fhir/r4/$sign", Original);
        string counter = await Send(host.Client, "/fhir/r4/$counter-sign", signed);
        JsonNode entries = JsonNode.Parse(counter)!["entry"]!;
        JsonNode author = entries[0]!["resource"]!;
        JsonNode reviewer = entries[1]!["resource"]!;
        string[] parts = Encoding.ASCII.GetString(Convert.FromBase64String(reviewer["signature"]![0]!["data"]!.ToString())).Split('.');
        JsonNode header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
        Assert.Equal("urn:oid:1.2.840.10065.1.12.1.5", header["srCms"]![0]!["commId"]!["id"]!.ToString());
        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(header["x5c"]![0]!.ToString()));
        using RSA rsa = certificate.GetRSAPublicKey()!;
        string ordered = Sort(author).ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        string payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"[{Original},{ordered}]"));
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + payload), Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        static JsonNode Sort(JsonNode node) => node switch
        {
            JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => KeyValuePair.Create<string, JsonNode?>(p.Key, Sort(p.Value!)))),
            JsonArray array => new JsonArray(array.Select(n => Sort(n!)).ToArray()),
            _ => node.DeepClone(),
        };
    }

    /// <summary>Fixed canonical XHTML bytes cover attribute ordering, entity escaping and empty tags.</summary>
    [Fact]
    public async Task NarrativeVector()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        const string Input = """
            {"resourceType":"ValueSet","text":{"status":"generated","div":"<div xmlns='http://www.w3.org/1999/xhtml'><p title='test' class='a'>A &amp; B<br/></p></div>"},"url":"urn:example:vs","status":"active"}
            """;
        string signed = await Send(host.Client, "/fhir/r4/$sign?format=both", Input);
        JsonNode signatures = JsonNode.Parse(signed)!["entry"]![1]!["resource"]!["signature"]!;
        string[] parts = Encoding.ASCII.GetString(Convert.FromBase64String(signatures[0]!["data"]!.ToString())).Split('.');
        JsonNode header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(header["x5c"]![0]!.ToString()));
        using RSA rsa = certificate.GetRSAPublicKey()!;
        string payload = Base64Url.EncodeToString("""
            {"resourceType":"ValueSet","status":"active","text":{"div":"<div xmlns=\"http://www.w3.org/1999/xhtml\"><p class=\"a\" title=\"test\">A &amp; B<br></br></p></div>","status":"generated"},"url":"urn:example:vs"}
            """u8);
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + payload), Base64Url.DecodeFromChars(parts[2]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        XmlDocument document = new() { XmlResolver = null };
        document.LoadXml(Encoding.UTF8.GetString(Convert.FromBase64String(signatures[1]!["data"]!.ToString())));
        SignedXml dsig = new();
        dsig.LoadXml(document.DocumentElement!);
        Reference reference = Assert.IsType<Reference>(Assert.Single(dsig.SignedInfo!.References));
        Assert.Equal(SHA256.HashData("""
            <?xml version="1.0" encoding="UTF-8"?><ValueSet xmlns="http://hl7.org/fhir"><text><status value="generated"></status><div xmlns="http://www.w3.org/1999/xhtml"><p class="a" title="test">A &amp; B<br></br></p></div></text><url value="urn:example:vs"></url><status value="active"></status></ValueSet>
            """u8), reference.DigestValue);
        using HttpResponseMessage rejected = await host.Client.PostAsync("/fhir/r4/$sign",
            new StringContent(Input.Replace("<p ", "<p xml:base='https://example.org/' "), Encoding.UTF8, Json));
        await AssertBadRequest(rejected);
        using HttpResponseMessage malformed = await host.Client.PostAsync("/fhir/r4/$sign",
            new StringContent(Input.Replace("</p>", "</span>"), Encoding.UTF8, Json));
        await AssertBadRequest(malformed);
    }

    /// <summary>Accept MIME spelling variants but reject altered identity or protected purpose.</summary>
    [Fact]
    public async Task ExternalMetadata()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        const string Path = "/fhir/r4/";
        string signed = await Send(host.Client, Path + "$sign?format=both", Source);
        JsonNode bundle = JsonNode.Parse(signed)!;
        JsonNode signatures = bundle["entry"]![1]!["resource"]!["signature"]!;
        signatures[0]!["targetFormat"] = "Application/FHIR+JSON; charset=UTF-8; Canonicalization = http://hl7.org/fhir/canonicalization/json-xml";
        signatures[1]!["targetFormat"] = "application/fhir+xml; canonicalization=http://hl7.org/fhir/canonicalization/xml";
        await Check(host.Client, Path, bundle.ToJsonString(), "legacy MIME", true, true);
        await Check(host.Client, Path, signed.Replace("CN=Candle test author", "CN=Other"), "identity", false, false);
        await Check(host.Client, Path, signed.Replace("1.2.840.10065.1.12.1.1", "1.2.840.10065.1.12.1.5"), "commitment", false, true);
        foreach (string type in new[] { "batch", "transaction" })
        {
            using HttpResponseMessage rejected = await host.Client.PostAsync(Path + "$sign",
                new StringContent(Source.Replace("collection", type), Encoding.UTF8, Json));
            await AssertBadRequest(rejected);
        }
    }

    /// <summary>Reject unsupported encodings, unresolved targets and XML document types.</summary>
    [Fact]
    public async Task UnsupportedInputs()
    {
        await using CandleWebApplicationFactory host = Host("R4");
        const string Path = "/fhir/r4/";
        string signed = await Send(host.Client, Path + "$sign?format=xml", Source);
        string unsupported = signed.Replace("application/pkcs7-signature", "application/jose+json");
        Assert.Contains("unsupported-format", await Send(host.Client, Path + "$verify", unsupported));
        string counter = await Send(host.Client, Path + "$counter-sign", signed);
        await Check(host.Client, Path, counter, "mixed", true, true);
        JsonNode chain = JsonNode.Parse(counter)!;
        chain["entry"]![2]!["resource"]!["target"]![1]!["reference"] = "https://example.invalid/unresolved";
        Assert.Contains("unsupported-target", await Send(host.Client, Path + "$verify", chain.ToJsonString()));
        JsonNode bundle = JsonNode.Parse(signed)!;
        bundle["entry"]![1]!["resource"]!["signature"]![0]!["data"] =
            Convert.ToBase64String("""<!DOCTYPE x SYSTEM "https://example.invalid/dtd"><x/>"""u8);
        await Check(host.Client, Path, bundle.ToJsonString(), "DTD", false);
    }

    /// <summary>Store a signed canonical collection and verify it after the host adds Bundle metadata.</summary>
    [Theory]
    [InlineData("R4")]
    [InlineData("R4B")]
    [InlineData("R5")]
    public async Task Distribution(string version)
    {
        await using CandleWebApplicationFactory host = Host(version);
        HttpClient client = host.Client;
        string path = "/fhir/" + version.ToLowerInvariant() + "/";
        string signed = await Send(client, path + "$sign?format=both",
            """{"resourceType":"ValueSet","url":"https://example.org/vs","status":"active","name":"Original"}""");
        JsonNode extra = JsonNode.Parse(signed)!;
        extra["entry"]!.AsArray().Add(JsonNode.Parse("""{"fullUrl":"urn:uuid:7ffb7690-6c50-4901-b997-1a18d6bb62d5","resource":{"resourceType":"Patient","active":true}}"""));
        string scoped = await Send(client, path + "$verify", extra.ToJsonString());
        Assert.True(Parts(scoped, "valid").Single()["valueBoolean"]!.GetValue<bool>());
        Assert.All(Parts(scoped, "signature"), part => Assert.Contains("canonical-resource", part.ToJsonString()));
        string additional = await Send(client, path + "$sign", signed);
        await Check(client, path, additional, "additional Bundle signature", true, true, true);
        string route = path + "Bundle/distribution";
        JsonNode envelope = JsonNode.Parse(signed)!;
        envelope["id"] = "distribution";
        await Send(client, route, envelope.ToJsonString(), Json, HttpMethod.Put);
        string hosted = await Send(client, route, null, Json, HttpMethod.Get);
        Assert.NotNull(JsonNode.Parse(hosted)!["meta"]);
        await Check(client, path, hosted, "REST id/meta", true, true);
        await Check(client, path, hosted.Replace("Original", "Changed"), "canonical A", false, false);
        foreach ((string field, string value) in new[]
        {
            ("id", "\"new-id\""),
            ("meta", """{"versionId":"2"}"""),
            ("text", """{"status":"generated","div":"<div xmlns='http://www.w3.org/1999/xhtml'>new</div>"}"""),
        })
        {
            JsonNode edited = JsonNode.Parse(hosted)!;
            edited["entry"]![0]!["resource"]![field] = JsonNode.Parse(value);
            await Check(client, path, edited.ToJsonString(), "canonical " + field, false, false);
        }

        string definition = await Send(client, path + "$sign?format=both",
            """{"resourceType":"StructureDefinition","url":"https://example.org/sd","name":"Test","status":"active","kind":"resource","abstract":false,"type":"Patient","baseDefinition":"http://hl7.org/fhir/StructureDefinition/Patient","derivation":"constraint"}""");
        JsonNode snapshot = JsonNode.Parse(definition)!;
        snapshot["entry"]![0]!["resource"]!["snapshot"] = JsonNode.Parse("""{"element":[{"id":"Patient","path":"Patient"}]}""");
        await Check(client, path, snapshot.ToJsonString(), "canonical snapshot", false, false);
    }
}
