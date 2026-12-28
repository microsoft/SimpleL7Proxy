using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SimpleL7Proxy.Events;

namespace SimpleL7Proxy.Proxy;

/// <summary>
/// Utility class for HTTP header manipulation, response generation, and logging operations
/// used by the proxy worker.
/// </summary>
public static class ProxyHelperUtils
{
    internal static readonly ImmutableArray<string> DebugControlHeaders =
        ["S7PDEBUG", "S7PDEBUGSTREAM", "S7PDEBUGBODY"];

    // Exclude hop-by-hop and restricted headers that HttpListener manages
    private static readonly FrozenSet<string> ExcludedHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Transfer-Encoding", "Connection", "Proxy-Connection",
        "Keep-Alive", "Upgrade", "Trailer", "TE", "Date", "Server"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Copies headers from a NameValueCollection to an HttpRequestMessage.
    /// </summary>
    /// <param name="sourceHeaders">The source headers to copy from</param>
    /// <param name="targetMessage">The target HTTP request message</param>
    /// <param name="ignoreHeaders">If true, skip S7P and X-MS-CLIENT headers and content-length</param>
    public static void CopyHeaders(
        NameValueCollection sourceHeaders,
        HttpRequestMessage? targetMessage,
        bool ignoreHeaders = false,
        FrozenSet<string>? stripHeaders = null)
    {
        if (targetMessage == null) return;

        foreach (var key in sourceHeaders.AllKeys)
        {
            if (key == null) continue;

            // Skip headers in the strip list
            if (stripHeaders != null && stripHeaders.Contains(key, StringComparer.OrdinalIgnoreCase))
                continue;

            if (!ignoreHeaders || (!key.StartsWith("S7P") && !key.StartsWith("X-MS-CLIENT", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("content-length", StringComparison.OrdinalIgnoreCase)))
            {
                targetMessage.Headers.TryAddWithoutValidation(key, sourceHeaders[key]);
            }
        }
    }

    internal static void FinalizeBackendRequest(HttpRequestMessage message, RequestData request, int bodyLength, ILogger logger) {
        // Also strip headers introduced after the client copy (e.g. by host authentication).
        foreach (var header in DebugControlHeaders) {
            message.Headers.Remove(header);
            message.Content?.Headers.Remove(header);
        }

        if (!request.Debug) return;
        logger.LogDebug("> {Method} {FullURL} {BodyLength} bytes", request.Method, request.FullURL, bodyLength);
        LogHeaders(message.Headers, ">", logger);
        if (message.Content is not null)
            LogHeaders(message.Content.Headers, "  >", logger);
    }

    /// <summary>
    /// Returns the request's exported opaque MID and validated route label for log correlation.
    /// </summary>
    internal static (string? Mid, string? Route) LogIdentifiers(RequestData? request) {
        var route = request?.EventData?.ExportRoute;
        return (ProxyEvent.ExportPolicy.Correlation(request?.MID), EventExportPolicy.IsLabel(route) ? route : null);
    }

    /// <summary>
    /// Logs a request-scoped issue with metadata only: the proxy-generated GUID, the opaque MID, the validated
    /// route label and the exception type. URLs, paths, user IDs and exception text or objects are never logged.
    /// </summary>
    internal static void LogRequestIssue(ILogger logger, LogLevel level, string summary, RequestData? request, Exception? error = null) {
        var (mid, route) = LogIdentifiers(request);
        var errorType = error is ProxyErrorException proxyError ? $"{nameof(ProxyErrorException)}.{proxyError.Type}" : error?.GetType().Name;
        logger.Log(level, "{Summary} [Guid: {Guid}, MID: {MID}, Route: {MatchedRoute}, ErrorType: {ErrorType}]",
            summary, request?.Guid, mid, route, errorType);
    }

    /// <summary>
    /// Copies response headers from an HttpResponseMessage to a ProxyData object.
    /// </summary>
    /// <param name="response">The HTTP response message to copy headers from</param>
    /// <param name="pr">The ProxyData object to copy headers to</param>
    /// <param name="stripHeaders">Optional set of response headers that must not be copied</param>
    public static void CopyResponseHeaders(
        HttpResponseMessage response,
        ProxyData pr,
        IReadOnlySet<string>? stripHeaders = null)
    {
        // Response headers
        foreach (var header in response.Headers)
        {
            if (ExcludedHeaders.Contains(header.Key) || stripHeaders?.Contains(header.Key) == true) continue;
            pr.Headers[header.Key] = string.Join(", ", header.Value);
        }

        // Content headers
        foreach (var header in response.Content.Headers)
        {
            if (stripHeaders?.Contains(header.Key) == true) continue;

            var value = string.Join(", ", header.Value);
            pr.ContentHeaders[header.Key] = value;

            if (!ExcludedHeaders.Contains(header.Key))
            {
                pr.Headers[header.Key] = value;
            }
        }
    }

    /// <summary>
    /// Logs HTTP headers for debugging purposes.
    /// </summary>
    /// <param name="headers">The headers to log</param>
    /// <param name="prefix">A prefix string to prepend to each log line</param>
    /// <param name="logger">The logger instance to use</param>
    public static void LogHeaders(
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers, 
        string prefix, 
        ILogger logger)
    {
        foreach (var header in headers)
        {
            if (ProxyEvent.ExportPolicy.IsAttributionHeader(header.Key)) continue;
            var firstValue = header.Value.FirstOrDefault();
            var shouldRedact = firstValue is not null &&
                (firstValue.StartsWith("Bearer", StringComparison.OrdinalIgnoreCase) ||
                 header.Key.EndsWith("-key", StringComparison.OrdinalIgnoreCase));

            if (shouldRedact)
            {
                logger.LogInformation("{Prefix} {HeaderKey} : <REDACTED>", prefix, header.Key);
            }
            else
            {
                logger.LogInformation("{Prefix} {HeaderKey} : {HeaderValues}", prefix, header.Key, string.Join(", ", header.Value));
            }
        }
    }

    /// <summary>
    /// Generates an error message with request summary details when all backend hosts fail.
    /// </summary>
    /// <param name="incompleteRequests">List of incomplete request attempt details</param>
    /// <param name="sb">Output: StringBuilder containing the formatted error message</param>
    /// <param name="statusMatches">Output: True if all status codes are the same or all are timeout-related</param>
    /// <param name="currentStatusCode">Output: The determined status code to return</param>
    public static void GenerateErrorMessage(
        List<Dictionary<string, string>> incompleteRequests, 
        out StringBuilder sb, 
        out bool statusMatches, 
        out int currentStatusCode)
    {
        sb = new StringBuilder();
        sb.AppendLine("Request Summary:");
        statusMatches = true;
        currentStatusCode = 503; // Default to Service Unavailable if no hosts attempted

        var statusCodes = new List<int>();

        int iter = 0;
        Dictionary<string, object> requestSummary = [];
        foreach (var requestAttempt in incompleteRequests)
        {
            if (requestAttempt.TryGetValue("Status", out var statusStr) && int.TryParse(statusStr, out var status))
            {
                statusCodes.Add(status);
            }

            iter++;
            requestSummary["Attempt-" + iter] = requestAttempt;
        }

        if (statusCodes.Count > 0)
        {
            // If all status codes are 408 or 412, use the latest (last) one
            if (statusCodes.All(s => s == 408 || s == 412 || s == 429))
            {
                currentStatusCode = statusCodes.Last();
                statusMatches = true;
            }
            // If all status codes are the same, return that one
            else if (statusCodes.Distinct().Count() == 1)
            {
                currentStatusCode = statusCodes.First();
                statusMatches = true;
            }
            else
            {
                statusMatches = false;
                currentStatusCode = statusCodes.Last();
            }
        }
        // else: statusCodes.Count == 0, use default 503 Service Unavailable
        
        sb.AppendLine(JsonSerializer.Serialize(requestSummary, new JsonSerializerOptions { WriteIndented = true }));
        sb.AppendLine();
    }

    /// <summary>
    /// Adds incomplete request details to event data for telemetry.
    /// </summary>
    /// <param name="incompleteRequests">List of incomplete request attempt details</param>
    /// <param name="eventData">The event data dictionary to add to</param>
    public static void AddIncompleteRequestsToEventData(
        List<Dictionary<string, string>> incompleteRequests, 
        System.Collections.Concurrent.ConcurrentDictionary<string, string> eventData)
    {
        int i = 0;
        foreach (var summary in incompleteRequests)
        {
            i++;
            foreach (var key in summary.Keys)
            {
                eventData[$"Attempt-{i}-{key}"] = summary[key];
            }
        }
    }

    /// <summary>
    /// Records incomplete request details to event data and returns the appropriate status code.
    /// </summary>
    /// <param name="data">Event data dictionary to record to</param>
    /// <param name="statusCode">The status code to record</param>
    /// <param name="message">Error message to include</param>
    /// <param name="incompleteRequests">Optional list of incomplete request details</param>
    /// <param name="e">Optional exception that occurred</param>
    /// <returns>The status code passed in</returns>
    public static HttpStatusCode RecordIncompleteRequests(
        System.Collections.Concurrent.ConcurrentDictionary<string, string> data,
        HttpStatusCode statusCode,
        string message,
        List<Dictionary<string, string>>? incompleteRequests = null,
        Exception? e = null)
    {
        data["Status"] = statusCode.ToString();
        data["Message"] = message;

        if (incompleteRequests != null)
        {
            AddIncompleteRequestsToEventData(incompleteRequests, data);
        }

        return statusCode;
    }
}
