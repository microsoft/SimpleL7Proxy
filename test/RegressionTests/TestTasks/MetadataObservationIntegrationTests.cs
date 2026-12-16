using System.Net;
using System.Text;
using System.Text.Json;

namespace SimpleL7Proxy.Test;

public sealed partial class PolicyScenarioIntegrationTests {
    [TestMethod]
    [TestCategory("Integration")]
    [Timeout(120_000)]
    public async Task EngineSummary_UsesRequestMethodForDecisionAndOutcome() {
        await RunAdmissionScenarioAsync("engine-method", new Dictionary<string, string> {
            ["AdmissionMode"] = "off",
            ["TokenomicsEnable"] = "true",
            ["TokenomicsMetricsServer"] = "http://127.0.0.1:{BACKEND_A_PORT}",
            ["TokenomicsOptions"] = "DefaultAction=Bypass",
            ["LogToEvents"] = "backend,proxy,tokenomics,exception",
            ["Path_engine"] = "prefix=/engine;hosts=Host_retry_after;stripprefix=true",
            ["Path_bound"] = "prefix=/unused-bound;hosts=Host_retry_after;callers=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
        }, async (proxyPort, _, eventLogPath, timeout) => {
            using var client = new HttpClient { Timeout = timeout };
            using var body = new StringContent("""{"model":"gpt-4o","messages":[]}""", Encoding.UTF8, "application/json");
            using var response = await client.PostAsync($"http://127.0.0.1:{proxyPort}/engine/echo/resource", body);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var log = await WaitForCircuitBreakerLogAsync(eventLogPath, "RequestOutcome", timeout);
            var summaries = log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .Where(item => GetProperty(item, "Type") == "S7P-Tokenomics").ToArray();
            foreach (var kind in new[] { "PolicyDecision", "RequestOutcome" }) {
                Assert.AreEqual("POST", GetProperty(summaries.Single(item => GetProperty(item, "RecordKind") == kind), "Method"), kind);
            }
        });
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [TestCategory("Integration")]
    [Timeout(120_000)]
    public async Task MetadataObservation_LocalRequestPreservesResponseAndDoesNotActivatePolicy(bool enabled, bool requeue) {
        await RunAdmissionScenarioAsync($"metadata-{enabled}-{requeue}", new Dictionary<string, string> {
            ["AdmissionMode"] = "off",
            ["TokenomicsEnable"] = "false",
            ["ObserveRequestMetadata"] = enabled.ToString(),
            ["IterationMode"] = requeue ? "MultiPass" : "SinglePass",
            ["EventModelLabels"] = "gpt-4o",
            ["LogToEvents"] = "backend,proxy,tokenomics,exception",
            ["Path_observe"] = "prefix=/observe;hosts=Host_retry_after;stripprefix=true",
            ["Path_bound"] = "prefix=/unused-bound;hosts=Host_retry_after;callers=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
        }, async (proxyPort, backendUrl, eventLogPath, timeout) => {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}"), Timeout = timeout };
            var path = requeue ? "/observe/retry-after-once?key=metadata&retryAfterMs=50&failures=2" : "/observe/echo/resource";
            using var message = new HttpRequestMessage(HttpMethod.Post, path) {
                Content = new StringContent("""{"model":"gpt-4o","messages":[{"content":"private-fixture-sentinel"}]}""",
                    Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(message);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.AreEqual(requeue ? "Retry succeeded" : "Hello, world!", await response.Content.ReadAsStringAsync());
            Assert.IsFalse(response.Headers.Contains("x-LLMModel"));
            Assert.IsFalse(response.Headers.Contains("S7P-Admission-Decision"));
            if (requeue) {
                Assert.IsTrue(response.Headers.Contains("Request-Requeue-Delay"));
                using var counts = JsonDocument.Parse(await client.GetStringAsync(backendUrl + "/stress-stats"));
                Assert.AreEqual(3, counts.RootElement.GetProperty("/retry-after-once").GetInt32());
            }
            var log = await WaitForCircuitBreakerLogAsync(eventLogPath, enabled ? "RequestOutcome" : "S7P-ProxyRequest", timeout);
            Assert.IsFalse(log.Contains("private-fixture-sentinel"));
            var events = log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
            var summaries = events.Where(item => GetProperty(item, "Type") == "S7P-Tokenomics").ToArray();
            Assert.AreEqual(enabled ? 1 : 0, summaries.Length);
            if (enabled) {
                Assert.AreEqual("RequestOutcome", GetProperty(summaries[0], "RecordKind"));
                Assert.AreEqual("POST", GetProperty(summaries[0], "Method"));
                Assert.AreEqual("gpt-4o", GetProperty(summaries[0], "Model"));
                Assert.AreEqual("false", GetProperty(summaries[0], "UsageAvailable"));
                Assert.AreEqual("Path_observe", GetProperty(summaries[0], "MatchedRoute"));
                Assert.AreEqual(requeue ? "3" : "1", GetProperty(summaries[0], "LifetimeBackendAttempts"));
                Assert.IsFalse(summaries[0].TryGetProperty("InputTokens", out _));
                Assert.IsFalse(summaries[0].TryGetProperty("OutputTokens", out _));
                Assert.IsFalse(summaries[0].TryGetProperty("EffectiveModel", out _));
                Assert.IsFalse(summaries[0].TryGetProperty("Cost", out _));
            }
        });
    }

    [TestMethod]
    [DataRow("complete", "{\"prompt_tokens\": 11, \"completion_tokens\": 7, \"total_tokens\": 18}")]
    [DataRow("prompt-only", "{\"prompt_tokens\": 11}")]
    [DataRow("missing", null)]
    [TestCategory("Integration")]
    [Timeout(120_000)]
    public async Task MetadataObservation_HeaderSelectedOpenAiUsageReachesExportTruthfully(string name, string? usage) {
        var fixture = $"metadata-usage-{name}-{Guid.NewGuid():N}.json";
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "tools", fixture);
        var backendBody = "{\"id\": \"chatcmpl-fixture\", \"object\": \"chat.completion\", \"model\": \"gpt-4o\", " +
            "\"choices\": [{\"index\": 0, \"finish_reason\": \"stop\", \"message\": {\"role\": \"assistant\", " +
            "\"content\": \"fixture-sentinel-response\"}}]" + (usage is null ? "" : ", \"usage\": " + usage) + "}\n";
        await File.WriteAllTextAsync(fixturePath, backendBody);
        try {
            await RunAdmissionScenarioAsync($"metadata-usage-{name}", new Dictionary<string, string> {
                ["AdmissionMode"] = "off",
                ["TokenomicsEnable"] = "false",
                ["ObserveRequestMetadata"] = "true",
                ["EventModelLabels"] = "gpt-4o",
                ["LogToEvents"] = "backend,proxy,tokenomics,exception",
                ["Path_observe"] = "prefix=/observe;hosts=Host_retry_after;stripprefix=true",
                ["Path_bound"] = "prefix=/unused-bound;hosts=Host_retry_after;callers=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
            }, async (proxyPort, backendUrl, eventLogPath, timeout) => {
                using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}"), Timeout = timeout };
                using var message = new HttpRequestMessage(HttpMethod.Post, "/observe/file-stream/" + fixture) {
                    Content = new StringContent("""{"model":"gpt-4o","messages":[{"content":"private-fixture-sentinel"}]}""",
                        Encoding.UTF8, "application/json")
                };
                // The fixture backend answers with TOKENPROCESSOR: OpenAI and chunked framing.
                message.Headers.Add("X-TokenProcessor", "OpenAI");
                message.Headers.Add("X-Streaming", "true");
                using var response = await client.SendAsync(message);
                var responseText = await response.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, responseText);
                Assert.AreEqual(backendBody.TrimEnd(), responseText.TrimEnd());

                await WaitForCircuitBreakerLogAsync(eventLogPath, "RequestOutcome", timeout);
                var log = await WaitForCircuitBreakerLogAsync(eventLogPath, "\"S7P-ProxyRequest\"", timeout);
                Assert.IsFalse(log.Contains("private-fixture-sentinel"));
                Assert.IsFalse(log.Contains("fixture-sentinel-response"));
                var events = log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
                var summary = events.Single(item => GetProperty(item, "Type") == "S7P-Tokenomics");
                var proxyRequest = events.Single(item => GetProperty(item, "Type") == "S7P-ProxyRequest");
                var complete = name == "complete";
                Assert.AreEqual("POST", GetProperty(summary, "Method"));
                Assert.AreEqual("gpt-4o", GetProperty(summary, "Model"));
                Assert.AreEqual(complete ? "true" : "false", GetProperty(summary, "UsageAvailable"));
                Assert.AreEqual(complete ? "true" : "false", GetProperty(proxyRequest, "Usage.Available"));
                Assert.AreEqual(complete ? "11" : null, GetProperty(summary, "InputTokens"));
                Assert.AreEqual(complete ? "7" : null, GetProperty(summary, "OutputTokens"));
                Assert.AreEqual(complete ? "0" : null, GetProperty(summary, "CachedTokens"));
                Assert.AreEqual(usage is null ? null : "11", GetProperty(proxyRequest, "Usage.Prompt_Tokens"));
                Assert.AreEqual(complete ? "7" : null, GetProperty(proxyRequest, "Usage.Completion_Tokens"));
                Assert.AreEqual(complete ? "18" : null, GetProperty(proxyRequest, "Usage.Total_Tokens"));
            });
        } finally {
            File.Delete(fixturePath);
        }
    }
}
