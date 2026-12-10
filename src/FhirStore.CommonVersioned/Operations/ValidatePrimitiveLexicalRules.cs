// <copyright file="ValidatePrimitiveLexicalRules.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using System.Collections;
using System.Text.RegularExpressions;
using Hl7.Fhir.Introspection;
using Hl7.Fhir.Model;

namespace FhirCandle.Operations;

/// <summary>
/// Corrects the lexical rules the Firely POCO validator applies to FHIR temporal
/// (<c>time</c>, <c>dateTime</c>, <c>instant</c>) and <c>base64Binary</c> primitives
/// during <c>$validate</c>.
/// <para>
/// The SDK's built-in checks diverge from the FHIR datatype regexes in both directions:
/// </para>
/// <list type="bullet">
///   <item>It accepts hour <c>24</c> (e.g. <c>24:00:00</c>, <c>2017-01-01T24:00:00Z</c>) — we reject it.</item>
///   <item>It accepts <c>HH:MM</c> for <c>time</c> (e.g. <c>23:02</c>) — we reject it (seconds are required).</item>
///   <item>It accepts an empty <c>base64Binary</c> — we reject it.</item>
///   <item>It rejects leap seconds (<c>:60</c>) — we accept them when the literal is otherwise valid.</item>
/// </list>
/// <para>
/// More than nine fractional-second digits are intentionally accepted (the SDK already
/// accepts them; the FHIR regex's <c>{1,9}</c> bound is not enforced by this server).
/// </para>
/// <para>
/// Applied to a fully built <see cref="OperationOutcome"/> after SDK issues have been
/// mapped, so it is independent of how SDK issues are converted. Issues added here use
/// FHIRPath expressions; choice elements use the <c>.ofType(type)</c> form, e.g.
/// <c>Parameters.parameter[0].value.ofType(time)</c>.
/// </para>
/// </summary>
public static class ValidatePrimitiveLexicalRules
{
    /// <summary>Diagnostics used for the success marker when no issues remain.</summary>
    private const string AllOkDiagnostics = "All OK";

    /// <summary>Hour 24 at the start of a time literal.</summary>
    private static readonly Regex _timeHour24 = new(@"^24:", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>HH:MM with no seconds component.</summary>
    private static readonly Regex _timeWithoutSeconds = new(@"^[0-9]{2}:[0-9]{2}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Hour 24 in the time portion of a dateTime/instant literal.</summary>
    private static readonly Regex _dateTimeHour24 = new(@"T24:", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Leap second in a time literal.</summary>
    private static readonly Regex _timeLeapSecond = new(@"^([0-9]{2}:[0-9]{2}:)60(?![0-9])", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Leap second in the time portion of a dateTime/instant literal.</summary>
    private static readonly Regex _dateTimeLeapSecond = new(@"(T[0-9]{2}:[0-9]{2}:)60(?![0-9])", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Applies the temporal/base64 lexical corrections to a $validate outcome.
    /// <list type="number">
    ///   <item>Removes SDK "not a correct literal" errors whose only fault is a valid leap second.</item>
    ///   <item>Adds <c>error</c>/<c>value</c> issues for literals the SDK wrongly accepted.</item>
    ///   <item>Keeps the "All OK" success marker consistent with the resulting issue list.</item>
    /// </list>
    /// </summary>
    /// <param name="target"> The resource being validated.</param>
    /// <param name="outcome">The outcome holding the already-mapped SDK issues; modified in place.</param>
    public static void Apply(Resource target, OperationOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(outcome);

        outcome.Issue ??= [];

        List<(PrimitiveType Primitive, string Path)> primitives = [];
        Collect(target, target.TypeName, primitives, ModelInfo.ModelInspector);

        if (primitives.Count == 0)
        {
            return;
        }

        bool changed = false;

        // 1. Suppress SDK literal errors for leap-second values that are otherwise valid.
        foreach ((PrimitiveType primitive, _) in primitives)
        {
            if ((primitive.ObjectValue is string raw) &&
                IsValidLeapSecondLiteral(primitive, raw))
            {
                string sdkMessage = SdkLiteralMessage(raw, primitive.TypeName);
                int removed = outcome.Issue.RemoveAll(i =>
                    (i.Severity == OperationOutcome.IssueSeverity.Error) &&
                    string.Equals(i.Diagnostics, sdkMessage, StringComparison.Ordinal));
                changed |= removed > 0;
            }
        }

        // 2. Add errors for values the SDK accepts but FHIR does not.
        foreach ((PrimitiveType primitive, string path) in primitives)
        {
            string? reason = GetRejectionReason(primitive);
            if (reason is null)
            {
                continue;
            }

            string raw = primitive.ObjectValue as string ?? string.Empty;
            string sdkMessage = SdkLiteralMessage(raw, primitive.TypeName);

            // If the SDK already reported this literal as invalid, do not duplicate it.
            if (outcome.Issue.Any(i => string.Equals(i.Diagnostics, sdkMessage, StringComparison.Ordinal)))
            {
                continue;
            }

            outcome.Issue.Add(new()
            {
                Severity = OperationOutcome.IssueSeverity.Error,
                Code = OperationOutcome.IssueType.Value,
                Diagnostics = $"string '{raw}' is not a correct literal for a {primitive.TypeName}: {reason}",
                Expression = [path],
            });
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        // 3. Keep the success marker consistent. At this point in OpValidate the only
        //    information/informational issue present is the "All OK" marker.
        bool hasProblems = outcome.Issue.Any(i =>
            i.Severity is OperationOutcome.IssueSeverity.Error or OperationOutcome.IssueSeverity.Fatal or OperationOutcome.IssueSeverity.Warning);

        if (hasProblems)
        {
            outcome.Issue.RemoveAll(i =>
                (i.Severity == OperationOutcome.IssueSeverity.Information) &&
                (i.Code == OperationOutcome.IssueType.Informational) &&
                string.Equals(i.Diagnostics, AllOkDiagnostics, StringComparison.Ordinal));
        }
        else if (outcome.Issue.Count == 0)
        {
            outcome.Issue.Add(new()
            {
                Severity = OperationOutcome.IssueSeverity.Information,
                Code = OperationOutcome.IssueType.Informational,
                Diagnostics = AllOkDiagnostics,
            });
        }
    }

    /// <summary>
    /// Returns a rejection reason for literals the SDK wrongly accepts, or null when
    /// this class has nothing to add (the value is valid, or is left to the SDK).
    /// </summary>
    /// <param name="primitive">The primitive.</param>
    /// <returns>The reason, or null.</returns>
    internal static string? GetRejectionReason(PrimitiveType primitive)
    {
        switch (primitive)
        {
            case Time:
                {
                    if (primitive.ObjectValue is not string raw)
                    {
                        return null;
                    }

                    if (_timeHour24.IsMatch(raw))
                    {
                        return "hour 24 is not permitted (hours must be 00-23).";
                    }

                    if (_timeWithoutSeconds.IsMatch(raw))
                    {
                        return "seconds are required (hh:mm:ss).";
                    }

                    return null;
                }

            case FhirDateTime:
            case Instant:
                {
                    if (primitive.ObjectValue is not string raw)
                    {
                        return null;
                    }

                    if (_dateTimeHour24.IsMatch(raw))
                    {
                        return "hour 24 is not permitted (hours must be 00-23).";
                    }

                    return null;
                }

            case Base64Binary:
                {
                    bool isEmpty = primitive.ObjectValue switch
                    {
                        string s => s.Length == 0,
                        byte[] b => b.Length == 0,
                        _ => false,
                    };

                    return isEmpty ? "an empty value is not permitted." : null;
                }
        }

        return null;
    }

    /// <summary>
    /// True when <paramref name="raw"/> contains a leap second (<c>:60</c>) and would be
    /// valid per the SDK's own grammar/calendar checks with <c>:59</c> in its place.
    /// Hour 24 never qualifies (it is rejected separately).
    /// </summary>
    /// <param name="primitive">The primitive whose type selects the check.</param>
    /// <param name="raw">      The raw literal.</param>
    /// <returns>True if the leap second is the only reason the SDK rejects the literal.</returns>
    internal static bool IsValidLeapSecondLiteral(PrimitiveType primitive, string raw)
    {
        switch (primitive)
        {
            case Time:
                {
                    if (!_timeLeapSecond.IsMatch(raw) || _timeHour24.IsMatch(raw))
                    {
                        return false;
                    }

                    return Time.IsValidValue(_timeLeapSecond.Replace(raw, "${1}59", 1));
                }

            case FhirDateTime:
                {
                    if (!_dateTimeLeapSecond.IsMatch(raw) || _dateTimeHour24.IsMatch(raw))
                    {
                        return false;
                    }

                    return FhirDateTime.IsValidValue(_dateTimeLeapSecond.Replace(raw, "${1}59", 1));
                }

            case Instant:
                {
                    if (!_dateTimeLeapSecond.IsMatch(raw) || _dateTimeHour24.IsMatch(raw))
                    {
                        return false;
                    }

                    return Instant.IsValidValue(_dateTimeLeapSecond.Replace(raw, "${1}59", 1));
                }
        }

        return false;
    }

    /// <summary>The diagnostics text the Firely SDK emits for an invalid primitive literal.</summary>
    /// <param name="raw">     The raw literal.</param>
    /// <param name="typeName">The FHIR primitive type name.</param>
    /// <returns>The message.</returns>
    private static string SdkLiteralMessage(string raw, string typeName) =>
        $"string '{raw}' is not a correct literal for a {typeName}.";

    /// <summary>
    /// Walks <paramref name="node"/> collecting time/dateTime/instant/base64Binary
    /// primitives with their FHIRPath expressions.
    /// </summary>
    /// <param name="node">     The current element.</param>
    /// <param name="path">     The FHIRPath to <paramref name="node"/>.</param>
    /// <param name="found">    Accumulator.</param>
    /// <param name="inspector">The model inspector used to identify choice and repeating elements.</param>
    private static void Collect(
        Base node,
        string path,
        List<(PrimitiveType, string)> found,
        ModelInspector inspector)
    {
        if (node is PrimitiveType primitive)
        {
            if (primitive is Time or FhirDateTime or Instant or Base64Binary)
            {
                found.Add((primitive, path));
            }

            // Primitives can still carry extensions.
            if (primitive.Extension is { Count: > 0 } extensions)
            {
                for (int i = 0; i < extensions.Count; i++)
                {
                    Collect(extensions[i], $"{path}.extension[{i}]", found, inspector);
                }
            }

            return;
        }

        ClassMapping? mapping = inspector.FindOrImportClassMapping(node.GetType());

        foreach (KeyValuePair<string, object> kv in node.EnumerateElements())
        {
            PropertyMapping? property = mapping?.FindMappedElementByName(kv.Key);
            bool isChoice = property?.Choice == ChoiceType.DatatypeChoice;

            if (kv.Value is Base single)
            {
                Collect(single, ChildPath(path, kv.Key, null, isChoice ? single : null), found, inspector);
            }
            else if ((kv.Value is IList list) && (kv.Value is not byte[]))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is Base item)
                    {
                        Collect(item, ChildPath(path, kv.Key, i, isChoice ? item : null), found, inspector);
                    }
                }
            }
        }
    }

    /// <summary>Builds a child FHIRPath segment.</summary>
    /// <param name="parent">     The parent path.</param>
    /// <param name="name">       The element name.</param>
    /// <param name="index">      The index for repeating elements.</param>
    /// <param name="choiceValue">The value when the element is a datatype choice.</param>
    /// <returns>The child path.</returns>
    private static string ChildPath(string parent, string name, int? index, Base? choiceValue)
    {
        string segment = index is null ? $"{parent}.{name}" : $"{parent}.{name}[{index}]";
        return choiceValue is null ? segment : $"{segment}.ofType({choiceValue.TypeName})";
    }
}
