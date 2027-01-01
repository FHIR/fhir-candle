// <copyright file="OpSign.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using FhirCandle.Models;
using Hl7.Fhir.Model;
using System.Net;
using System.Text.Json.Nodes;
using FhirCandle.Serialization;
using System.Web;
using static FhirCandle.Operations.SignatureProfile;
using Release = FhirCandle.Utils.FhirReleases.FhirSequenceCodes;

namespace FhirCandle.Operations;

/// <summary>Countersign a JAdES signature value or sign the Bundle and last signing Provenance.</summary>
public sealed class OpCounterSign : OpSign
{
    /// <inheritdoc/>
    public override string OperationName => "$counter-sign";
}

/// <summary>Check embedded signatures without asserting identity or certificate trust.</summary>
public sealed class OpVerify : OpSign
{
    /// <inheritdoc/>
    public override string OperationName => "$verify";
}

/// <summary>Sign a Bundle or package a single canonical resource for distribution.</summary>
public class OpSign : IFhirOperation
{
    /// <inheritdoc/>
    public virtual string OperationName => "$sign";
    /// <inheritdoc/>
    public string OperationVersion => "1.0.0";
    /// <inheritdoc/>
    public Dictionary<Release, string> CanonicalByFhirVersion =>
        new[] { Release.R4, Release.R4B, Release.R5 }.ToDictionary(v => v, v => $"https://fhir-candle.org/OperationDefinition/{OperationName[1..]}");
    /// <inheritdoc/>
    public bool IsNamedQuery => false;
    /// <inheritdoc/>
    public bool AffectsState => false;
    /// <inheritdoc/>
    public bool AllowGet => false;
    /// <inheritdoc/>
    public bool AllowPost => true;
    /// <inheritdoc/>
    public bool AllowSystemLevel => true;
    /// <inheritdoc/>
    public bool AllowResourceLevel => false;
    /// <inheritdoc/>
    public bool AllowInstanceLevel => false;
    /// <inheritdoc/>
    public bool AcceptsNonFhir => false;
    /// <inheritdoc/>
    public bool ReturnsNonFhir => false;
    /// <inheritdoc/>
    public string RequiresPackage => string.Empty;
    /// <inheritdoc/>
    public HashSet<string> SupportedResources => [];

    /// <inheritdoc/>
    public OperationDefinition GetDefinition(Release fhirVersion) => new()
    {
        Id = OperationName[1..] + "-1-0-0",
        Name = GetType().Name,
        Url = CanonicalByFhirVersion[fhirVersion],
        Code = OperationName[1..],
        Status = PublicationStatus.Draft,
        Kind = OperationDefinition.OperationKind.Operation,
        System = true,
        Type = false,
        Instance = false,
        AffectsState = false,
        Parameter =
        [
            new() { Name = "resource", Use = OperationParameterUse.In, Min = 1, Max = "1", Type = FHIRAllTypes.Resource,
                Documentation = "POST the resource directly as the request body." },
            .. this is OpVerify ? Array.Empty<OperationDefinition.ParameterComponent>() : new OperationDefinition.ParameterComponent[]
            {
                new() { Name = "format", Use = OperationParameterUse.In, Min = 0, Max = "1", Type = FHIRAllTypes.Code,
                    Documentation = "Query parameter json (default, JSON-XML), xml, both or jades (JSON Bundle)." },
                new() { Name = "timestamp", Use = OperationParameterUse.In, Min = 0, Max = "1", Type = FHIRAllTypes.Code,
                    Documentation = "JAdES only. true timestamps the new signature. On $counter-sign, only timestamps the existing signature without countersigning." },
            },
            new() { Name = "return", Use = OperationParameterUse.Out, Min = 1, Max = "1",
                Type = this is OpVerify ? FHIRAllTypes.Parameters : FHIRAllTypes.Bundle },
        ],
        Description = "Candle test signatures only. POST a resource directly. Signing accepts ?format=json|xml|both|jades. JAdES and legacy Bundle signatures cannot be mixed. Verification checks integrity only.",
    };

    /// <inheritdoc/>
    public bool DoOperation(FhirRequestContext ctx, Storage.VersionedFhirStore store,
        Storage.IVersionedResourceStore? resourceStore, Resource? focusResource, Resource? bodyResource,
        out FhirResponseContext opResponse)
    {
        bool lexical = false;
        try
        {
            System.Collections.Specialized.NameValueCollection query = HttpUtility.ParseQueryString(ctx.UrlQuery);
            string format = query["format"] ?? "json";
            string? timestamp = query["timestamp"];
            bool native = format == "jades" && this is not OpVerify;
            if (timestamp is not null && (!native || (timestamp != "true" && !(this is OpCounterSign && timestamp == "only"))))
            {
                throw new ArgumentException("Expected timestamp=true for JAdES or timestamp=only on JAdES $counter-sign.");
            }

            JsonObject? raw = null;
            if (bodyResource is Bundle input && this is not OpVerify && input.Entry.Where(Embedded)
                .SelectMany(e => ((Provenance)e.Resource!).Signature).Any(s => IsJades(s) != native))
            {
                throw new ArgumentException("Cannot mix JAdES and legacy Bundle signatures. Use the existing signature format or start from the unsigned Bundle.");
            }

            if (native || (this is OpVerify && bodyResource is Bundle signed && signed.Entry
                .Any(e => e.Resource is Provenance p && p.Signature.Any(IsJades))))
            {
                lexical = true;
                if (bodyResource is not Bundle || !ctx.SourceContent.TrimStart().StartsWith('{') ||
                    (native && !ctx.DestinationFormat.Contains("json", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException("JAdES requires a JSON Bundle and JSON signing response.");
                }

                // A pre-hook can replace or mutate the parsed resource. Compare like serializations
                // of both models, keeping the original JSON separately for lexical canonicalization.
                const string JsonMime = "application/fhir+json";
                if (SerializationUtils.TryDeserializeFhir(ctx.SourceContent, JsonMime, out Resource? wire, out _) != HttpStatusCode.OK ||
                    wire is not Bundle || SerializationUtils.SerializeFhir(wire, JsonMime, false) !=
                    SerializationUtils.SerializeFhir(bodyResource, JsonMime, false))
                {
                    throw new ArgumentException("JAdES requires the original JSON Bundle without pre-operation changes.");
                }

                raw = ParseObject(System.Text.Encoding.UTF8.GetBytes(ctx.SourceContent));
            }

            Resource result = this is OpVerify
                ? Report(bodyResource as Bundle ?? throw new ArgumentException("Expected a signed Bundle."), raw)
                : Create(bodyResource, format, this is OpCounterSign, raw, timestamp);
            opResponse = new()
            {
                StatusCode = HttpStatusCode.OK, Resource = result, ResourceType = result.TypeName, Id = result.Id ?? string.Empty,
                SerializedResource = native ? raw!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = ctx.SerializePretty }) : string.Empty,
            };
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Xml.XmlException || lexical && IsInputError(ex))
        {
            OperationOutcome outcome = new()
            {
                Issue = [new() { Severity = OperationOutcome.IssueSeverity.Error, Code = OperationOutcome.IssueType.Invalid, Diagnostics = ex.Message }],
            };
            opResponse = new() { StatusCode = HttpStatusCode.BadRequest, Resource = outcome, Outcome = outcome };
            return false;
        }
    }

    private static bool Embedded(Bundle.EntryComponent entry) =>
        entry.Resource is Provenance p && p.Target.Any(t => t.Reference == "#/");

    private static Bundle Unsigned(Bundle bundle)
    {
        Bundle copy = (Bundle)bundle.DeepCopy();
        copy.Entry.RemoveAll(Embedded);
        return copy;
    }

    private static bool Canonical(Resource? resource) => resource is
        ValueSet { Url.Length: > 0 } or CodeSystem { Url.Length: > 0 } or StructureDefinition { Url.Length: > 0 };

    private static Bundle Create(Resource? body, string format, bool counter, JsonObject? raw, string? timestamp)
    {
        if (format is not ("json" or "xml" or "both" or "jades"))
        {
            throw new ArgumentException("Expected format=json, xml, both or jades.");
        }

        Bundle bundle;
        Resource[] resources;
        string[] targets;
        if (body is Bundle source)
        {
            if (source.Type is not (Bundle.BundleType.Collection or Bundle.BundleType.Document or Bundle.BundleType.Message))
            {
                throw new ArgumentException("Signing supports collection, document and message Bundles.");
            }

            bundle = (Bundle)source.DeepCopy();
            if (raw is not null && counter)
            {
                ExtendJades(bundle, raw, timestamp);
                return bundle;
            }

            resources = [Unsigned(bundle)];
            targets = ["#/"];
            if (counter)
            {
                Bundle.EntryComponent? prior = bundle.Entry.LastOrDefault(e => Embedded(e) && e.Resource is Provenance { Signature.Count: > 0 });
                if (prior is null || string.IsNullOrEmpty(prior.FullUrl) || bundle.Entry.Count(e => e.FullUrl == prior.FullUrl) != 1)
                {
                    throw new ArgumentException("Expected a signing Provenance with a unique fullUrl.");
                }

                resources = [resources[0], prior.Resource!];
                targets = ["#/", prior.FullUrl];
            }
        }
        else if (!counter && Canonical(body))
        {
            string url = $"urn:uuid:{Guid.NewGuid()}";
            bundle = new() { Type = Bundle.BundleType.Collection, Entry = [new() { FullUrl = url, Resource = body }] };
            resources = [body!];
            targets = [url];
        }
        else
        {
            throw new ArgumentException("Expected a Bundle or a ValueSet, CodeSystem or StructureDefinition with a url.");
        }

        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        ResourceReference who = new() { Identifier = new Identifier { Value = raw is null ? Subject(counter) : JadesAuthor } };
        Coding purpose = new(Astm, counter ? "1.2.840.10065.1.12.1.5" : "1.2.840.10065.1.12.1.1");
        Provenance provenance = new()
        {
            Target = targets.Select(t => new ResourceReference(t)).ToList(),
            Recorded = now,
            Occurred = new FhirDateTime(now),
            Agent =
            [
                new()
                {
                    Who = who,
                    Type = new CodeableConcept
                    {
                        Coding = [purpose, new Coding("http://terminology.hl7.org/CodeSystem/provenance-participant-type",
                            counter ? "verifier" : "author")],
                    },
                },
            ],
        };
        foreach (bool xml in format == "both" ? new[] { false, true } : new[] { format == "xml" })
        {
            provenance.Signature.Add(new()
            {
                Type = [purpose],
                Who = who,
                When = now,
                SigFormat = raw is not null ? JoseJson : xml ? Dsig : Jose,
                TargetFormat = raw is not null ? LexicalTarget : xml ? XmlTarget : JsonTarget,
                Data = raw is not null ? SignJades(bundle, raw, now, timestamp is not null) : Sign(xml, resources, targets, counter, purpose.Code!, now),
            });
        }

        bundle.Entry.Add(new() { FullUrl = $"urn:uuid:{Guid.NewGuid()}", Resource = provenance });
        if (raw is not null)
        {
            raw["entry"] ??= new JsonArray();
            raw["entry"]!.AsArray().Add(new JsonObject
            {
                ["fullUrl"] = bundle.Entry[^1].FullUrl,
                ["resource"] = JsonNode.Parse(SerializationUtils.SerializeFhir(provenance, "application/fhir+json", false)),
            });
        }

        return bundle;
    }

    private static Parameters Report(Bundle bundle, JsonObject? raw)
    {
        Parameters result = new();
        Bundle unsigned = Unsigned(bundle);
        bool valid = true;
        bool found = false;
        foreach (Bundle.EntryComponent entry in bundle.Entry)
        {
            if (entry.Resource is not Provenance provenance || provenance.Signature.Count == 0)
            {
                continue;
            }

            string[] targets = provenance.Target.Select(t => t.Reference ?? string.Empty).ToArray();
            Resource[] resources = [];
            if (targets is ["#/"])
            {
                resources = [unsigned];
            }
            else if (targets.Length is 1 or 2 && !string.IsNullOrEmpty(targets[^1]))
            {
                Bundle.EntryComponent[] matches = bundle.Entry.Where(e => e.FullUrl == targets[^1]).ToArray();
                if (matches.Length == 1 && targets.Length == 1 && bundle.Type == Bundle.BundleType.Collection &&
                    Canonical(matches[0].Resource))
                {
                    resources = [matches[0].Resource!];
                }
                else if (matches.Length == 1 && targets is ["#/", _] && matches[0] != entry &&
                    Embedded(matches[0]) && matches[0].Resource is Provenance { Signature.Count: > 0 } prior &&
                    !prior.Signature.Any(IsJades))
                {
                    resources = [unsigned, matches[0].Resource!];
                }
            }

            foreach (Signature signature in provenance.Signature)
            {
                found = true;
                if (IsJades(signature))
                {
                    valid &= VerifyJades(result, bundle, raw!, entry, provenance, signature);
                    continue;
                }

                bool supported = Supported(signature, out bool plainJson);
                string status = !supported ? "unsupported-format" : resources.Length == 0 ? "unsupported-target" : "invalid";
                bool passed;
                try
                {
                    passed = supported && resources.Length > 0 && Verify(provenance, signature, resources, targets, plainJson, out status);
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or
                    System.Security.Cryptography.CryptographicException or System.Xml.XmlException or
                    System.Text.Json.JsonException or KeyNotFoundException or IndexOutOfRangeException)
                {
                    passed = false;
                }

                valid &= passed;
                result.Parameter.Add(new()
                {
                    Name = "signature",
                    Part =
                    [
                        new() { Name = "fullUrl", Value = new FhirString(entry.FullUrl ?? "unknown") },
                        new() { Name = "format", Value = new FhirString(signature.SigFormat ?? "unknown") },
                        new() { Name = "targetFormat", Value = new FhirString(signature.TargetFormat ?? "unknown") },
                        new() { Name = "valid", Value = new FhirBoolean(passed) },
                        new() { Name = "scope", Value = new Code(resources.Length == 0 ? "unresolved" :
                            targets.Length == 2 ? "bundle-and-provenance" : targets[0] == "#/" ? "bundle" : "canonical-resource") },
                        new() { Name = "status", Value = new Code(passed ? "valid" : status) },
                        .. targets.Where(t => t.Length > 0).Select(t => new Parameters.ParameterComponent { Name = "target", Value = new FhirString(t) }),
                    ],
                });
            }
        }

        result.Add("valid", new FhirBoolean(found && valid));
        result.Add("trusted", new FhirBoolean(false));
        return result;
    }
}
