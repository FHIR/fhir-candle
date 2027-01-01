// <copyright file="JadesTimestamp.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace FhirCandle.Operations;

/// <summary>Local RFC 3161 test authority. No chain or trust evaluation.</summary>
internal static class JadesTimestamp
{
    private static readonly Lazy<X509Certificate2> _authority = new(CreateAuthority);

    private static X509Certificate2 CreateAuthority()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=Candle Test TSA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.8") }, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    // ETSI TS 119 182-1 §5.3.4 uses the encoded signature text, unlike cSig.
    internal static JsonObject Issue(string signature)
    {
        X509Certificate2 certificate = _authority.Value;
        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] = (byte)((serial[0] & 0x7f) | 1);
        Rfc3161TimestampTokenInfo info = new(new Oid("1.3.6.1.4.1.32473.1"), new Oid("2.16.840.1.101.3.4.2.1"),
            SHA256.HashData(Encoding.ASCII.GetBytes(signature)), serial, DateTimeOffset.UtcNow);
        SignedCms cms = new(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), info.Encode()));
        CmsSigner signer = new(certificate) { IncludeOption = X509IncludeOption.EndCertOnly };

        // SigningCertificateV2 with one ESSCertIDv2 (default hash algorithm SHA-256).
        AsnWriter writer = new(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence())
        {
            writer.WriteOctetString(SHA256.HashData(certificate.RawData));
        }

        Oid oid = new("1.2.840.113549.1.9.16.2.47");
        signer.SignedAttributes.Add(new AsnEncodedData(oid, writer.Encode()));
        cms.ComputeSignature(signer, silent: true);
        return new JsonObject
        {
            ["sigTst"] = new JsonObject
            {
                ["tstTokens"] = new JsonArray(new JsonObject { ["val"] = Convert.ToBase64String(cms.Encode()) }),
            },
        };
    }

    internal static bool Verify(JsonObject stamp, string signature, out string? subject, out DateTimeOffset generated)
    {
        subject = null;
        generated = default;
        if (stamp.Count != 1 || stamp["tstTokens"] is not JsonArray { Count: 1 } tokens ||
            tokens[0] is not JsonObject { Count: 1 } token || token["val"] is not JsonValue value)
        {
            return false;
        }

        byte[] der = Convert.FromBase64String(value.GetValue<string>());
        if (Rfc3161TimestampToken.TryDecode(der, out Rfc3161TimestampToken? decoded, out int consumed) &&
            consumed == der.Length && decoded.TokenInfo.HashAlgorithmId.Value == "2.16.840.1.101.3.4.2.1" &&
            decoded.VerifySignatureForData(Encoding.ASCII.GetBytes(signature), out X509Certificate2? signer))
        {
            subject = signer.Subject;
            generated = decoded.TokenInfo.Timestamp;
            return true;
        }

        return false;
    }
}
