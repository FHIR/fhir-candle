// <copyright file="ValidationParsing.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using System.Net;
using System.Text.Json.Nodes;
using System.Xml;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Hl7.Fhir.Utility;

namespace FhirCandle.Serialization;

/// <summary>
/// Parse issues produced while reading a <c>$validate</c> request body. Attached to the parsed
/// (possibly partial) resource as an annotation so the operation can report them alongside the
/// structural validator's issues.
/// </summary>
/// <param name="Issues">The parse issues, in the order the deserializer reported them.</param>
public sealed record class ValidationParseIssues(IReadOnlyList<CodedException> Issues);

/// <summary>Body parsing for <c>$validate</c>.</summary>
/// <remarks>
/// Unlike ordinary create/update parsing, <c>$validate</c> must report problems in the body rather
/// than reject it. The deserializer runs with the same (non-lenient) settings used everywhere else,
/// but through the Try* API: the partial instance is kept and every parse issue is attached to it
/// as a <see cref="ValidationParseIssues"/> annotation. Only a body that yields no resource at all
/// is a parse failure.
/// </remarks>
public static class ValidationParsing
{
    private static readonly FhirJsonDeserializer _jsonParser = FhirJsonDeserializer.BACKWARDSCOMPATIBLE;
    private static readonly FhirXmlDeserializer _xmlParser = FhirXmlDeserializer.BACKWARDSCOMPATIBLE;

    /// <summary>Parses a <c>$validate</c> body, keeping the partial resource and its parse issues.</summary>
    /// <param name="content">  The content.</param>
    /// <param name="format">   The content type.</param>
    /// <param name="resource"> [out] The (possibly partial) resource, annotated with its parse issues.</param>
    /// <param name="exMessage">[out] A failure message when no resource could be read.</param>
    /// <returns>OK when a resource was read (even with issues), otherwise UnprocessableEntity or UnsupportedMediaType.</returns>
    public static HttpStatusCode TryDeserializeForValidation(
        string content,
        string format,
        out Resource? resource,
        out string exMessage)
    {
        string mediaType = format.Split(';', StringSplitOptions.TrimEntries)[0];

        switch (mediaType)
        {
            case "json":
            case "fhir+json":
            case "application/json":
            case "application/fhir+json":
                return TryJson(content, out resource, out exMessage);

            case "xml":
            case "fhir+xml":
            case "application/xml":
            case "application/fhir+xml":
                return TryXml(content, out resource, out exMessage);

            default:
                {
                    // match SerializationUtils.TryDeserializeFhir: sniff JSON, then XML
                    if (TryJson(content, out resource, out exMessage) == HttpStatusCode.OK)
                    {
                        return HttpStatusCode.OK;
                    }

                    if (TryXml(content, out resource, out exMessage) == HttpStatusCode.OK)
                    {
                        return HttpStatusCode.OK;
                    }

                    resource = null;
                    exMessage = string.Empty;
                    return HttpStatusCode.UnsupportedMediaType;
                }
        }
    }

    private static HttpStatusCode TryJson(string content, out Resource? resource, out string exMessage)
    {
        try
        {
            string json = RemoveAlignmentOnlyNulls(content);
            _jsonParser.TryDeserializeResource(json, out Resource? parsed, out IEnumerable<CodedException> issues);
            return Annotate(parsed, issues, out resource, out exMessage);
        }
        catch (Exception ex)
        {
            resource = null;
            exMessage = ex.InnerException is null ? ex.Message : ex.Message + "\n\n" + ex.InnerException.Message;
            return HttpStatusCode.UnprocessableEntity;
        }
    }

    private static HttpStatusCode TryXml(string content, out Resource? resource, out string exMessage)
    {
        try
        {
            // Same reader policy as SerializationUtils.TryDeserializeFhir (keeps narrative whitespace).
            using StringReader text = new(SerializationUtil.SanitizeXml(content));
            using XmlReader reader = XmlReader.Create(text, new XmlReaderSettings()
            {
                IgnoreWhitespace = false,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            });
            _xmlParser.TryDeserializeResource(reader, out Resource? parsed, out IEnumerable<CodedException> issues);
            return Annotate(parsed, issues, out resource, out exMessage);
        }
        catch (Exception ex)
        {
            resource = null;
            exMessage = ex.InnerException is null ? ex.Message : ex.Message + "\n\n" + ex.InnerException.Message;
            return HttpStatusCode.UnprocessableEntity;
        }
    }

    private static HttpStatusCode Annotate(
        Resource? parsed,
        IEnumerable<CodedException>? issues,
        out Resource? resource,
        out string exMessage)
    {
        List<CodedException> issueList = issues?.ToList() ?? [];

        if (parsed is null)
        {
            resource = null;
            exMessage = string.Join("\n", issueList.Select(i => i.Message));
            return HttpStatusCode.UnprocessableEntity;
        }

        if (issueList.Count > 0)
        {
            parsed.AddAnnotation(new ValidationParseIssues(issueList));
        }

        resource = parsed;
        exMessage = string.Empty;
        return HttpStatusCode.OK;
    }

    /// <summary>
    /// Removes trailing positions of a repeating primitive whose value and <c>_name</c> entries are
    /// both null, and drops a <c>_name</c> array that is then entirely null.
    /// </summary>
    /// <remarks>
    /// FHIR R4 JSON (json.html, "JSON representation of primitive elements"): for repeating
    /// primitives, "JSON null values are used to fill out both arrays so that the id and/or extension
    /// are aligned with the matching value in the first array". A position that is null in both
    /// arrays is alignment filler that describes no element, and a <c>_name</c> array holding only
    /// nulls carries no id or extension. Without this pass the SDK materializes such filler as a null
    /// list entry (or rejects the all-null array) and reports an error for content that does not
    /// exist. Positions that hold content in either array are never touched, nulls in a value array
    /// without a matching <c>_name</c> array are left for the parser to report, and an array that is
    /// null in every position of both arrays is left as is. Returns the input unchanged when nothing
    /// applies or the text is not well-formed JSON.
    /// </remarks>
    /// <param name="json">The JSON text.</param>
    /// <returns>The JSON text with alignment-only nulls removed.</returns>
    internal static string RemoveAlignmentOnlyNulls(string json)
    {
        // cheap pre-check: only bodies with an underscore-prefixed array can be affected
        if (!json.Contains("\"_", StringComparison.Ordinal))
        {
            return json;
        }

        try
        {
            // duplicate keys or malformed text throw here; the parser reports those itself
            JsonNode? root = JsonNode.Parse(json);
            return (root is not null) && RemoveAlignmentOnlyNulls(root) ? root.ToJsonString() : json;
        }
        catch (Exception)
        {
            return json;
        }
    }

    private static bool RemoveAlignmentOnlyNulls(JsonNode node)
    {
        bool changed = false;

        switch (node)
        {
            case JsonObject obj:
                {
                    foreach (string key in obj.Select(kvp => kvp.Key).ToList())
                    {
                        if ((key.Length < 2) ||
                            (key[0] != '_') ||
                            (obj[key] is not JsonArray elements))
                        {
                            continue;
                        }

                        string valueKey = key[1..];
                        JsonArray? values = null;
                        if (obj.TryGetPropertyValue(valueKey, out JsonNode? valueNode))
                        {
                            // shape mismatches (value scalar vs. _value array) are the parser's to report
                            if (valueNode is not JsonArray valueArray)
                            {
                                continue;
                            }

                            values = valueArray;
                        }

                        int lastContent = Math.Max(LastNonNullIndex(values), LastNonNullIndex(elements));
                        if (lastContent < 0)
                        {
                            continue;
                        }

                        changed |= TruncateTo(values, lastContent + 1);
                        changed |= TruncateTo(elements, lastContent + 1);

                        if ((values is not null) && elements.All(e => e is null))
                        {
                            obj.Remove(key);
                            changed = true;
                        }
                    }

                    foreach (KeyValuePair<string, JsonNode?> kvp in obj.ToList())
                    {
                        if (kvp.Value is not null)
                        {
                            changed |= RemoveAlignmentOnlyNulls(kvp.Value);
                        }
                    }
                }
                break;

            case JsonArray arr:
                foreach (JsonNode? child in arr)
                {
                    if (child is not null)
                    {
                        changed |= RemoveAlignmentOnlyNulls(child);
                    }
                }
                break;
        }

        return changed;
    }

    private static int LastNonNullIndex(JsonArray? arr)
    {
        if (arr is null)
        {
            return -1;
        }

        for (int i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i] is not null)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TruncateTo(JsonArray? arr, int length)
    {
        if ((arr is null) || (arr.Count <= length))
        {
            return false;
        }

        while (arr.Count > length)
        {
            arr.RemoveAt(arr.Count - 1);
        }

        return true;
    }
}
