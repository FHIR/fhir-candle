// <copyright file="ValidationIssues.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using System.Text;
using FhirCandle.Serialization;
using Hl7.Fhir.Introspection;
using Hl7.Fhir.Model;
using Hl7.Fhir.Utility;
using Hl7.Fhir.Validation;

namespace FhirCandle.Operations;

/// <summary>Builds the <c>$validate</c> OperationOutcome issues for a target resource.</summary>
/// <remarks>
/// Combines three sources, de-duplicated by (code, expression):
/// <list type="number">
///   <item>Parse issues attached to the request body by <see cref="ValidationParsing"/>
///     (content the deserializer could not place on the POCO, e.g. an object where a primitive belongs).</item>
///   <item>The SDK's structural POCO validator.</item>
///   <item>Shape checks the POCO validator does not make: null entries in repeating elements
///     (reported per entry) and elements that only carry an id (ele-1).</item>
/// </list>
/// Expressions are FHIRPath rooted at the target's type, with choice elements typed, e.g.
/// <c>Parameters.parameter[0].value.ofType(boolean)</c>.
/// </remarks>
internal static class ValidationIssues
{
    /// <summary>SDK error code for "Repeating elements should not contain a null value".</summary>
    private const string _nullInRepeatCode = "PVAL104";

    /// <summary>JSON parse codes whose reported path carries a meaningless trailing index (array-level problems).</summary>
    private static readonly HashSet<string> _arrayLevelJsonCodes = ["JSON121", "JSON125"];

    /// <summary>Collects the issues for a $validate target.</summary>
    /// <param name="inspector">   The model inspector.</param>
    /// <param name="body">        The request body (may carry parse issues), if any.</param>
    /// <param name="target">      The resource being validated.</param>
    /// <param name="wrapperIndex">Index of the Parameters 'resource' parameter holding the target, or -1.</param>
    /// <param name="validatorIssues">Issues from the SDK structural validator, run on <paramref name="target"/>.</param>
    /// <returns>The issues (empty when the target is valid).</returns>
    public static List<OperationOutcome.IssueComponent> Collect(
        ModelInspector inspector,
        Resource? body,
        Resource target,
        int wrapperIndex,
        IEnumerable<CodedValidationException> validatorIssues)
    {
        List<OperationOutcome.IssueComponent> result = [];
        HashSet<(string, string)> seen = [];

        // shape checks first: they tell us which repeating elements hold null entries
        List<OperationOutcome.IssueComponent> shapeIssues = [];
        HashSet<string> listsWithNulls = [];
        ShapeWalker walker = new(inspector, shapeIssues, listsWithNulls);
        walker.Visit(target, target.TypeName);

        HashSet<string> parsePaths = [];

        // parse issues apply when the target came from the body (directly or wrapped)
        if ((body is not null) &&
            (ReferenceEquals(body, target) || (wrapperIndex >= 0)) &&
            (body.Annotation<ValidationParseIssues>() is ValidationParseIssues parsed))
        {
            string wrapperPrefix = wrapperIndex >= 0
                ? $"{body.TypeName}.parameter[{wrapperIndex}].resource"
                : string.Empty;

            foreach (CodedException ce in parsed.Issues)
            {
                ExtendedCodedException? ece = ce as ExtendedCodedException;

                string? path = ece?.InstancePath;
                if (!string.IsNullOrEmpty(path))
                {
                    path = NormalizeParsePath(path, ce.ErrorCode, body, target, wrapperPrefix, inspector);
                }

                if (SuppressedNullInRepeat(ce.ErrorCode, path, listsWithNulls) ||
                    !seen.Add((ce.ErrorCode ?? string.Empty, path ?? string.Empty)))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(path))
                {
                    parsePaths.Add(path);
                }

                result.Add(BuildIssue(
                    ece?.IssueSeverity ?? OperationOutcome.IssueSeverity.Error,
                    ece?.IssueType ?? OperationOutcome.IssueType.Structure,
                    ece?.BaseErrorMessage ?? ce.Message,
                    path));
            }
        }

        foreach (CodedValidationException vex in validatorIssues)
        {
            string? path = !string.IsNullOrEmpty(vex.InstancePath)
                ? AddChoiceTypes(vex.InstancePath, target, inspector)
                : (!string.IsNullOrEmpty(vex.MemberName) ? vex.MemberName : null);

            if (SuppressedNullInRepeat(vex.ErrorCode, path, listsWithNulls) ||
                !seen.Add((vex.ErrorCode ?? string.Empty, path ?? string.Empty)))
            {
                continue;
            }

            result.Add(BuildIssue(vex.IssueSeverity, vex.IssueType, vex.BaseErrorMessage ?? vex.Message, path));
        }

        foreach (OperationOutcome.IssueComponent issue in shapeIssues)
        {
            // a parse issue at the same location already explains what is there
            string path = issue.Expression.FirstOrDefault() ?? string.Empty;
            if (parsePaths.Contains(path))
            {
                continue;
            }

            result.Add(issue);
        }

        return result;
    }

    private static OperationOutcome.IssueComponent BuildIssue(
        OperationOutcome.IssueSeverity severity,
        OperationOutcome.IssueType code,
        string diagnostics,
        string? expression)
    {
        OperationOutcome.IssueComponent issue = new()
        {
            Severity = severity,
            Code = code,
            Diagnostics = diagnostics,
        };

        if (!string.IsNullOrEmpty(expression))
        {
            issue.Expression = [expression];
        }

        return issue;
    }

    /// <summary>The SDK's list-level null-entry issue is replaced by per-entry issues from the shape walker.</summary>
    private static bool SuppressedNullInRepeat(string? errorCode, string? path, HashSet<string> listsWithNulls) =>
        string.Equals(errorCode, _nullInRepeatCode, StringComparison.Ordinal) &&
        (path is not null) &&
        listsWithNulls.Contains(path);

    /// <summary>Maps a deserializer path onto a FHIRPath expression rooted at the validation target.</summary>
    private static string NormalizeParsePath(
        string path,
        string? errorCode,
        Resource body,
        Resource target,
        string wrapperPrefix,
        ModelInspector inspector)
    {
        // the deserializer reports the root object as $this
        if (path == "$this")
        {
            path = body.TypeName;
        }
        else if (path.StartsWith("$this.", StringComparison.Ordinal))
        {
            path = body.TypeName + path[5..];
        }

        // array-level problems (empty array, all-null array) are reported with a trailing index
        // that does not correspond to any entry; the issue is about the array itself
        if ((errorCode is not null) &&
            _arrayLevelJsonCodes.Contains(errorCode) &&
            path.EndsWith(']') &&
            (path.LastIndexOf('[') is int open && open > 0))
        {
            path = path[..open];
        }

        Base root = body;

        // re-root issues inside a Parameters wrapper at the wrapped target
        if (wrapperPrefix.Length > 0)
        {
            if (path == wrapperPrefix)
            {
                return target.TypeName;
            }

            if (path.StartsWith(wrapperPrefix + ".", StringComparison.Ordinal))
            {
                path = target.TypeName + path[wrapperPrefix.Length..];
                root = target;
            }
        }

        return AddChoiceTypes(path, root, inspector);
    }

    /// <summary>
    /// Rewrites each choice element in a simple path (<c>Type.a[0].b</c>) to its typed FHIRPath form
    /// (<c>Type.a[0].b.ofType(boolean)</c>), using the instance to resolve types. Segments that cannot
    /// be resolved against the instance (unknown or dropped content) are kept as-is.
    /// </summary>
    internal static string AddChoiceTypes(string path, Base root, ModelInspector inspector)
    {
        string[] segments = path.Split('.');
        if ((segments.Length < 2) || !string.Equals(segments[0], root.TypeName, StringComparison.Ordinal))
        {
            return path;
        }

        StringBuilder sb = new(segments[0]);
        Base? current = root;

        for (int i = 1; i < segments.Length; i++)
        {
            string segment = segments[i];
            sb.Append('.').Append(segment);

            if (current is null)
            {
                continue;
            }

            string name = segment;
            int? index = null;
            int open = segment.IndexOf('[');
            if ((open > 0) && segment.EndsWith(']'))
            {
                name = segment[..open];
                if (int.TryParse(segment.AsSpan(open + 1, segment.Length - open - 2), out int parsedIndex))
                {
                    index = parsedIndex;
                }
            }

            Base? next = null;
            if (current.TryGetValue(name, out object? value))
            {
                if ((value is Base single) && (index is null))
                {
                    next = single;
                }
                else if ((value is IReadOnlyList<Base?> list) && (index is int idx) && (idx >= 0) && (idx < list.Count))
                {
                    next = list[idx];
                }
            }

            if ((next is not null) &&
                (inspector.FindOrImportClassMapping(current.GetType())?.FindMappedElementByName(name)?.Choice == ChoiceType.DatatypeChoice))
            {
                sb.Append(".ofType(").Append(next.TypeName).Append(')');
            }

            current = next;
        }

        return sb.ToString();
    }

    /// <summary>Walks a POCO tree reporting null entries in repeating elements and id-only elements.</summary>
    private sealed class ShapeWalker(
        ModelInspector inspector,
        List<OperationOutcome.IssueComponent> issues,
        HashSet<string> listsWithNulls)
    {
        public void Visit(Base node, string path)
        {
            if ((node is not Resource) && IsIdOnly(node))
            {
                issues.Add(BuildIssue(
                    OperationOutcome.IssueSeverity.Error,
                    OperationOutcome.IssueType.Invariant,
                    "Constraint failed: ele-1: 'All FHIR elements must have a @value or children' (the element only has an id)",
                    path));
            }

            ClassMapping? mapping = inspector.FindOrImportClassMapping(node.GetType());

            foreach (KeyValuePair<string, object> kvp in node.EnumerateElements())
            {
                bool isChoice = mapping?.FindMappedElementByName(kvp.Key)?.Choice == ChoiceType.DatatypeChoice;
                string childPath = path + "." + kvp.Key;

                switch (kvp.Value)
                {
                    case Base child:
                        Visit(child, isChoice ? $"{childPath}.ofType({child.TypeName})" : childPath);
                        break;

                    case IEnumerable<Base?> list:
                        {
                            int i = 0;
                            foreach (Base? item in list)
                            {
                                string itemPath = $"{childPath}[{i}]";
                                if (item is null)
                                {
                                    listsWithNulls.Add(childPath);
                                    issues.Add(BuildIssue(
                                        OperationOutcome.IssueSeverity.Error,
                                        OperationOutcome.IssueType.Structure,
                                        "Repeating elements should not contain a null value.",
                                        itemPath));
                                }
                                else
                                {
                                    Visit(item, itemPath);
                                }

                                i++;
                            }
                        }
                        break;
                }
            }
        }

        /// <summary>ele-1: <c>hasValue() or (children().count() &gt; id.count())</c>.</summary>
        private static bool IsIdOnly(Base node)
        {
            if ((node is PrimitiveType primitive) && (primitive.JsonValue is not null))
            {
                return false;
            }

            bool any = false;
            foreach (KeyValuePair<string, object> kvp in node.EnumerateElements())
            {
                if (!string.Equals(kvp.Key, "id", StringComparison.Ordinal))
                {
                    return false;
                }

                any = true;
            }

            return any;
        }
    }
}
