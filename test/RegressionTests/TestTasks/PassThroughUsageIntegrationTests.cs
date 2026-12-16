using System.Net;
using System.Text;
using System.Text.Json;

namespace SimpleL7Proxy.Test;

public sealed partial class PolicyScenarioIntegrationTests {
    private const string PassThroughResponsesJson =
        "{\"id\":\"resp_fixture\",\"object\":\"response\",\"model\":\"wire-model-v1\",\"instructions\":\"{0}\"," +
        "\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"private-response-sentinel\"}]}]," +
        "\"usage\":{\"input_tokens\":11,\"input_tokens_details\":{\"cached_tokens\":3,\"cache_write_tokens\":2}," +
        "\"output_tokens\":4,\"output_tokens_details\":{\"reasoning_tokens\":1},\"total_tokens\":15}}\n";

    [TestMethod]
    [DataRow("json-off", DisplayName = "option off: large JSON stays unobserved")]
    [DataRow("json", DisplayName = "large JSON without a model label")]
    [DataRow("json-mapped", DisplayName = "large JSON with mapped response-only model")]
    [DataRow("json-request", DisplayName = "unlisted request model blocks response estimate")]
    [DataRow("sse-mapped", DisplayName = "terminal Responses event with mapped response-only model")]
    [DataRow("json-input-only", DisplayName = "partial usage")]
    [DataRow("json-zero-output", DisplayName = "measured zero")]
    [DataRow("text", DisplayName = "non-JSON content type")]
    [DataRow("sse-anthropic", DisplayName = "Anthropic-style events")]
    [DataRow("sse-chat", DisplayName = "OpenAI-style events")]
    [DataRow("explicit-openai", DisplayName = "explicit processor")]
    [DataRow("explicit-message-json", DisplayName = "Tokenomics: Messages JSON without a model")]
    [DataRow("explicit-message-sse", DisplayName = "Tokenomics: Messages SSE with a deployment alias")]
    [DataRow("explicit-message-zero", DisplayName = "Tokenomics: measured zero replaces provisional output")]
    [DataRow("explicit-message-output", DisplayName = "Tokenomics: output alone is not complete usage")]
    [DataRow("explicit-message-start", DisplayName = "Tokenomics: no final delta")]
    [DataRow("explicit-message-missing", DisplayName = "Tokenomics: missing usage")]
    [DataRow("explicit-message-invalid", DisplayName = "Tokenomics: invalid cache count suppresses every alias")]
    [TestCategory("Integration")]
    [Timeout(120_000)]
    public async Task PassThroughUsage_ObservesDefaultProcessorResponsesWithoutChangingThem(string scenario) {
        var instructions = string.Concat(Enumerable.Repeat("private-response-sentinel \\\"quoted\\\" \\u00e9 ", 64 * 1024));
        var (extension, endpoint, processor, requestModel, body) = scenario switch {
            "json-off" or "json" or "json-mapped" or "json-request" => (".json", "file", null,
                scenario == "json-request" ? "unlisted" : null, PassThroughResponsesJson.Replace("{0}", instructions, StringComparison.Ordinal)),
            "sse-mapped" => (".txt", "file-stream", "Inline", null,
                "data: {\"type\":\"response.completed\",\"response\":{\"model\":\"wire-model-v1\",\"usage\":{\"input_tokens\":11,\"output_tokens\":4}}}\n\n"),
            "json-input-only" => (".json", "file", null, null, "{\"output\":[],\"usage\":{\"input_tokens\":11}}\n"),
            "json-zero-output" => (".json", "file", null, null, "{\"output\":[],\"usage\":{\"input_tokens\":11,\"output_tokens\":0}}\n"),
            "text" => (".txt", "file", null, null, PassThroughResponsesJson.Replace("{0}", "private-response-sentinel", StringComparison.Ordinal)),
            "explicit-message-json" => (".json", "file-stream", "Tokenomics", null,
                """{"type":"message","usage":{"input_tokens":25,"cache_read_input_tokens":10,"cache_creation_input_tokens":5,"output_tokens":15}}""" + "\n"),
            "explicit-message-output" => (".txt", "file-stream", "Tokenomics", "claude-sonnet-4-5",
                "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":15}}\n\n"),
            "explicit-message-missing" => (".json", "file-stream", "Tokenomics", "claude-sonnet-4-5",
                "{\"type\":\"message\",\"content\":[]}\n"),
            "explicit-message-invalid" => (".json", "file-stream", "Tokenomics", null,
                """{"usage":{"input_tokens":25,"output_tokens":15,"cache_read_input_tokens":-1,"total_tokens":40,"input_tokens_details":{"cached_tokens":2}},"type":"message"}""" + "\n"),
            "explicit-message-start" or "explicit-message-zero" => (".txt", "file-stream", "Tokenomics", "claude-sonnet-4-5",
                "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":7,\"output_tokens\":1}}}\n\n" +
                (scenario == "explicit-message-zero" ? "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":0}}\n\n" : "")),
            "sse-anthropic" or "explicit-message-sse" => (".txt", "file-stream",
                scenario == "sse-anthropic" ? "Inline" : "Tokenomics",
                scenario == "sse-anthropic" ? "claude-sonnet-4-5" : "deployment-alias", string.Join("\n",
                "event: message_start",
                "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_fixture\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[],\"usage\":{\"input_tokens\":25,\"cache_creation_input_tokens\":5,\"cache_read_input_tokens\":10,\"output_tokens\":1}}}",
                "",
                "event: content_block_delta",
                "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"private-response-sentinel\"}}",
                "",
                "event: message_delta",
                "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":15}}",
                "",
                "event: message_stop",
                "data: {\"type\":\"message_stop\"}",
                "", "")),
            "sse-chat" => (".txt", "file-stream", "Inline", "gpt-4o", string.Join("\n",
                "data: {\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"private-response-sentinel\"}}],\"usage\":null}",
                "",
                "data: {\"object\":\"chat.completion.chunk\",\"choices\":[],\"usage\":{\"prompt_tokens\":58,\"completion_tokens\":1000,\"total_tokens\":1058,\"prompt_tokens_details\":{\"cached_tokens\":4}}}",
                "",
                "data: [DONE]",
                "", "")),
            "explicit-openai" => (".json", "file-stream", "OpenAI", "gpt-4o",
                "{\"id\": \"chatcmpl-fixture\", \"object\": \"chat.completion\", \"model\": \"gpt-4o\", \"choices\": [{\"index\": 0, " +
                "\"message\": {\"role\": \"assistant\", \"content\": \"private-response-sentinel\"}}], " +
                "\"usage\": {\"prompt_tokens\": 11, \"completion_tokens\": 7, \"total_tokens\": 18}}\n"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        (int Input, int Output, int Cached, int Total)? expected = scenario switch {
            "json" or "json-mapped" or "json-request" => (11, 4, 3, 15),
            "sse-mapped" => (11, 4, 0, 15),
            "json-zero-output" => (11, 0, 0, 11),
            "sse-anthropic" or "explicit-message-json" or "explicit-message-sse" => (40, 15, 10, 55),
            "explicit-message-zero" => (7, 0, 0, 7),
            "sse-chat" => (58, 1000, 4, 1058),
            "explicit-openai" => (11, 7, 0, 18),
            _ => null
        };

        var fixture = $"pass-through-{scenario}-{Guid.NewGuid():N}{extension}";
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "tools", fixture);
        await File.WriteAllTextAsync(fixturePath, body);
        try {
            await RunAdmissionScenarioAsync($"pass-through-{scenario}", new Dictionary<string, string> {
                ["AdmissionMode"] = "off",
                ["TokenomicsEnable"] = "false",
                ["ObserveRequestMetadata"] = "true",
                ["ObservePassThroughUsage"] = scenario == "json-off" || processor == "Tokenomics" ? "false" : "true",
                ["EventModelLabels"] = "gpt-4o",
                ["ObservePassThroughModel"] = scenario == "json" ? "false" : "true",
                ["EventResponseModelMap"] = "wire-model-v1=gpt-4o",
                ["LogToEvents"] = "backend,proxy,tokenomics,exception",
                ["Path_observe"] = "prefix=/observe;hosts=Host_retry_after;stripprefix=true",
                ["Path_bound"] = "prefix=/unused-bound;hosts=Host_retry_after;callers=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
            }, async (proxyPort, backendUrl, eventLogPath, timeout) => {
                using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}"), Timeout = timeout };
                var requestBody = requestModel is null
                    ? """{"input":"private-fixture-sentinel"}"""
                    : $$"""{"model":"{{requestModel}}","messages":[{"content":"private-fixture-sentinel"}]}""";
                using var message = new HttpRequestMessage(HttpMethod.Post, $"/observe/{endpoint}/{fixture}") {
                    Content = new StringContent(requestBody, Encoding.UTF8, "application/json")
                };
                if (processor is not null) {
                    message.Headers.Add("X-TokenProcessor", processor);
                    message.Headers.Add("X-Streaming", "true");
                }

                using var response = await client.SendAsync(message);
                var responseBytes = await response.Content.ReadAsByteArrayAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, Encoding.UTF8.GetString(responseBytes));
                CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(body), responseBytes, "The client must receive the backend bytes unchanged.");

                await WaitForCircuitBreakerLogAsync(eventLogPath, "RequestOutcome", timeout);
                var log = await WaitForCircuitBreakerLogAsync(eventLogPath, "\"S7P-ProxyRequest\"", timeout);
                Assert.IsFalse(log.Contains("private-fixture-sentinel"));
                Assert.IsFalse(log.Contains("private-response-sentinel"));
                var events = log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
                var summary = events.Single(item => GetProperty(item, "Type") == "S7P-Tokenomics");
                var proxyRequest = events.Single(item => GetProperty(item, "Type") == "S7P-ProxyRequest");

                var estimate = scenario is "json-mapped" or "sse-mapped" ? "gpt-4o" : null;
                Assert.AreEqual(estimate, GetProperty(summary, "ResponseModel"));
                Assert.AreEqual(estimate, GetProperty(proxyRequest, "ResponseModel"));
                Assert.IsFalse(log.Contains("wire-model-v1"));
                Assert.AreEqual(estimate is null ? 0 : 2, events.Count(e => e.TryGetProperty("ResponseModel", out _)));
                Assert.AreEqual(requestModel == "gpt-4o" ? "gpt-4o" : null, GetProperty(summary, "Model"));
                Assert.AreEqual(expected is null ? "false" : "true", GetProperty(summary, "UsageAvailable"));
                Assert.AreEqual(expected?.Input.ToString(), GetProperty(summary, "InputTokens"));
                Assert.AreEqual(expected?.Output.ToString(), GetProperty(summary, "OutputTokens"));
                Assert.AreEqual(expected?.Cached.ToString(), GetProperty(summary, "CachedTokens"));
                foreach (var forbidden in new[] { "TotalTokens", "ReasoningTokens", "CacheCreationTokens", "Cost", "EffectiveModel" }) {
                    Assert.IsFalse(summary.TryGetProperty(forbidden, out _), forbidden);
                }

                Assert.AreEqual(expected is null ? "false" : "true", GetProperty(proxyRequest, "Usage.Available"));
                if (processor == "Tokenomics") {
                    Assert.AreEqual(expected is null ? "false" : "true", GetProperty(proxyRequest, "UsageAvailable"));
                    Assert.IsFalse(log.Contains("CacheCreationTokens", StringComparison.OrdinalIgnoreCase));
                    Assert.IsFalse(log.Contains("cache_creation_input_tokens", StringComparison.OrdinalIgnoreCase));
                    Assert.IsFalse(log.Contains("cache_read_input_tokens", StringComparison.OrdinalIgnoreCase));
                    Assert.IsFalse(summary.TryGetProperty("Usage.Input_Tokens", out _));
                    Assert.IsFalse(proxyRequest.TryGetProperty("InputTokens", out _));
                }
                Assert.AreEqual(expected?.Input.ToString(), GetProperty(proxyRequest, "Usage.Prompt_Tokens"));
                Assert.AreEqual(expected?.Output.ToString(), GetProperty(proxyRequest, "Usage.Completion_Tokens"));
                Assert.AreEqual(expected?.Total.ToString(), GetProperty(proxyRequest, "Usage.Total_Tokens"));
                if (scenario != "explicit-openai") {
                    var usageKeys = proxyRequest.EnumerateObject().Select(property => property.Name)
                        .Where(name => name.StartsWith("Usage.", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
                    CollectionAssert.AreEqual(expected is null
                        ? new[] { "Usage.Available" }
                        : new[] { "Usage.Available", "Usage.Cached_Tokens", "Usage.Completion_Tokens", "Usage.Prompt_Tokens", "Usage.Total_Tokens" },
                        usageKeys);
                    Assert.AreEqual(expected?.Cached.ToString(), GetProperty(proxyRequest, "Usage.Cached_Tokens"));
                }
            });
        } finally {
            File.Delete(fixturePath);
        }
    }
}
