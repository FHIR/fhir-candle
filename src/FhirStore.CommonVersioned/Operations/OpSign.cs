// <copyright file="OpSign.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using FhirCandle.Models;
using Hl7.Fhir.Model;
using System.Net;
using System.Web;
using static FhirCandle.Operations.SignatureProfile;
using Release = FhirCandle.Utils.FhirReleases.FhirSequenceCodes;

namespace FhirCandle.Operations;

/// <summary>Add a detached signature over the Bundle and its last signing Provenance.</summary>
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
                    Documentation = "Query parameter json (default, JSON-XML), xml or both." },
            },
            new() { Name = "return", Use = OperationParameterUse.Out, Min = 1, Max = "1",
                Type = this is OpVerify ? FHIRAllTypes.Parameters : FHIRAllTypes.Bundle },
        ],
        Description = "Candle test signatures only. POST a resource directly. Signing accepts ?format=json|xml|both. Verification checks integrity only.",
    };

    /// <inheritdoc/>
    public bool DoOperation(FhirRequestContext ctx, Storage.VersionedFhirStore store,
        Storage.IVersionedResourceStore? resourceStore, Resource? focusResource, Resource? bodyResource,
        out FhirResponseContext opResponse)
    {
        try
        {
            string format = HttpUtility.ParseQueryString(ctx.UrlQuery)["format"] ?? "json";
            Resource result = this is OpVerify
                ? Report(bodyResource as Bundle ?? throw new ArgumentException("Expected a signed Bundle."))
                : Create(bodyResource, format, this is OpCounterSign);
            opResponse = new() { StatusCode = HttpStatusCode.OK, Resource = result, ResourceType = result.TypeName, Id = result.Id ?? string.Empty };
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Xml.XmlException)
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

    private static Bundle Create(Resource? body, string format, bool counter)
    {
        if (format is not ("json" or "xml" or "both"))
        {
            throw new ArgumentException("Expected format=json, xml or both.");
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
        ResourceReference who = new() { Identifier = new Identifier { Value = Subject(counter) } };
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
                SigFormat = xml ? Dsig : Jose,
                TargetFormat = xml ? XmlTarget : JsonTarget,
                Data = Sign(xml, resources, targets, counter, purpose.Code!, now),
            });
        }

        bundle.Entry.Add(new() { FullUrl = $"urn:uuid:{Guid.NewGuid()}", Resource = provenance });
        return bundle;
    }

    private static Parameters Report(Bundle bundle)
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
                    Embedded(matches[0]) && matches[0].Resource is Provenance { Signature.Count: > 0 })
                {
                    resources = [unsigned, matches[0].Resource!];
                }
            }

            foreach (Signature signature in provenance.Signature)
            {
                found = true;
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
