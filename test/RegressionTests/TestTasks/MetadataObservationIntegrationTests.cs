using System.Net;
using System.Text;
using System.Text.Json;

namespace SimpleL7Proxy.Test;

public sealed partial class PolicyScenarioIntegrationTests {
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [TestCategory("Integration")]
    [Timeout(120_000)]
    public async Task MetadataObservation_LocalRequestPreservesResponseAndDoesNotActivatePolicy(bool enabled) {
        await RunAdmissionScenarioAsync("metadata-" + enabled, new Dictionary<string, string> {
            ["AdmissionMode"] = "off",
            ["TokenomicsEnable"] = "false",
            ["ObserveRequestMetadata"] = enabled.ToString(),
            ["EventModelLabels"] = "gpt-4o",
            ["LogToEvents"] = "backend,proxy,tokenomics,exception",
            ["Path_observe"] = "prefix=/observe;hosts=Host_retry_after;stripprefix=true",
            ["Path_bound"] = "prefix=/unused-bound;hosts=Host_retry_after;callers=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"
        }, async (proxyPort, backendUrl, eventLogPath, timeout) => {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}"), Timeout = timeout };
            using var message = new HttpRequestMessage(HttpMethod.Post, "/observe/echo/resource") {
                Content = new StringContent("""{"model":"gpt-4o","messages":[{"content":"private-fixture-sentinel"}]}""",
                    Encoding.UTF8, "application/json")
            };
            using var response = await client.SendAsync(message);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.AreEqual("Hello, world!", await response.Content.ReadAsStringAsync());
            Assert.IsFalse(response.Headers.Contains("x-LLMModel"));
            Assert.IsFalse(response.Headers.Contains("S7P-Admission-Decision"));
            var log = await WaitForCircuitBreakerLogAsync(eventLogPath, enabled ? "S7P-Tokenomics" : "S7P-ProxyRequest", timeout);
            Assert.IsFalse(log.Contains("private-fixture-sentinel"));
            var events = log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
            var summaries = events.Where(item => GetProperty(item, "Type") == "S7P-Tokenomics").ToArray();
            Assert.AreEqual(enabled ? 1 : 0, summaries.Length);
            if (enabled) {
                Assert.AreEqual("RequestOutcome", GetProperty(summaries[0], "RecordKind"));
                Assert.AreEqual("gpt-4o", GetProperty(summaries[0], "Model"));
                Assert.AreEqual("false", GetProperty(summaries[0], "UsageAvailable"));
                Assert.AreEqual("Path_observe", GetProperty(summaries[0], "MatchedRoute"));
                Assert.IsFalse(summaries[0].TryGetProperty("InputTokens", out _));
                Assert.IsFalse(summaries[0].TryGetProperty("EffectiveModel", out _));
                Assert.IsFalse(summaries[0].TryGetProperty("Cost", out _));
            }
        });
    }
}
