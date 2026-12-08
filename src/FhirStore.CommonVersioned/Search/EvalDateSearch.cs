// <copyright file="EvalDateSearch.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using FhirCandle.Models;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.FhirPath;
using Hl7.Fhir.Model;
using static FhirCandle.Search.SearchDefinitions;

namespace FhirCandle.Search;

/// <summary>A class that contains functions to test date inputs against various FHIR types.</summary>
public static class EvalDateSearch
{
    /// <summary>Performs a search test for a date type.</summary>
    /// <param name="valueNode">The value node.</param>
    /// <param name="sp">       The sp.</param>
    /// <returns>True if it succeeds, false if it fails.</returns>
    public static bool TestDate(PocoNode? valueNode, ParsedSearchParameter sp)
    {
        if (valueNode?.Poco is null)
        {
            return false;
        }

        DateTimeOffset valueStart = DateTimeOffset.MinValue;
        DateTimeOffset valueEnd = DateTimeOffset.MaxValue;

        switch (valueNode.Poco)
        {
            case Instant fi:
                valueStart = fi.Value ?? DateTimeOffset.MinValue;
                valueEnd = fi.Value ?? DateTimeOffset.MaxValue;
                break;

            case FhirDateTime fdt:
                if (!ParsedSearchParameter.TryParseFhirDate(fdt.Value, out valueStart, out valueEnd))
                {
                    return false;
                }
                break;

            case Date fd:
                if (!ParsedSearchParameter.TryParseFhirDate(fd.Value, out valueStart, out valueEnd))
                {
                    return false;
                }
                break;

            // Note that there is currently no way to actually search for a time
            //case Hl7.Fhir.ElementModel.Types.Time fhirTime:
            //    break;

            case Period fp:
                if (!TryGetPeriodRange(fp, out valueStart, out valueEnd))
                {
                    return false;
                }
                break;

            case Timing ft:
                {
                    // The searchable range of a Timing is the union of all event ranges and
                    // the boundsPeriod (lowest start, highest end). Each element contributes
                    // its full implicit range, compared as DateTimeOffsets rather than as
                    // mixed-precision FhirDateTime values.
                    bool hasRange = false;
                    valueStart = DateTimeOffset.MaxValue;
                    valueEnd = DateTimeOffset.MinValue;

                    foreach (FhirDateTime evt in ft.EventElement)
                    {
                        if (string.IsNullOrEmpty(evt?.Value))
                        {
                            continue;
                        }

                        if (!ParsedSearchParameter.TryParseFhirDate(evt.Value, out DateTimeOffset evtStart, out DateTimeOffset evtEnd))
                        {
                            return false;
                        }

                        UnionRange(ref hasRange, ref valueStart, ref valueEnd, evtStart, evtEnd);
                    }

                    if (ft.Repeat?.Bounds is Period boundsPeriod)
                    {
                        if (!TryGetPeriodRange(boundsPeriod, out DateTimeOffset boundsStart, out DateTimeOffset boundsEnd))
                        {
                            return false;
                        }

                        UnionRange(ref hasRange, ref valueStart, ref valueEnd, boundsStart, boundsEnd);
                    }
                    else if (!hasRange && (ft.Repeat?.Bounds is FhirDateTime boundsDateTime))
                    {
                        if (!ParsedSearchParameter.TryParseFhirDate(boundsDateTime.Value, out DateTimeOffset boundsStart, out DateTimeOffset boundsEnd))
                        {
                            return false;
                        }

                        UnionRange(ref hasRange, ref valueStart, ref valueEnd, boundsStart, boundsEnd);
                    }

                    if (!hasRange)
                    {
                        // TODO: need to check boundsRange, look for others
                        return false;
                    }
                }

                break;

            default:
                Console.WriteLine($"Unknown valueNode type: {valueNode.GetValue()?.GetType()}");
                break;
        }

        if ((sp.ValueDateStarts is null) || 
            (sp.ValueDateEnds is null) ||
            (sp.ValueDateStarts.Length != sp.ValueDateEnds.Length))
        {
            return false;
        }

        // traverse values and prefixes
        for (int i = 0; i < sp.ValueDateStarts.Length; i++)
        {
            if (sp.IgnoredValueFlags[i])
            {
                continue;
            }

            // either grab the prefix or default to equality (number default prefix is equality)
            SearchPrefixCodes prefix =
                ((sp.Prefixes?.Length ?? 0) > i)
                ? sp.Prefixes![i] ?? SearchPrefixCodes.Equal
                : SearchPrefixCodes.Equal;

            switch (prefix)
            {
                case SearchPrefixCodes.Equal:
                default:

                    if ((valueStart >= sp.ValueDateStarts[i]) && (valueEnd <= sp.ValueDateEnds[i]))
                    {
                        return true;
                    }

                    break;

                case SearchPrefixCodes.NotEqual:
                    // ne: target interval is NOT wholly inside the search interval
                    if (!((valueStart >= sp.ValueDateStarts[i]) && (valueEnd <= sp.ValueDateEnds[i])))
                    {
                        return true;
                    }

                    break;

                case SearchPrefixCodes.GreaterThan:
                    // gt: target extends past the end of the search range
                    // https://www.hl7.org/fhir/R4/search.html#prefix
                    if (valueEnd > sp.ValueDateEnds[i])
                    {
                        return true;
                    }
                    break;

                case SearchPrefixCodes.LessThan:
                    // lt: target starts before the start of the search range
                    if (valueStart < sp.ValueDateStarts[i])
                    {
                        return true;
                    }
                    break;

                case SearchPrefixCodes.GreaterThanOrEqual:
                    // ge: target intersects [reqStart, +inf)
                    if (valueEnd >= sp.ValueDateStarts[i])
                    {
                        return true;
                    }
                    break;

                case SearchPrefixCodes.LessThanOrEqual:
                    // le: target intersects (-inf, reqEnd]
                    if (valueStart <= sp.ValueDateEnds[i])
                    {
                        return true;
                    }
                    break;

                case SearchPrefixCodes.StartsAfter:
                    if (valueStart > sp.ValueDateEnds[i])
                    {
                        return true;
                    }
                    break;

                case SearchPrefixCodes.EndsBefore:
                    if (valueEnd < sp.ValueDateStarts[i])
                    {
                        return true;
                    }
                    break;

                case SearchPrefixCodes.Approximately:
                    // precision-aware fixed window around the search value;
                    // match if the target interval overlaps the expanded search interval.
                    // FHIR R4 leaves the window semantics to the implementation; window sizes
                    // are derived from the granularity of the search string in
                    // DateSearchLiteral.TryParse.
                    //
                    // ValueDateApproxDeltas is invariably allocated alongside
                    // ValueDateStarts / ValueDateEnds at parse time (see
                    // ParsedSearchParameter.ProcessTypedValues, SearchParamType.Date),
                    // so length mismatch should never happen — guarded with a Debug.Assert
                    // to catch future producer-side bugs in debug builds.
                    {
                        System.Diagnostics.Debug.Assert(
                            sp.ValueDateApproxDeltas is not null && sp.ValueDateApproxDeltas.Length > i,
                            "ValueDateApproxDeltas length mismatch in EvalDateSearch.Approximately; producer invariant violated.");
                        TimeSpan delta = sp.ValueDateApproxDeltas![i];

                        DateSearchRange expanded = DateSearchRange.Expand(sp.ValueDateStarts[i], sp.ValueDateEnds[i], delta);

                        if ((valueStart <= expanded.End) && (valueEnd >= expanded.Start))
                        {
                            return true;
                        }
                    }
                    break;
            }
        }

        // if we did not find a match, this test failed
        return false;
    }

    /// <summary>
    /// Gets the searchable range of a Period: the start of the start's implicit range through the
    /// end of the end's implicit range (the end value includes any matching date/time). A missing
    /// start or end is unbounded.
    /// </summary>
    /// <param name="period">    The period.</param>
    /// <param name="valueStart">[out] The range start.</param>
    /// <param name="valueEnd">  [out] The range end (inclusive).</param>
    /// <returns>False if either boundary is present but not a valid date.</returns>
    private static bool TryGetPeriodRange(Period period, out DateTimeOffset valueStart, out DateTimeOffset valueEnd)
    {
        valueStart = DateTimeOffset.MinValue;
        valueEnd = DateTimeOffset.MaxValue;

        string? start = period.StartElement?.Value;
        if (!string.IsNullOrEmpty(start) &&
            !ParsedSearchParameter.TryParseFhirDate(start, out valueStart, out _))
        {
            return false;
        }

        string? end = period.EndElement?.Value;
        if (!string.IsNullOrEmpty(end) &&
            !ParsedSearchParameter.TryParseFhirDate(end, out _, out valueEnd))
        {
            return false;
        }

        return true;
    }

    /// <summary>Expands an accumulated range to include another range.</summary>
    private static void UnionRange(ref bool hasRange, ref DateTimeOffset start, ref DateTimeOffset end,
        DateTimeOffset otherStart, DateTimeOffset otherEnd)
    {
        if (!hasRange)
        {
            start = otherStart;
            end = otherEnd;
            hasRange = true;
            return;
        }

        if (otherStart < start)
        {
            start = otherStart;
        }

        if (otherEnd > end)
        {
            end = otherEnd;
        }
    }
}
