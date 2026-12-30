// <copyright file="SignatureProfile.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using FhirCandle.Serialization;
using Hl7.Fhir.Model;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace FhirCandle.Operations;

/// <summary>Detached signatures for the interoperability track. Embedded keys establish integrity only.</summary>
internal static partial class SignatureProfile
{
    internal const string Jose = "application/jose";
    internal const string Dsig = "application/pkcs7-signature";
    internal const string JsonTarget = "application/fhir+json;canonicalization=\"http://hl7.org/fhir/canonicalization/json-xml\"";
    internal const string XmlTarget = "application/fhir+xml;canonicalization=\"http://hl7.org/fhir/canonicalization/xml\"";

    private static readonly XNamespace _ds = SignedXml.XmlDsigNamespaceUrl;
    private static readonly Lazy<X509Certificate2> _author = new(() => CreateKey("author"));
    private static readonly Lazy<X509Certificate2> _reviewer = new(() => CreateKey("reviewer"));
    internal const string Astm = "urn:iso-astm:E1762-95:2013";

    internal static string Subject(bool counter) => (counter ? _reviewer : _author).Value.Subject;

    // The older CI examples leave the URI unquoted. Admit that specific legacy form
    // alongside the quoted parameter, without relaxing comparison of the URI itself.
    internal static bool Supported(Hl7.Fhir.Model.Signature signature, out bool plainJson)
    {
        plainJson = false;
        bool xml = string.Equals(signature.SigFormat, Dsig, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(signature.SigFormat, "application/signature+xml", StringComparison.OrdinalIgnoreCase);
        if (!xml && !string.Equals(signature.SigFormat, Jose, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return SupportedTarget(signature, xml, false, out plainJson);
    }

    private static bool SupportedTarget(Hl7.Fhir.Model.Signature signature, bool xml, bool lexical, out bool plainJson)
    {
        plainJson = false;
        string[] fields = (signature.TargetFormat ?? string.Empty).Split(';', StringSplitOptions.TrimEntries);
        if (!fields[0].Equals(xml ? "application/fhir+xml" : "application/fhir+json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool found = false;
        bool charset = false;
        foreach (string field in fields.Skip(1))
        {
            string[] pair = field.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2)
            {
                return false;
            }

            string value = pair[1];
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            if (!charset && pair[0].Equals("charset", StringComparison.OrdinalIgnoreCase) &&
                value.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            {
                charset = true;
            }
            else if (!found && pair[0].Equals("canonicalization", StringComparison.OrdinalIgnoreCase) &&
                (lexical ? value == Lexical : value == (xml ? XmlTarget : JsonTarget).Split('"')[1] ||
                 (!xml && value == "http://hl7.org/fhir/canonicalization/json")))
            {
                plainJson = value.EndsWith("/json", StringComparison.Ordinal);
                found = true;
            }
            else
            {
                return false;
            }
        }

        return found;
    }

    private static X509Certificate2 CreateKey(string role)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new($"CN=Candle test {role}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static byte[] CanonicalXml(string xml, bool signedInfo = false)
    {
        XmlDocument document = new() { PreserveWhitespace = true, XmlResolver = null };
        using XmlReader reader = XmlReader.Create(new StringReader(xml), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        document.Load(reader);
        // C14N 1.1 changes xml:id inheritance and xml:base fixup for subsets.
        // Only canonicalize complete XML 1.0 documents (including standalone XHTML).
        // Reject inherited-context features and non-default element namespaces.
        foreach (XmlElement element in document.GetElementsByTagName("*"))
        {
            if ((!signedInfo && element.Prefix.Length != 0) || element.HasAttribute("xml:base") || element.HasAttribute("xml:id") ||
                element.Attributes.Cast<XmlAttribute>().Any(a => (a.Prefix == "xmlns" || a.Name == "xmlns") &&
                    a.Value.Length > 0 && !Uri.TryCreate(a.Value, UriKind.Absolute, out _)))
            {
                throw new ArgumentException("Unsupported XML namespace, xml:base or xml:id in signed content.");
            }
        }

        XmlDsigC14NTransform transform = new();
        transform.LoadInput(document);
        using Stream stream = (Stream)transform.GetOutput();
        using MemoryStream output = new();
        stream.CopyTo(output);
        return output.ToArray();
    }

    // JCS uses UTF-16 ordering and ECMAScript shortest round-trip number formatting.
    private static string Number(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new FormatException("Non-finite number.");
        }

        if (value == 0)
        {
            return "0";
        }

        string[] parts = value.ToString("R", CultureInfo.InvariantCulture).Split('E');
        if (parts.Length == 1)
        {
            return parts[0];
        }

        int exponent = int.Parse(parts[1], CultureInfo.InvariantCulture);
        if (exponent is < -6 or >= 21)
        {
            return parts[0] + "e" + (exponent >= 0 ? "+" : "") + exponent.ToString(CultureInfo.InvariantCulture);
        }

        string digits = parts[0].TrimStart('-').Replace(".", "");
        return (value < 0 ? "-" : "") + (exponent < 0
            ? "0." + new string('0', -1 - exponent) + digits
            : digits.PadRight(exponent + 1, '0'));
    }

    private static string Quote(string value)
    {
        StringBuilder result = new("\"");
        foreach (char c in value)
        {
            result.Append(c switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\b' => "\\b", '\f' => "\\f",
                '\n' => "\\n", '\r' => "\\r", '\t' => "\\t",
                < ' ' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }

        return result.Append('"').ToString();
    }

    private static string Json(JsonElement node, bool plain, bool lexical = false) => node.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", node.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => Quote(p.Name) + ":" + (!plain && p.Name == "div" && p.Value.ValueKind == JsonValueKind.String
                ? Quote(Encoding.UTF8.GetString(CanonicalXml(p.Value.GetString()!))) : Json(p.Value, plain, lexical)))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", node.EnumerateArray().Select(n => Json(n, plain, lexical))) + "]",
        JsonValueKind.Number => lexical ? node.GetRawText() : Number(node.GetDouble()),
        JsonValueKind.String => Quote(node.GetString()!),
        _ => node.GetRawText(),
    };

    private static string CanonicalJson(Resource resource, bool plain)
    {
        using JsonDocument document = JsonDocument.Parse(SerializationUtils.SerializeFhir(resource, "application/fhir+json", false));
        return Json(document.RootElement, plain);
    }

    private static byte[] Input(string header, Resource[] resources, bool plain = false)
    {
        string payload = resources.Length == 1 ? CanonicalJson(resources[0], plain) : "[" + string.Join(",", resources.Select(r => CanonicalJson(r, plain))) + "]";
        return Encoding.ASCII.GetBytes(header + "." + System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload)));
    }

    // Construct the only permitted SignedInfo from local resources. Never execute supplied
    // transforms, dereference a URI, or use certificate chain retrieval.
    private static XElement SignedInfo(Resource[] resources, string[] targets)
    {
        XElement info = new(_ds + "SignedInfo",
            new XElement(_ds + "CanonicalizationMethod", new XAttribute("Algorithm", SignedXml.XmlDsigC14NTransformUrl)),
            new XElement(_ds + "SignatureMethod", new XAttribute("Algorithm", SignedXml.XmlDsigRSASHA256Url)));
        for (int i = 0; i < resources.Length; i++)
        {
            string xml = SerializationUtils.SerializeFhir(resources[i], "application/fhir+xml", false);
            byte[] bytes = [.. "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"u8, .. CanonicalXml(xml)];
            info.Add(new XElement(_ds + "Reference", new XAttribute("URI", targets[i]),
                new XElement(_ds + "DigestMethod", new XAttribute("Algorithm", SignedXml.XmlDsigSHA256Url)),
                new XElement(_ds + "DigestValue", Convert.ToBase64String(SHA256.HashData(bytes)))));
        }

        return info;
    }

    internal static byte[] Sign(bool xml, Resource[] resources, string[] targets, bool counter, string purpose, DateTimeOffset when)
    {
        X509Certificate2 certificate = (counter ? _reviewer : _author).Value;
        using RSA key = certificate.GetRSAPrivateKey()!;
        string x5c = Convert.ToBase64String(certificate.RawData);
        if (!xml)
        {
            string header = System.Buffers.Text.Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
            {
                typ = "JOSE",
                alg = "RS256",
                x5c = new[] { x5c },
                srCms = new[] { new { commId = new { id = "urn:oid:" + purpose } } },
                sigT = when.UtcDateTime,
                canon = "http://hl7.org/fhir/canonicalization/json-xml",
            }));
            byte[] signature = key.SignData(Input(header, resources), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return Encoding.ASCII.GetBytes(header + ".." + System.Buffers.Text.Base64Url.EncodeToString(signature));
        }

        XElement info = SignedInfo(resources, targets);
        byte[] value = key.SignData(CanonicalXml(info.ToString(SaveOptions.DisableFormatting)), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        XElement envelope = new(_ds + "Signature", info,
            new XElement(_ds + "SignatureValue", Convert.ToBase64String(value)),
            new XElement(_ds + "KeyInfo", new XElement(_ds + "X509Data", new XElement(_ds + "X509Certificate", x5c))));
        return Encoding.UTF8.GetBytes(envelope.ToString(SaveOptions.DisableFormatting));
    }

    internal static bool Verify(Provenance provenance, Hl7.Fhir.Model.Signature signature, Resource[] resources, string[] targets,
        bool plainJson, out string status)
    {
        status = "invalid";
        if (signature.Data is not { Length: > 0 } bytes || provenance.Agent.Count != 1 ||
            signature.Type is not [{ System: Astm, Code: { Length: > 0 } purpose }] ||
            provenance.Agent[0].Type?.Coding.Where(c => c.System == Astm).Select(c => c.Code).SequenceEqual([purpose]) != true ||
            provenance.Occurred is not FhirDateTime occurred || signature.When != occurred.ToDateTimeOffset(TimeSpan.Zero))
        {
            return false;
        }

        string certificate;
        byte[] input;
        byte[] value;
        if (string.Equals(signature.SigFormat, Jose, StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = Encoding.UTF8.GetString(bytes).Split('.');
            if (parts.Length != 3 || parts[1].Length != 0)
            {
                return false;
            }

            using JsonDocument header = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[0]));
            JsonElement root = header.RootElement;
            if (root.GetProperty("alg").GetString() != "RS256")
            {
                status = "unsupported-algorithm";
                return false;
            }

            if (root.TryGetProperty("b64", out _) || (root.TryGetProperty("crit", out JsonElement critical) &&
                critical.EnumerateArray().Any(c => c.GetString() is not ("sigT" or "srCms" or "canon") ||
                    !root.TryGetProperty(c.GetString()!, out _))))
            {
                status = "unsupported-profile";
                return false;
            }

            if (!root.TryGetProperty("x5c", out JsonElement chain) || chain.GetArrayLength() == 0)
            {
                status = "key-unavailable";
                return false;
            }

            JsonElement commitments = root.GetProperty("srCms");
            if (commitments.GetArrayLength() != 1 ||
                commitments[0].GetProperty("commId").GetProperty("id").GetString() != "urn:oid:" + purpose ||
                (root.TryGetProperty("sigT", out JsonElement time) && time.GetDateTimeOffset() != signature.When))
            {
                return false;
            }

            if (root.TryGetProperty("canon", out JsonElement canon) &&
                canon.GetString() != (plainJson ? "http://hl7.org/fhir/canonicalization/json" : "http://hl7.org/fhir/canonicalization/json-xml"))
            {
                return false;
            }

            certificate = chain[0].GetString()!;
            input = Input(parts[0], resources, plainJson);
            value = System.Buffers.Text.Base64Url.DecodeFromChars(parts[2]);
            if (System.Buffers.Text.Base64Url.EncodeToString(value) != parts[2])
            {
                return false;
            }
        }
        else
        {
            using XmlReader reader = XmlReader.Create(new MemoryStream(bytes), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            XmlDocument document = new() { PreserveWhitespace = true, XmlResolver = null };
            document.Load(reader);
            XmlElement envelope = document.DocumentElement!;
            XmlElement[] children = envelope.ChildNodes.OfType<XmlElement>().ToArray();
            if (envelope.LocalName != "Signature" || envelope.NamespaceURI != _ds.NamespaceName ||
                children.Length != 3 || children.Any(e => e.NamespaceURI != _ds.NamespaceName) ||
                children[0].LocalName != "SignedInfo" || children[1].LocalName != "SignatureValue" || children[2].LocalName != "KeyInfo")
            {
                status = "unsupported-profile";
                return false;
            }

            // Preserve the received prefixes and whitespace. Inclusive canonicalization
            // also includes namespace declarations inherited from the Signature root.
            XmlElement info = children[0];
            foreach (XmlAttribute attribute in envelope.Attributes)
            {
                if (attribute.Prefix == "xml")
                {
                    status = "unsupported-profile";
                    return false;
                }

                if ((attribute.Prefix == "xmlns" || attribute.Name == "xmlns") && !info.HasAttribute(attribute.Name))
                {
                    info.SetAttribute(attribute.Name, attribute.Value);
                }
            }

            XElement received = XElement.Parse(info.OuterXml);
            XElement expected = SignedInfo(resources, targets);
            if (!received.Elements().Select(e => e.Name).SequenceEqual(expected.Elements().Select(e => e.Name)))
            {
                return false;
            }

            foreach ((XElement actual, XElement local) in received.Elements().Zip(expected.Elements()))
            {
                if (local.Name == _ds + "Reference")
                {
                    if ((string?)actual.Attribute("URI") != (string?)local.Attribute("URI"))
                    {
                        return false;
                    }

                    if (!actual.Elements().Select(e => e.Name).SequenceEqual([_ds + "DigestMethod", _ds + "DigestValue"]))
                    {
                        status = "unsupported-profile";
                        return false;
                    }

                    if ((string?)actual.Element(_ds + "DigestMethod")!.Attribute("Algorithm") != SignedXml.XmlDsigSHA256Url)
                    {
                        status = "unsupported-algorithm";
                        return false;
                    }

                    if (actual.Element(_ds + "DigestValue")!.Value.Trim() != local.Element(_ds + "DigestValue")!.Value)
                    {
                        return false;
                    }
                }
                else if (actual.HasElements || (string?)actual.Attribute("Algorithm") != (string?)local.Attribute("Algorithm"))
                {
                    status = "unsupported-algorithm";
                    return false;
                }
            }

            input = CanonicalXml(info.OuterXml, signedInfo: true);
            value = Convert.FromBase64String(children[1].InnerText);
            XmlNodeList certificates = children[2].GetElementsByTagName("X509Certificate", _ds.NamespaceName);
            if (certificates.Count == 0)
            {
                status = "key-unavailable";
                return false;
            }

            certificate = certificates[0]!.InnerText;
        }

        using X509Certificate2 embedded = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certificate));
        using RSA? key = embedded.GetRSAPublicKey();
        return (signature.Who as ResourceReference)?.Identifier?.Value == embedded.Subject &&
            provenance.Agent[0].Who?.Identifier?.Value == embedded.Subject &&
            key is { KeySize: >= 2048 and <= 8192 } && key.VerifyData(input, value, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }
}
