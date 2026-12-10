using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SimpleL7Proxy.Test;

public sealed partial class PolicyScenarioIntegrationTests
{
    private const string AdmissionTestPolicy =
        "{\"schema\":1,\"version\":\"it-1\",\"scopes\":[{\"caller\":\"*\",\"model\":\"*\",\"limits\":{\"hourlyTokens\":100000}}]}";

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
        await RunAdmissionScenarioAsync(
            "refusal",
            new Dictionary<string, string>(),
            async (proxyPort, backendUrl, eventLogPath, timeout) =>
            {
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

                var mid = ExportedId(response.Headers.GetValues("S7P-ID").Single());
                var admissionEvent = await WaitForAdmissionEventAsync(eventLogPath, mid, timeout);
                Assert.AreEqual("S7P-CustomEvent", GetProperty(admissionEvent, "Type"));
                Assert.AreEqual("deny", GetProperty(admissionEvent, "Decision"));
                Assert.AreEqual("caller_unverified", GetProperty(admissionEvent, "Reason"));
                Assert.AreEqual("it-1", GetProperty(admissionEvent, "PolicyVersion"));
                Assert.IsFalse(admissionEvent.TryGetProperty("Route", out _));
                Assert.IsFalse(admissionEvent.TryGetProperty("ValidatedCallerAppId", out _));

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
            });
    }

    [TestMethod]
    [RegressionTestCase(
        "admission-refusal",
        "A slow request upload does not block other requests",
        "Admission reads request bodies off the accept loop, so a client that stalls its upload delays only its own request.")]
    [TestCategory("Integration")]
    [TestCategory("Admission")]
    [Timeout(120_000)]
    public async Task Admission_SlowUpload_DoesNotBlockOtherRequests()
    {
        const int bodyReadTimeoutMs = 4_000;
        await RunAdmissionScenarioAsync(
            "slow-upload",
            new Dictionary<string, string> { ["AdmissionBodyReadTimeoutMs"] = bodyReadTimeoutMs.ToString() },
            async (proxyPort, _, _, timeout) =>
            {
                using var slowClient = new TcpClient();
                await slowClient.ConnectAsync(IPAddress.Loopback, proxyPort);
                await using var slowStream = slowClient.GetStream();
                var slowStarted = Stopwatch.StartNew();
                await slowStream.WriteAsync(Encoding.ASCII.GetBytes(
                    "POST /admission-slow-upload HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{proxyPort}\r\n" +
                    "Content-Type: application/json\r\n" +
                    "Content-Length: 100\r\n" +
                    "Connection: close\r\n\r\n" +
                    "{\"model\":"));
                await slowStream.FlushAsync();
                await Task.Delay(500);

                using var proxyClient = new HttpClient
                {
                    BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}"),
                    Timeout = timeout
                };
                var fastStarted = Stopwatch.StartNew();
                using var content = new StringContent("{\"model\":\"gpt-4o\",\"max_tokens\":10}", Encoding.UTF8, "application/json");
                using var response = await proxyClient.PostAsync("/admission-fast", content);
                fastStarted.Stop();

                Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.AreEqual("caller_unverified", response.Headers.GetValues("S7P-Admission-Reason").Single());
                Assert.IsTrue(
                    fastStarted.Elapsed < TimeSpan.FromMilliseconds(bodyReadTimeoutMs / 2),
                    $"The second request waited {fastStarted.ElapsedMilliseconds} ms behind the stalled upload.");

                using var readCancellation = new CancellationTokenSource(timeout);
                using var slowResponse = new MemoryStream();
                await slowStream.CopyToAsync(slowResponse, readCancellation.Token);
                slowStarted.Stop();
                var slowText = Encoding.ASCII.GetString(slowResponse.ToArray());

                StringAssert.StartsWith(slowText, "HTTP/1.1 408");
                StringAssert.Contains(slowText, "body_read_timeout");
                Assert.IsTrue(
                    slowStarted.Elapsed >= TimeSpan.FromMilliseconds(bodyReadTimeoutMs - 1_000),
                    $"The stalled request completed after {slowStarted.ElapsedMilliseconds} ms, before its body read timed out.");
            });
    }

    [DataTestMethod]
    [DataRow("off")]
    [DataRow("enforce")]
    [RegressionTestCase(
        "admission-refusal",
        "Untrusted request input cannot satisfy route caller binding",
        "Through the real listener, a missing or wrong key, a valid key, a forged principal header and an unsigned bearer must all return 401 before admission and never reach the caller-bound backend.")]
    [TestCategory("Integration")]
    [TestCategory("Admission")]
    [Timeout(120_000)]
    public async Task CallerBoundRoute_UntrustedInputNeverReachesBackend(string admissionMode)
    {
        const string boundCaller = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        const string validKey = "loopback-test-key";
        static string Segment(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var unsignedBearer = "Bearer " + Segment("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." +
            Segment($"{{\"appid\":\"{boundCaller}\",\"azp\":\"{boundCaller}\"}}") + ".";

        await RunAdmissionScenarioAsync(
            "caller-binding-" + admissionMode,
            new Dictionary<string, string>
            {
                ["AdmissionMode"] = admissionMode,
                ["ValidateAuthConfig"] = "enabled=true;mode=key;header=S7P-KEY",
                ["ValidateAuthKey1"] = validKey,
                ["RequireRouteCallerBinding"] = "true",
                ["Host_retry_after"] =
                    "host=http://127.0.0.1:{BACKEND_A_PORT}; path=/; processor=DefaultStream; " +
                    $"probe=/health; enabled=true; callers={boundCaller}"
            },
            async (proxyPort, backendUrl, eventLogPath, timeout) =>
            {
                using var proxyClient = new HttpClient
                {
                    BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}"),
                    Timeout = timeout
                };
                var requestPaths = new List<string>();
                foreach (var (name, key) in new (string, string?)[]
                {
                    ("missing-key", null),
                    ("wrong-key", "wrong-key"),
                    ("valid-key", validKey),
                    ("unsigned-bearer", unsignedBearer)
                })
                {
                    var requestPath = $"/caller-binding-{name}-{Guid.NewGuid():N}";
                    requestPaths.Add(requestPath);
                    using var request = new HttpRequestMessage(HttpMethod.Post, requestPath)
                    {
                        Content = new StringContent("{\"model\":\"gpt-4o\",\"max_tokens\":10}", Encoding.UTF8, "application/json")
                    };
                    request.Headers.TryAddWithoutValidation("X-MS-CLIENT-PRINCIPAL-ID", boundCaller);
                    if (key is not null)
                    {
                        request.Headers.TryAddWithoutValidation("S7P-KEY", key);
                    }

                    using var response = await proxyClient.SendAsync(request);
                    var responseText = await response.Content.ReadAsStringAsync();
                    Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, $"{name}: {responseText}");
                    StringAssert.Contains(responseText, "A validated bearer token is required.", name);
                    Assert.IsFalse(response.Headers.Contains("S7P-Admission-Decision"), $"{name} reached admission.");
                }

                using var backendClient = new HttpClient
                {
                    BaseAddress = new Uri(backendUrl),
                    Timeout = TimeSpan.FromSeconds(10)
                };
                using var statsResponse = await backendClient.GetAsync("/stress-stats");
                statsResponse.EnsureSuccessStatusCode();
                using var stats = JsonDocument.Parse(await statsResponse.Content.ReadAsStringAsync());
                foreach (var requestPath in requestPaths)
                {
                    Assert.IsFalse(
                        stats.RootElement.TryGetProperty(requestPath, out _),
                        $"{requestPath} was forwarded to the caller-bound backend.");
                }
            });
    }

    private async Task RunAdmissionScenarioAsync(
        string name,
        IReadOnlyDictionary<string, string> environment,
        Func<int, string, string, TimeSpan, Task> scenario)
    {
        var timeout = TimeSpan.FromSeconds(45);
        var pythonExecutable = Environment.GetEnvironmentVariable("CIRCUIT_BREAKER_TEST_PYTHON") ?? "python3";
        var proxyAssembly = Path.Combine(AppContext.BaseDirectory, "proxy-runtime", "SimpleL7Proxy.dll");
        var streamServerPath = Path.Combine(AppContext.BaseDirectory, "tools", "stream_server.py");
        Assert.IsTrue(File.Exists(proxyAssembly), $"Proxy assembly not found: {proxyAssembly}");
        Assert.IsTrue(File.Exists(streamServerPath), $"Stream server not found: {streamServerPath}");

        var artifactRoot = Path.Combine(
            Path.GetTempPath(),
            $"simplel7proxy-admission-{name}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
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
            proxyEnvironment["AdmissionPolicy"] = AdmissionTestPolicy;
            foreach (var (key, value) in environment)
            {
                proxyEnvironment[key] = value;
            }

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

            await scenario(proxyPort, backendUrl, eventLogPath, timeout);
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

    private static async Task<JsonElement> WaitForAdmissionEventAsync(string eventLogPath, string mid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(eventLogPath))
            {
                try
                {
                    foreach (var line in ReadSharedLines(eventLogPath))
                    {
                        try
                        {
                            using var document = JsonDocument.Parse(line);
                            var root = document.RootElement;
                            if (GetProperty(root, "Event") == "S7P-Admission" &&
                                GetProperty(root, "MID") == mid)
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

        throw new TimeoutException($"Timed out waiting for the S7P-Admission event for {mid} in {eventLogPath}.");
    }
}
