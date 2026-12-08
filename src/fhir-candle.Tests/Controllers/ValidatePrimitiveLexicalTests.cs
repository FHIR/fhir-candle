// <copyright file="ValidatePrimitiveLexicalTests.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using System.Net;
using System.Text;
using System.Text.Json;
using FhirCandle.Models;
using FhirCandle.Utils;

namespace fhir.candle.Tests.Controllers;

/// <summary>Host with R4, R4B and R5 tenants for $validate lexical-rule tests.</summary>
public sealed class ValidatePrimitiveLexicalHost : IDisposable
{
    /// <summary>Initializes a new instance of the <see cref="ValidatePrimitiveLexicalHost"/> class.</summary>
    public ValidatePrimitiveLexicalHost()
    {
        Factory = new CandleWebApplicationFactory(
            new[]
            {
                (FhirReleases.FhirSequenceCodes.R4, "r4"),
                (FhirReleases.FhirSequenceCodes.R4B, "r4b"),
                (FhirReleases.FhirSequenceCodes.R5, "r5"),
            }.Select(t => new TenantConfiguration
            {
                FhirVersion = t.Item1,
                ControllerName = t.Item2,
                BaseUrl = $"http://localhost/fhir/{t.Item2}",
            }));
    }

    /// <summary>Gets the factory.</summary>
    public CandleWebApplicationFactory Factory { get; }

    /// <inheritdoc/>
    public void Dispose() => Factory.Dispose();
}

/// <summary>
/// $validate lexical rules for time, dateTime, instant and base64Binary
/// (see <c>ValidatePrimitiveLexicalRules</c>): hour 24 rejected, leap second accepted,
/// more than nine fractional digits accepted, time without seconds rejected,
/// empty base64Binary rejected. Cases mirror fhir262 tests/validation/primitives-test.ts,
/// except that 10+ fractional digits are deliberately accepted.
/// </summary>
[Collection(CompatibilityHostCollection.Name)]
public class ValidatePrimitiveLexicalTests : IClassFixture<ValidatePrimitiveLexicalHost>
{
    private static readonly string[] _tenants = ["r4", "r4b", "r5"];

    private static readonly (string Key, string Type, string[] Accept, string[] Reject, string[] RejectedByThisRule)[] _cases =
    [
        ("valueTime", "time",
            ["00:00:00", "12:03:00", "23:59:59", "13:37:12.132", "12:00:60", "12:00:00.0000000000", "23:59:60.123"],
            ["", "12:60:00", "12:00:61", "12:00:00Z", "2015-02-07T13:28:17"],
            ["23:02", "24:00:00", "24:00", "24:00:00.000"]),
        ("valueDateTime", "dateTime",
            [
                "0001", "2018", "1973-06", "1905-08-23", "2000-02-29", "2024-02-29",
                "2015-02-07T13:28:17-05:00", "2015-02-07T13:28:17+05:00", "2015-02-07T13:28:17-14:00",
                "2017-01-01T00:00:00Z", "2017-01-01T00:00:00.000Z", "2017-01-01T00:00:00.000000000Z",
                "2015-02-07T13:28:17+14:00", "2017-01-01T00:00:60Z", "2016-12-31T23:59:60.5+01:00",
                "2017-01-01T00:00:00.0000000000Z",
            ],
            [
                "", "201", "0000", "000a", "2000-0", "2000a01", "2000-0a", "2000-00", "2000-13", "2000-01-1",
                "2000-01-0a", "2000-01-00", "2000-01a01", "2024-02-31", "2024-01-35", "2023-02-29", "1900-02-29",
                "2015-02-07T25", "2015-02-07T15:", "2015-02-07T15:15", "2015-02-07T15:15:15",
                "2017-01-01T23:59:61Z", "2017-01-01T00:60:00Z", "2017-01-01T14a00:00Z", "2017-01-01T14:00a00Z",
                "2015-02-07T25:28:17Z", "2017-01-01T00:00:00a000Z", "2017-01-01T00:00:00.000Y",
                "2017-01-01t00:00:00z", "2015-02-07T13:28:17a05:00", "2015-02-07T13:28:17+24:00",
                "2015-02-07T13:28:17+14:01", "2015-02-07T13:28:17-14:01", "2015-02-07T13:28:17+14a00",
                "2024-02-31T00:00:60Z", "2017-01-01T00:00:60",
            ],
            ["2017-01-01T24:00:00Z", "2017-01-01T24:00:00.000+05:00"]),
        ("valueInstant", "instant",
            [
                "2015-02-07T13:28:17.239+02:00", "2017-01-01T00:00:00Z", "2015-02-07T13:28:17-14:00",
                "2017-01-01T00:00:00.000000000Z", "2017-01-01T00:00:60Z", "2017-01-01T00:00:00.0000000000Z",
            ],
            [
                "", "2017-01-01t00:00:00z", "2017-01-01T00:00:00", "2015-02-07T13:28:17-14:01",
                "2015-02-07T13:28:17.239", "2015-02-07T13:28+02:00", "201", "2018", "0000", "2018-", "2018-06",
                "1973-06", "1905-08-23", "000a", "2000-0", "2000a01", "2000-0a", "2000-00", "2000-13", "2000-01-1",
                "2000-01-0a", "2000-01-00", "2000-01a01", "2024-02-31", "2024-01-35", "2023-02-29", "2015-02-07T25",
                "2015-02-07T15:", "2015-02-07T15:15", "2015-02-07T15:15:15", "2017-01-01T23:59:61Z",
                "2017-01-01T00:60:00Z", "2017-01-01T14a00:00Z", "2017-01-01T14:00a00Z", "2015-02-07T25:28:17Z",
                "2017-01-01T00:00:00a000Z", "2017-01-01T00:00:00.000Y", "2015-02-07T13:28:17a05:00",
                "2015-02-07T13:28:17+24:00", "2015-02-07T13:28:17+14:01", "2015-02-07T13:28:17+14a00",
            ],
            ["2017-01-01T24:00:00Z"]),
        ("valueBase64Binary", "base64Binary",
            ["TWFu", "SGVsbG8gV29ybGQ=", "QUJDREVGRw=="],
            [],
            [""]),

        // Empty-string handling for other primitives is unchanged (already rejected).
        ("valueDate", "date", ["2024-02-29"], ["", "2024-02-31"], []),
        ("valueString", "string", ["text"], [""], []),
        ("valueCode", "code", ["text"], [""], []),
        ("valueUri", "uri", ["http://example.com"], [""], []),
        ("valueId", "id", ["user-name"], [""], []),
        ("valueMarkdown", "markdown", ["**Bold**"], [""], []),
    ];

    private readonly CandleWebApplicationFactory _factory;

    /// <summary>Initializes a new instance of the <see cref="ValidatePrimitiveLexicalTests"/> class.</summary>
    /// <param name="host">The host fixture.</param>
    public ValidatePrimitiveLexicalTests(ValidatePrimitiveLexicalHost host)
    {
        _factory = host.Factory;
    }

    /// <summary>Gets the accepted values.</summary>
    public static IEnumerable<object[]> AcceptCases =>
        from t in _tenants
        from c in _cases
        from v in c.Accept
        select new object[] { t, c.Key, v };

    /// <summary>Gets values rejected by the SDK (unchanged behaviour).</summary>
    public static IEnumerable<object[]> RejectCases =>
        from t in _tenants
        from c in _cases
        from v in c.Reject
        select new object[] { t, c.Key, v };

    /// <summary>Gets values the SDK accepted that these rules reject, with the expected FHIRPath.</summary>
    public static IEnumerable<object[]> RuleRejectCases =>
        from t in _tenants
        from c in _cases
        from v in c.RejectedByThisRule
        select new object[] { t, c.Key, v, $"Parameters.parameter[0].value.ofType({c.Type})" };

    /// <summary>Valid literals produce a single All OK issue.</summary>
    [Theory]
    [MemberData(nameof(AcceptCases))]
    public async Task AcceptsValidLiteral(string tenant, string key, string value)
    {
        JsonElement[] issues = await ValidateAsync(tenant, ParametersBody(key, value));
        JsonElement issue = Assert.Single(issues);
        Assert.Equal("information", issue.GetProperty("severity").GetString());
        Assert.Equal("informational", issue.GetProperty("code").GetString());
    }

    /// <summary>Invalid literals produce an error value/invalid issue.</summary>
    [Theory]
    [MemberData(nameof(RejectCases))]
    public async Task RejectsInvalidLiteral(string tenant, string key, string value)
    {
        JsonElement[] issues = await ValidateAsync(tenant, ParametersBody(key, value));
        AssertSingleValueError(issues);
    }

    /// <summary>Hour 24, time without seconds and empty base64Binary are rejected with a FHIRPath expression.</summary>
    [Theory]
    [MemberData(nameof(RuleRejectCases))]
    public async Task RejectsLiteralSdkAccepts(string tenant, string key, string value, string expression)
    {
        JsonElement[] issues = await ValidateAsync(tenant, ParametersBody(key, value));
        JsonElement issue = AssertSingleValueError(issues);
        Assert.Equal(expression, Assert.Single(issue.GetProperty("expression").EnumerateArray()).GetString());
        Assert.Contains($"'{value}'", issue.GetProperty("diagnostics").GetString());
    }

    /// <summary>Non-choice and nested elements use plain FHIRPath; leap seconds elsewhere stay valid.</summary>
    [Theory]
    [InlineData("r4")]
    [InlineData("r4b")]
    [InlineData("r5")]
    public async Task NestedAndNonChoiceElements(string tenant)
    {
        string body = """
            {"resourceType":"Bundle","type":"collection","entry":[
              {"resource":{"resourceType":"Observation","status":"final","code":{"text":"x"},
                "issued":"2017-01-01T24:00:00Z","effectiveDateTime":"2016-12-31T23:59:60Z"}},
              {"resource":{"resourceType":"Observation","status":"final","code":{"text":"x"},
                "issued":"2016-12-31T23:59:60Z","valueTime":"23:02"}}]}
            """;
        JsonElement[] issues = await ValidateAsync(tenant, body);
        Assert.Equal(2, issues.Length);
        Assert.All(issues, i =>
        {
            Assert.Equal("error", i.GetProperty("severity").GetString());
            Assert.Equal("value", i.GetProperty("code").GetString());
        });
        string?[] expressions = issues.Select(i => i.GetProperty("expression")[0].GetString()).ToArray();
        Assert.Contains("Bundle.entry[0].resource.issued", expressions);
        Assert.Contains("Bundle.entry[1].resource.value.ofType(time)", expressions);
    }

    /// <summary>XML bodies follow the same rules.</summary>
    [Fact]
    public async Task XmlBodyFollowsSameRules()
    {
        string body = """
            <Parameters xmlns="http://hl7.org/fhir"><parameter><name value="resource"/><resource>
            <Parameters><parameter><name value="a"/><valueTime value="12:00:60"/></parameter>
            <parameter><name value="b"/><valueBase64Binary value=""/></parameter></Parameters>
            </resource></parameter></Parameters>
            """;
        JsonElement[] issues = await ValidateAsync("r4", body, "application/fhir+xml");
        JsonElement issue = AssertSingleValueError(issues);
        Assert.Equal("Parameters.parameter[1].value.ofType(base64Binary)", issue.GetProperty("expression")[0].GetString());
    }

    private static string ParametersBody(string key, string value) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["resourceType"] = "Parameters",
            ["parameter"] = new object[]
            {
                new Dictionary<string, object>
                {
                    ["name"] = "resource",
                    ["resource"] = new Dictionary<string, object>
                    {
                        ["resourceType"] = "Parameters",
                        ["parameter"] = new object[] { new Dictionary<string, object> { ["name"] = "x", [key] = value } },
                    },
                },
            },
        });

    private static JsonElement AssertSingleValueError(JsonElement[] issues)
    {
        JsonElement issue = Assert.Single(issues);
        Assert.Equal("error", issue.GetProperty("severity").GetString());
        Assert.Contains(issue.GetProperty("code").GetString(), new[] { "value", "invalid" });
        return issue;
    }

    private async Task<JsonElement[]> ValidateAsync(string tenant, string body, string contentType = "application/fhir+json")
    {
        using HttpRequestMessage request = new(HttpMethod.Post, $"/fhir/{tenant}/$validate")
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        };
        request.Headers.Accept.ParseAdd("application/fhir+json");

        using HttpResponseMessage response = await _factory.Client.SendAsync(request);
        string responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, responseBody);

        using JsonDocument doc = JsonDocument.Parse(responseBody);
        Assert.Equal("OperationOutcome", doc.RootElement.GetProperty("resourceType").GetString());
        return doc.RootElement.GetProperty("issue").EnumerateArray().Select(e => e.Clone()).ToArray();
    }
}
