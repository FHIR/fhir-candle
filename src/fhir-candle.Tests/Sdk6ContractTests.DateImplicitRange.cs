// <copyright file="Sdk6ContractTests.DateImplicitRange.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

extern alias candleR4;
extern alias coreR4;

using System.Net;
using candleR4::FhirCandle.Models;
using candleR4::FhirCandle.Search;
using FhirCandle.Models;
using FhirCandle.Storage;
using fhir.candle.Tests.Extensions;
using Hl7.Fhir.ElementModel;
using Hl7.Fhir.FhirPath;
using Hl7.Fhir.Model;
using Observation = coreR4::Hl7.Fhir.Model.Observation;
using ObservationStatus = coreR4::Hl7.Fhir.Model.ObservationStatus;
using Timing = coreR4::Hl7.Fhir.Model.Timing;

namespace fhir.candle.Tests;

/// <summary>
/// Implicit ranges of stored date values: a Period end (and Timing events / bounds end) includes
/// every instant matching its precision, and a seconds fraction of n digits is 10^-n seconds wide.
/// </summary>
public partial class Sdk6ContractTests
{
    private static Period ImplicitRangePeriod(string? start, string? end) => new()
    {
        StartElement = start is null ? null : new FhirDateTime(start),
        EndElement = end is null ? null : new FhirDateTime(end),
    };

    private static bool ImplicitRangeMatches(CompatibilityReplay replay, Base value, string query) =>
        EvalDateSearch.TestDate(value.ToPocoNode(), ParseDateBoundaryQuery(replay, "Observation", "date=" + query));

    [Theory]
    // Regression: the end "2028-06" covers all of June, not just 2028-06-01T00:00.
    [InlineData("2028-01", "2028-06", "gt2028-06-15", true)]
    [InlineData("2028-01", "2028-06", "gt2028-06", false)]
    [InlineData("2028-01", "2028-06", "gt2028-07-01", false)]
    [InlineData("2028-01", "2028-06", "lt2028-01-15", true)]
    [InlineData("2028-01", "2028-06", "lt2028-01", false)]
    [InlineData("2028-01", "2028-06", "lt2028-02", true)]
    [InlineData("2028-01", "2028-06", "eq2028", true)]
    [InlineData("2028-01", "2028-06", "eq2028-01-01", false)]
    [InlineData("2028-01", "2028-06", "eq2028-06", false)]
    [InlineData("2028-01", "2028-06", "ge2028-06-30", true)]
    [InlineData("2028-01", "2028-06", "ge2028-07-01", false)]
    [InlineData("2028-01", "2028-06", "le2028-01-01", true)]
    [InlineData("2028-01", "2028-06", "le2027-12-31", false)]
    // Partial-precision start and end of the same unit cover the whole unit.
    [InlineData("2028-06", "2028-06", "eq2028-06", true)]
    [InlineData("2028-06-15", "2028-06-15", "eq2028-06-15", true)]
    [InlineData("2028-06-15", "2028-06-15", "gt2028-06-15T12:00:00Z", true)]
    // Time precision: a seconds end covers the whole second, a fraction end covers 10^-n seconds.
    [InlineData("2028-06-15T10:00:00Z", "2028-06-15T10:00:00Z", "gt2028-06-15T10:00:00.5Z", true)]
    [InlineData("2028-06-15T10:00:00Z", "2028-06-15T10:00:00Z", "eq2028-06-15T10:00:00Z", true)]
    [InlineData("2028-06-15T10:00:00Z", "2028-06-15T10:00:00.5Z", "gt2028-06-15T10:00:00Z", false)]
    [InlineData("2028-06-15T10:00:00Z", "2028-06-15T10:00:00.5Z", "eq2028-06-15T10:00:00Z", true)]
    [InlineData("2028-01-01T00:00:00Z", "2028-12-31T23:59:59.999Z", "eq2028", true)]
    [InlineData("2028-01-01T00:00:00Z", "2028-12-31T23:59:59.999Z", "gt2028", false)]
    // A missing boundary is unbounded.
    [InlineData("2028-01", null, "gt3000", true)]
    [InlineData("2028-01", null, "eq2028", false)]
    [InlineData("2028-01", null, "lt2028-01", false)]
    [InlineData(null, "2028-06", "lt1900", true)]
    [InlineData(null, "2028-06", "gt2028-06-15", true)]
    [InlineData(null, "2028-06", "gt2028-07", false)]
    public void DateImplicitRangePeriodUsesWholeEndPrecision(string? start, string? end, string query, bool expected)
    {
        using CompatibilityReplay replay = DateBoundaryNativeReplay();
        Assert.Equal(expected, ImplicitRangeMatches(replay, ImplicitRangePeriod(start, end), query));
    }

    [Theory]
    // Events alone: the last event contributes its whole implicit range.
    [InlineData(new[] { "2028-01-10", "2028-03" }, null, null, "gt2028-03-15", true)]
    [InlineData(new[] { "2028-01-10", "2028-03" }, null, null, "eq2028", true)]
    [InlineData(new[] { "2028-01-10", "2028-03" }, null, null, "eq2028-01", false)]
    [InlineData(new[] { "2028-01-10", "2028-03" }, null, null, "lt2028-01-10", false)]
    [InlineData(new[] { "2028-01-10", "2028-03" }, null, null, "lt2028-01-11", true)]
    // Mixed precision: compare computed ranges, not FhirDateTime values.
    [InlineData(new[] { "2028-03-15T10:00:00Z", "2028-03" }, null, null, "gt2028-03-20", true)]
    [InlineData(new[] { "2028-03-15T10:00:00Z", "2028-03" }, null, null, "lt2028-03-01", false)]
    [InlineData(new[] { "2028-03-15T10:00:00Z", "2028-03" }, null, null, "lt2028-03-02", true)]
    [InlineData(new[] { "2028-03-31T23:59:59Z", "2028-03" }, null, null, "eq2028-03", true)]
    [InlineData(new[] { "2028-06-15T10:00:00.5Z" }, null, null, "eq2028-06-15T10:00:00Z", true)]
    // boundsPeriod alone: the end covers its whole precision.
    [InlineData(new string[0], "2028-01", "2028-06", "gt2028-06-15", true)]
    [InlineData(new string[0], "2028-01", "2028-06", "eq2028", true)]
    [InlineData(new string[0], "2028-01", "2028-06", "gt2028-06", false)]
    // Events and boundsPeriod: the union (lowest start, highest end).
    [InlineData(new[] { "2028-02-10" }, "2028-01", "2028-06", "gt2028-06-15", true)]
    [InlineData(new[] { "2028-02-10" }, "2028-01", "2028-06", "lt2028-01-15", true)]
    [InlineData(new[] { "2028-02-10" }, "2028-01", "2028-06", "eq2028-02", false)]
    [InlineData(new[] { "2028-02-10" }, "2028-01", "2028-06", "eq2028", true)]
    [InlineData(new[] { "2028-08-01" }, "2028-01", "2028-06", "gt2028-07", true)]
    [InlineData(new[] { "2027-12-31" }, "2028-01", "2028-06", "lt2028", true)]
    [InlineData(new[] { "2027-12-31" }, "2028-01", "2028-06", "eq2028", false)]
    public void DateImplicitRangeTimingUsesUnionOfEventAndBoundsRanges(string[] events, string? boundsStart, string? boundsEnd,
        string query, bool expected)
    {
        using CompatibilityReplay replay = DateBoundaryNativeReplay();
        Timing timing = new() { EventElement = events.Select(e => new FhirDateTime(e)).ToList() };
        if (boundsStart is not null || boundsEnd is not null)
        {
            timing.Repeat = new() { Bounds = ImplicitRangePeriod(boundsStart, boundsEnd) };
        }

        Assert.Equal(expected, ImplicitRangeMatches(replay, timing, query));
    }

    [Theory]
    // Regression: ".999" is [.999, 1.000) and stays inside 2028.
    [InlineData("2028-12-31T23:59:59.999Z", "eq2028", true)]
    [InlineData("2028-12-31T23:59:59.999Z", "eq2028-12-31", true)]
    [InlineData("2028-12-31T23:59:59.999Z", "eq2028-12-31T23:59:59Z", true)]
    [InlineData("2028-12-31T23:59:59.999Z", "eq2028-12-31T23:59:59.999Z", true)]
    [InlineData("2028-12-31T23:59:59.999Z", "eq2028-12-31T23:59:59.9990Z", false)]
    [InlineData("2028-12-31T23:59:59.999Z", "eq2029", false)]
    [InlineData("2028-12-31T23:59:59.999Z", "gt2028", false)]
    [InlineData("2028-12-31T23:59:59.999Z", "lt2029", true)]
    [InlineData("2028-12-31T23:59:59.999Z", "ge2029-01-01", false)]
    [InlineData("2028-12-31T23:59:59.999Z", "le2028-12-31T23:59:59.998Z", false)]
    [InlineData("2028-12-31T23:59:59.999Z", "le2028-12-31T23:59:59.999Z", true)]
    [InlineData("2028-12-31T23:59:59Z", "eq2028-12-31T23:59:59.999Z", false)]
    [InlineData("2028-12-31T23:59:59Z", "gt2028-12-31T23:59:59.999Z", false)]
    [InlineData("2028-12-31T23:59:59Z", "lt2028-12-31T23:59:59.999Z", true)]
    [InlineData("2028-06-15T10:00:00.5+01:00", "eq2028-06-15T09:00:00Z", true)]
    [InlineData("2028-06-15T10:00:00.5+01:00", "eq2028-06-15T09:00:00.5Z", true)]
    [InlineData("2028-06-15T10:00:00.1234567+00:00", "eq2028-06-15T10:00:00.1234567Z", true)]
    // More than nine fractional digits are accepted (one tick wide).
    [InlineData("2028-06-15T10:00:00.1234567890123Z", "eq2028-06-15T10:00:00.123Z", true)]
    [InlineData("2028-06-15T10:00:00.1234567890123Z", "eq2028-06-15T10:00:00.1234567890123Z", true)]
    [InlineData("2028-06-15T10:00:00.1234567012345Z", "gt2028-06-15T10:00:00.1234567Z", false)]
    public void DateImplicitRangeFractionWidthMatchesPrecision(string stored, string query, bool expected)
    {
        using CompatibilityReplay replay = DateBoundaryNativeReplay();
        Assert.Equal(expected, ImplicitRangeMatches(replay, new FhirDateTime(stored), query));
    }

    [Theory]
    [InlineData("2028-12-31T23:59:59.9Z", 1_000_000)]
    [InlineData("2028-12-31T23:59:59.99Z", 100_000)]
    [InlineData("2028-12-31T23:59:59.999Z", 10_000)]
    [InlineData("2028-12-31T23:59:59.9999Z", 1_000)]
    [InlineData("2028-12-31T23:59:59.99999", 100)]
    [InlineData("2028-12-31T23:59:59.999999Z", 10)]
    [InlineData("2028-12-31T23:59:59.9999999Z", 1)]
    [InlineData("2028-12-31T23:59:59.0000000001Z", 1)]
    [InlineData("2028-12-31T23:59:59.00000000000000000000000000000000000001Z", 1)]
    [InlineData("2028-12-31T23:59:59.0000000001+05:30", 1)]
    public void DateImplicitRangeFractionWidthIsClampedAtTicks(string literal, long width)
    {
        Assert.True(ParsedSearchParameter.TryParseFhirDate(literal, out DateTimeOffset start, out DateTimeOffset end), literal);
        Assert.Equal(width - 1, (end - start).Ticks);
        Assert.Equal(TimeSpan.Zero, start.Offset);
    }

    [Fact]
    public void DateImplicitRangePeriodEndMatchesThroughStoreSearch()
    {
        using CompatibilityReplay replay = DateBoundaryNativeReplay();
        IFhirStore store = replay.GetOwnedStore("m12-native");
        Observation inRange = new()
        {
            Status = ObservationStatus.Final,
            Code = new() { Text = "period" },
            Effective = ImplicitRangePeriod("2028-01", "2028-06"),
        };
        Observation control = new()
        {
            Status = ObservationStatus.Final,
            Code = new() { Text = "control" },
            Effective = ImplicitRangePeriod("2028-01", "2028-05"),
        };
        Assert.True(TryWriteDateBoundaryNative(store, inRange, out FhirResponseContext written));
        Assert.True(TryWriteDateBoundaryNative(store, control, out _));

        Assert.True(store.PerformInteraction(new(store, "GET", "Observation?date=gt2028-06-15"),
            out FhirResponseContext response, serializeReturn: false));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Bundle bundle = Assert.IsType<Bundle>(response.Resource);
        Assert.Equal(written.Id, Assert.IsAssignableFrom<Resource>(Assert.Single(bundle.Entry).Resource).Id);
    }
}
