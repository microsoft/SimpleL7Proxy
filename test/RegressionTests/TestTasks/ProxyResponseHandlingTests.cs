using System.Collections.Frozen;
using System.Collections.Specialized;
using System.Net;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Proxy;

namespace SimpleL7Proxy.Test;

[TestClass]
public sealed class ProxyResponseHandlingTests : IRegressionTestMetadata
{
    public IReadOnlyDictionary<string, RegressionFeature> RegressionFeatures { get; } =
        new Dictionary<string, RegressionFeature>
        {
            ["backend-requeue"] = new(
                "Reliability & Capacity",
                "429 retry scheduling",
                "Ensures only explicitly retryable throttling responses are requeued and that backend retry timing is interpreted consistently."),
            ["backend-exhaustion"] = new(
                "Reliability & Capacity",
                "Exhausted backend response",
                "Preserves the most useful terminal status and ordered attempt evidence when every backend attempt is exhausted."),
            ["response-header-filtering"] = new(
                "Request & Response Handling",
                "Response header filtering",
                "Prevents configured backend response and content headers from reaching synchronous or asynchronous clients.")
        };

    [TestMethod]
    public void ConfiguredGatewayHeadersAreStrippedInBothDirections()
    {
        var options = ConfigParser.ApplyEnv(new() {
            ["StripRequestHeaders"] = "ocp-apim-subscription-key,S7PREQUEUE",
            ["StripResponseHeaders"] = "S7PREQUEUE",
            ["AcceptableStatusCodes"] = "200,529"
        }, new());
        var incoming = new NameValueCollection {
            ["Ocp-Apim-Subscription-Key"] = "test-key",
            ["s7pRequeue"] = "true",
            ["X-Keep"] = "yes"
        };
        using var forwarded = new HttpRequestMessage();
        ProxyHelperUtils.CopyHeaders(incoming, forwarded, true, options.StripRequestHeaders.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
        Assert.IsFalse(forwarded.Headers.Contains("ocp-apim-subscription-key"));
        Assert.IsFalse(forwarded.Headers.Contains("S7PREQUEUE"));
        Assert.AreEqual("yes", forwarded.Headers.GetValues("X-Keep").Single());
        using var response = new HttpResponseMessage((HttpStatusCode)529);
        response.Headers.TryAddWithoutValidation("s7pRequeue", "true");
        response.Headers.TryAddWithoutValidation("X-Keep", "yes");
        var received = new ProxyData();
        ProxyHelperUtils.CopyResponseHeaders(response, received, options.StripResponseHeaders.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
        Assert.IsNull(received.Headers["S7PREQUEUE"]);
        Assert.AreEqual("yes", received.Headers["X-Keep"]);
        CollectionAssert.Contains(options.AcceptableStatusCodes, (int)response.StatusCode);
    }

    [TestMethod]
    [RegressionTestCase(
        "response-header-filtering",
        "Configured response headers are removed before delivery",
        "Filters ordinary and content headers case-insensitively while preserving headers that are not configured for removal.")]
    public void CopyResponseHeaders_FiltersConfiguredResponseAndContentHeaders()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3])
        };
        response.Headers.TryAddWithoutValidation("x-remove-response", "secret");
        response.Headers.TryAddWithoutValidation("x-keep-response", "visible");
        response.Content.Headers.TryAddWithoutValidation("x-remove-content", "secret");
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");

        var stripHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "X-REMOVE-RESPONSE",
            "X-REMOVE-CONTENT"
        };
        var proxyData = new ProxyData();

        ProxyHelperUtils.CopyResponseHeaders(response, proxyData, stripHeaders);

        Assert.IsNull(proxyData.Headers["x-remove-response"]);
        Assert.IsNull(proxyData.Headers["x-remove-content"]);
        Assert.IsNull(proxyData.ContentHeaders["x-remove-content"]);
        Assert.AreEqual("visible", proxyData.Headers["x-keep-response"]);
        Assert.AreEqual("text/plain", proxyData.ContentHeaders["Content-Type"]);
    }

    [DataTestMethod]
    [RegressionTestCase(
        "backend-requeue",
        "Only opted-in 429 responses are requeued",
        "A response must be HTTP 429 with S7PREQUEUE=true before the proxy schedules another queue attempt.")]
    [DataRow(200, "true", false, 0, "Pass through")]
    [DataRow(529, "true", false, 0, "Pass through")]
    [DataRow(429, null, false, 0, "Pass through")]
    [DataRow(429, "false", false, 0, "Process 429")]
    [DataRow(429, "TRUE", true, 1000, "Process 429")]
    public void RequeueResponse_RequiresOptedInTooManyRequests(
        int statusCode,
        string? requeueHeader,
        bool expectedShouldRequeue,
        int expectedRetryMilliseconds,
        string expectedState)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)statusCode);
        if (requeueHeader != null)
        {
            response.Headers.TryAddWithoutValidation("S7PREQUEUE", requeueHeader);
        }

        var requestAttempt = new ProxyEvent();
        var requestState = "Pass through";

        var result = ProxyWorker.CheckRequeueResponse(
            response,
            statusCode,
            requestAttempt,
            ref requestState);

        Assert.AreEqual(expectedShouldRequeue, result.shouldRequeue);
        Assert.AreEqual(expectedRetryMilliseconds, result.retryMs);
        Assert.AreEqual(expectedState, requestState);
    }

    [DataTestMethod]
    [RegressionTestCase(
        "backend-requeue",
        "Retry delay headers use defined precedence",
        "retry-after-ms must win over retry-after seconds, while missing or invalid values use the one-second default.")]
    [DataRow("250", "9", 250)]
    [DataRow(null, "3", 3000)]
    [DataRow("invalid", "4", 4000)]
    [DataRow("invalid", "invalid", 1000)]
    [DataRow(null, null, 1000)]
    public void RequeueResponse_UsesRetryHeaderPrecedence(
        string? retryAfterMilliseconds,
        string? retryAfterSeconds,
        int expectedRetryMilliseconds)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("S7PREQUEUE", "true");
        if (retryAfterMilliseconds != null)
        {
            response.Headers.TryAddWithoutValidation("retry-after-ms", retryAfterMilliseconds);
        }
        if (retryAfterSeconds != null)
        {
            response.Headers.TryAddWithoutValidation("retry-after", retryAfterSeconds);
        }

        var requestAttempt = new ProxyEvent();
        var requestState = "Pass through";

        var result = ProxyWorker.CheckRequeueResponse(
            response,
            (int)HttpStatusCode.TooManyRequests,
            requestAttempt,
            ref requestState);

        Assert.IsTrue(result.shouldRequeue);
        Assert.AreEqual(expectedRetryMilliseconds, result.retryMs);
        Assert.AreEqual("Process 429", requestState);
    }

    [TestMethod]
    [RegressionTestCase(
        "backend-requeue",
        "Inspected throttling headers remain observable",
        "A 429 response copies backend diagnostic headers into attempt telemetry while excluding restricted transport headers.")]
    public void RequeueResponse_CopiesDiagnosticHeadersAndExcludesRestrictedHeaders()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("S7PREQUEUE", "false");
        response.Headers.TryAddWithoutValidation("backendLog", "backend-a throttled");
        response.Headers.Date = DateTimeOffset.UtcNow;

        var requestAttempt = new ProxyEvent();
        var requestState = "Pass through";

        var result = ProxyWorker.CheckRequeueResponse(
            response,
            (int)HttpStatusCode.TooManyRequests,
            requestAttempt,
            ref requestState);

        Assert.IsFalse(result.shouldRequeue);
        Assert.AreEqual("backend-a throttled", requestAttempt["backendLog"]);
        Assert.AreEqual("false", requestAttempt["S7PREQUEUE"]);
        Assert.IsFalse(requestAttempt.ContainsKey("Date"));
    }

    [DataTestMethod]
    [RegressionTestCase(
        "backend-exhaustion",
        "Exhausted attempts select the terminal status",
        "The final response defaults to 503, preserves matching statuses, and uses the latest timeout or throttling-family status.")]
    [DataRow("", 503, true)]
    [DataRow("500,500", 500, true)]
    [DataRow("408,412,429", 429, true)]
    [DataRow("500,503", 503, false)]
    [DataRow("invalid,429", 429, true)]
    [DataRow("invalid", 503, true)]
    public void GenerateErrorMessage_SelectsExpectedStatus(
        string statuses,
        int expectedStatusCode,
        bool expectedStatusMatches)
    {
        var attempts = statuses.Length == 0
            ? []
            : statuses
                .Split(',')
                .Select(status => new Dictionary<string, string> { ["Status"] = status })
                .ToList();

        ProxyHelperUtils.GenerateErrorMessage(
            attempts,
            out var message,
            out var statusMatches,
            out var statusCode);

        Assert.AreEqual(expectedStatusCode, statusCode);
        Assert.AreEqual(expectedStatusMatches, statusMatches);
        StringAssert.StartsWith(message.ToString(), "Request Summary:");
    }

    [TestMethod]
    [RegressionTestCase(
        "backend-exhaustion",
        "Exhausted attempt evidence retains order",
        "The generated request summary must retain every backend attempt in execution order for diagnostics.")]
    public void GenerateErrorMessage_PreservesAttemptOrder()
    {
        var attempts = new List<Dictionary<string, string>>
        {
            new() { ["Status"] = "500", ["Backend"] = "backend-a" },
            new() { ["Status"] = "429", ["Backend"] = "backend-b" }
        };

        ProxyHelperUtils.GenerateErrorMessage(
            attempts,
            out var message,
            out _,
            out _);

        var output = message.ToString();
        var firstAttempt = output.IndexOf("\"Attempt-1\"", StringComparison.Ordinal);
        var secondAttempt = output.IndexOf("\"Attempt-2\"", StringComparison.Ordinal);

        Assert.IsTrue(firstAttempt >= 0);
        Assert.IsTrue(secondAttempt > firstAttempt);
        StringAssert.Contains(output, "backend-a");
        StringAssert.Contains(output, "backend-b");
    }
}