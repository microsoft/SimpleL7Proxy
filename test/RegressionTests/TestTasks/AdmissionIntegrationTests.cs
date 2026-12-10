using System.Net;
using System.Text;
using System.Text.Json;

namespace SimpleL7Proxy.Test;

public sealed partial class PolicyScenarioIntegrationTests
{
    [TestMethod]
    [RegressionTestCase(
        "admission-refusal",
        "Enforced admission refuses an unverified caller before dispatch",
        "With Admission:Mode enforce and no validated bearer, the proxy must return 403 caller_unverified with admission headers, emit an S7P-Admission deny event, and never call the backend.")]
    [TestCategory("Integration")]
    [TestCategory("Admission")]
    [Timeout(120_000)]
    public async Task Admission_EnforceWithoutVerifiedCaller_RefusesBeforeBackend()
    {
        var timeout = TimeSpan.FromSeconds(45);
        var pythonExecutable = Environment.GetEnvironmentVariable("CIRCUIT_BREAKER_TEST_PYTHON") ?? "python3";
        var proxyAssembly = Path.Combine(AppContext.BaseDirectory, "proxy-runtime", "SimpleL7Proxy.dll");
        var streamServerPath = Path.Combine(AppContext.BaseDirectory, "tools", "stream_server.py");
        Assert.IsTrue(File.Exists(proxyAssembly), $"Proxy assembly not found: {proxyAssembly}");
        Assert.IsTrue(File.Exists(streamServerPath), $"Stream server not found: {streamServerPath}");

        var artifactRoot = Path.Combine(
            Path.GetTempPath(),
            $"simplel7proxy-admission-test-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(artifactRoot);
        TestContext.WriteLine($"Admission test artifacts: {artifactRoot}");

        var ports = GetAvailablePorts(2);
        var backendPort = ports[0];
        var proxyPort = ports[1];
        var backendUrl = $"http://127.0.0.1:{backendPort}";
        var eventLogPath = Path.Combine(artifactRoot, "events.ndjson");
        LoggedProcess? backend = null;
        LoggedProcess? proxy = null;
        try
        {
            backend = LoggedProcess.Start(
                "admission backend",
                CreateStreamServerStartInfo(pythonExecutable, streamServerPath, backendPort),
                Path.Combine(artifactRoot, "backend.stdout.log"),
                Path.Combine(artifactRoot, "backend.stderr.log"));
            await WaitUntilReadyAsync(backend, new Uri($"{backendUrl}/health"), timeout);

            var proxyEnvironment = CreateCircuitBreakerProxyEnvironment();
            proxyEnvironment["LogToEvents"] = "backend,proxy,custom,auth,exception";
            proxyEnvironment["IterationMode"] = "SinglePass";
            proxyEnvironment["AdmissionMode"] = "enforce";
            proxyEnvironment["AdmissionAllowEphemeralLedger"] = "true";
            proxyEnvironment["AdmissionPolicy"] =
                "{\"schema\":1,\"version\":\"it-1\",\"scopes\":[{\"caller\":\"*\",\"model\":\"*\",\"limits\":{\"hourlyTokens\":100000}}]}";
            proxy = LoggedProcess.Start(
                "admission proxy",
                CreateIteratorProxyStartInfo(
                    proxyEnvironment,
                    proxyAssembly,
                    proxyPort,
                    eventLogPath,
                    [backendPort]),
                Path.Combine(artifactRoot, "proxy.stdout.log"),
                Path.Combine(artifactRoot, "proxy.stderr.log"));
            await WaitForActiveBackendsAsync(proxy, eventLogPath, expectedCount: 1, timeout);

            var requestPath = "/admission-refusal-" + Guid.NewGuid().ToString("N");
            using var proxyClient = new HttpClient
            {
                BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}"),
                Timeout = timeout
            };
            using var content = new StringContent("{\"model\":\"gpt-4o\",\"max_tokens\":10}", Encoding.UTF8, "application/json");
            using var response = await proxyClient.PostAsync(requestPath, content);
            var responseText = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, responseText);
            StringAssert.Contains(responseText, "Admission denied: caller_unverified");
            Assert.AreEqual("deny", response.Headers.GetValues("S7P-Admission-Decision").Single());
            Assert.AreEqual("caller_unverified", response.Headers.GetValues("S7P-Admission-Reason").Single());
            Assert.AreEqual("it-1", response.Headers.GetValues("S7P-Admission-Policy-Version").Single());

            var admissionEvent = await WaitForAdmissionEventAsync(eventLogPath, requestPath, timeout);
            Assert.AreEqual("S7P-CustomEvent", GetProperty(admissionEvent, "Type"));
            Assert.AreEqual("deny", GetProperty(admissionEvent, "Decision"));
            Assert.AreEqual("caller_unverified", GetProperty(admissionEvent, "Reason"));
            Assert.AreEqual("it-1", GetProperty(admissionEvent, "PolicyVersion"));

            using var backendClient = new HttpClient
            {
                BaseAddress = new Uri(backendUrl),
                Timeout = TimeSpan.FromSeconds(10)
            };
            using var statsResponse = await backendClient.GetAsync("/stress-stats");
            statsResponse.EnsureSuccessStatusCode();
            using var stats = JsonDocument.Parse(await statsResponse.Content.ReadAsStringAsync());
            Assert.IsFalse(
                stats.RootElement.TryGetProperty(requestPath, out _),
                "The refused request was forwarded to the backend.");
        }
        finally
        {
            if (proxy is not null)
            {
                await proxy.DisposeAsync();
            }
            if (backend is not null)
            {
                await backend.DisposeAsync();
            }

            AttachScenarioArtifacts(artifactRoot);
        }
    }

    private static async Task<JsonElement> WaitForAdmissionEventAsync(string eventLogPath, string requestPath, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(eventLogPath))
            {
                try
                {
                    foreach (var line in File.ReadLines(eventLogPath))
                    {
                        try
                        {
                            using var document = JsonDocument.Parse(line);
                            var root = document.RootElement;
                            if (GetProperty(root, "Event") == "S7P-Admission" &&
                                GetProperty(root, "Route") == requestPath)
                            {
                                return root.Clone();
                            }
                        }
                        catch (JsonException)
                        {
                            // Ignore a line that is still being written.
                        }
                    }
                }
                catch (IOException)
                {
                    // The file logger may be flushing; retry on the next poll.
                }
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Timed out waiting for the S7P-Admission event for {requestPath} in {eventLogPath}.");
    }
}
