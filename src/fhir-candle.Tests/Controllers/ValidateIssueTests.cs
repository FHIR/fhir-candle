// <copyright file="ValidateIssueTests.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

using System.Net;
using System.Text;
using System.Text.Json;
using fhir.candle.Tests.Extensions;
using Shouldly;

namespace fhir.candle.Tests.Controllers;

/// <summary>
/// $validate outcomes for body shapes the deserializer must not silently drop, null handling in
/// repeating primitives, and FHIRPath issue expressions (choice elements typed with ofType()).
/// </summary>
[Collection(CompatibilityHostCollection.Name)]
public class ValidateIssueTests : IClassFixture<CandleWebApplicationFactory>
{
    private readonly CandleWebApplicationFactory _factory;

    public ValidateIssueTests(CandleWebApplicationFactory factory)
    {
        _factory = factory;
    }

    /// <summary>Patient bodies posted to Patient/$validate: (label, body, valid, expected expression or null).</summary>
    public static IEnumerable<object?[]> PatientCases =>
    [
        // object where a primitive belongs: the deserializer reports it instead of dropping it
        ["active-object", """{"resourceType":"Patient","active":{"id":"1"}}""", false, "Patient.active"],
        ["given-item-object", """{"resourceType":"Patient","name":[{"given":[{"id":"1"}]}]}""", false, "Patient.name[0].given[0]"],
        ["_given-object-not-array", """{"resourceType":"Patient","name":[{"given":["a"],"_given":{"id":"test"}}]}""", false, "Patient.name[0].given"],

        // empty / null arrays point at the array, or at the null entry
        ["name-empty-array", """{"resourceType":"Patient","name":[]}""", false, "Patient.name"],
        ["name-null-entry", """{"resourceType":"Patient","name":[null]}""", false, "Patient.name[0]"],
        ["given-trailing-null-without-_given", """{"resourceType":"Patient","name":[{"given":["a",null]}]}""", false, "Patient.name[0].given[1]"],

        // null alignment filler in _given describes no element
        ["_given-aligned", """{"resourceType":"Patient","name":[{"given":["a"],"_given":[{"id":"test"}]}]}""", true, null],
        ["_given-trailing-null", """{"resourceType":"Patient","name":[{"given":["a"],"_given":[{"id":"test"},null]}]}""", true, null],
        ["_given-all-null", """{"resourceType":"Patient","name":[{"given":["a"],"_given":[null,null]}]}""", true, null],
        ["given-null-filled-by-extension", """{"resourceType":"Patient","name":[{"given":[null,"test"],"_given":[{"extension":[{"url":"http://example.org/x","valueString":"x"}]},null]}]}""", true, null],

        // ele-1: an element with only an id has neither a value nor children
        ["given-id-only", """{"resourceType":"Patient","name":[{"given":[null,"test"],"_given":[{"id":"test"},null]}]}""", false, "Patient.name[0].given[0]"],
        ["birthDate-id-only", """{"resourceType":"Patient","_birthDate":{"id":"x"}}""", false, "Patient.birthDate"],
        ["maritalStatus-id-only", """{"resourceType":"Patient","maritalStatus":{"id":"x"}}""", false, "Patient.maritalStatus"],
        ["active-value-and-id", """{"resourceType":"Patient","active":true,"_active":{"id":"x"}}""", true, null],

        // choice elements are typed in issue expressions, for parse and validator issues alike
        ["observation-value-quantity", """{"resourceType":"Observation","status":"final","code":{"text":"x"},"valueQuantity":{"value":"abc"}}""", false, "Observation.value.ofType(Quantity).value"],
    ];

    /// <summary>Patient-route cases (bodies are posted directly).</summary>
    [Theory]
    [MemberData(nameof(PatientCases))]
    public async Task ValidateReportsIssuesAtExpectedExpression(string label, string body, bool valid, string? expression)
    {
        Assert.NotEmpty(label);
        string resourceType = body.Contains("\"Observation\"", StringComparison.Ordinal) ? "Observation" : "Patient";
        (HttpStatusCode status, JsonElement[] issues) = await PostValidate($"{resourceType}/$validate", body);
        AssertOutcome(status, issues, valid, expression);

        // the same target wrapped in Parameters reports the same expressions (rooted at the target)
        string wrapped = $$"""{"resourceType":"Parameters","parameter":[{"name":"resource","resource":{{body}}}]}""";
        (status, issues) = await PostValidate("$validate", wrapped);
        AssertOutcome(status, issues, valid, expression);
    }

    /// <summary>Type-level Parameters/$validate with a Parameters target (FHIR-262 primitives suite shape).</summary>
    [Theory]
    [InlineData("valueBoolean", "true", true, null)]
    [InlineData("valueBoolean", "\"true\"", false, "Parameters.parameter[0].value.ofType(boolean)")]
    [InlineData("valueInteger", "3.1", false, "Parameters.parameter[0].value.ofType(integer)")]
    [InlineData("valueUnsignedInt", "-1", false, "Parameters.parameter[0].value.ofType(unsignedInt)")]
    [InlineData("valuePositiveInt", "0", false, "Parameters.parameter[0].value.ofType(positiveInt)")]
    [InlineData("valueDecimal", "\"9.2\"", false, "Parameters.parameter[0].value.ofType(decimal)")]
    public async Task ParametersTypeValidateTypesChoiceExpressions(string key, string value, bool valid, string? expression)
    {
        string body = """{"resourceType":"Parameters","parameter":[{"name":"resource","resource":{"resourceType":"Parameters","parameter":[{"name":"x","""
            + $"\"{key}\":{value}"
            + "}]}}]}";
        (HttpStatusCode status, JsonElement[] issues) = await PostValidate("Parameters/$validate", body);
        AssertOutcome(status, issues, valid, expression);
    }

    /// <summary>A body that yields no resource at all is still rejected before validation.</summary>
    [Theory]
    [InlineData("application/fhir+json", """{"resourceType":"Patient", """)]
    [InlineData("application/fhir+json", "not json")]
    [InlineData("application/fhir+xml", """<Patient xmlns="http://hl7.org/fhir"><active value="true"/>""")]
    public async Task UnparseableBodyIsStillUnsupportedMediaType(string contentType, string body)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/fhir/r4/Patient/$validate")
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        };

        using HttpResponseMessage response = await _factory.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType, await response.Content.ReadAsStringAsync());
    }

    private async Task<(HttpStatusCode, JsonElement[])> PostValidate(string route, string body)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/fhir/r4/" + route)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/fhir+json"),
        };
        request.Headers.Accept.ParseAdd("application/fhir+json");

        using HttpResponseMessage response = await _factory.Client.SendAsync(request);
        string responseBody = await response.Content.ReadAsStringAsync();
        using JsonDocument outcome = JsonDocument.Parse(responseBody);
        outcome.RootElement.GetProperty("resourceType").GetString().ShouldBe("OperationOutcome", responseBody);
        return (response.StatusCode, outcome.RootElement.GetProperty("issue").EnumerateArray().Select(i => i.Clone()).ToArray());
    }

    private static void AssertOutcome(HttpStatusCode status, JsonElement[] issues, bool valid, string? expression)
    {
        string dump = string.Join("\n", issues.Select(i => i.GetRawText()));
        status.ShouldBe(HttpStatusCode.OK, dump);

        JsonElement[] errors = issues
            .Where(i => i.GetProperty("severity").GetString() is "error" or "fatal")
            .ToArray();

        if (valid)
        {
            errors.ShouldBeEmpty(dump);
            return;
        }

        errors.ShouldNotBeEmpty(dump);
        if (expression is not null)
        {
            errors
                .SelectMany(i => i.TryGetProperty("expression", out JsonElement e) ? e.EnumerateArray().Select(x => x.GetString()) : [])
                .ShouldContain(expression, dump);
        }
    }
}
