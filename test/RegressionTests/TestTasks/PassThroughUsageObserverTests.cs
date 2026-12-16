using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Diagnostics;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Proxy;
using SimpleL7Proxy.StreamProcessor;
using SharedParser.Tokenomics.LLM.Usage;

namespace SimpleL7Proxy.Test;

[TestClass]
public sealed class PassThroughUsageObserverTests
{
    public TestContext TestContext { get; set; } = null!;

    private const string ResponsesJson = """
        {"id":"resp_fixture","object":"response","instructions":"private \"quoted\" sentinel \u00e9 \\ end",
         "output":[{"type":"message","content":[{"type":"output_text","text":"private-response-sentinel"}]}],
         "usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":3,"cache_write_tokens":2},
                  "output_tokens":4,"output_tokens_details":{"reasoning_tokens":1},"total_tokens":15}}
        """;

    private const string AnthropicJson = """
        {"id":"msg_fixture","type":"message","role":"assistant","content":[{"type":"text","text":"private-response-sentinel"}],
         "stop_reason":"end_turn","usage":{"input_tokens":25,"cache_creation_input_tokens":5,"cache_read_input_tokens":10,"output_tokens":15}}
        """;

    private static readonly string ChatEvents = """
        data: {"id":"chatcmpl-fixture","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"content":"private-response-sentinel"}}],"usage":null}

        data: {"id":"chatcmpl-fixture","object":"chat.completion.chunk","choices":[],"usage":{"prompt_tokens":58,"completion_tokens":1000,"total_tokens":1058,"prompt_tokens_details":{"cached_tokens":4}}}

        data: [DONE]


        """.ReplaceLineEndings("\n");

    private static readonly string AnthropicStart = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_fixture","type":"message","role":"assistant","content":[],"usage":{"input_tokens":25,"cache_creation_input_tokens":5,"cache_read_input_tokens":10,"output_tokens":1}}}

        event: ping
        data: {"type": "ping"}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"private-response-sentinel"}}


        """.ReplaceLineEndings("\n");

    private static readonly string AnthropicEnd = """
        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},
        data: "usage":{"output_tokens":15}}

        event: message_stop
        data: {"type":"message_stop"}


        """.ReplaceLineEndings("\n");

    private static readonly string ResponsesStart = """
        event: response.created
        data: {"type":"response.created","sequence_number":0,"response":{"id":"resp_fixture","status":"in_progress","usage":null}}

        event: response.output_text.delta
        data: {"type":"response.output_text.delta","sequence_number":1,"delta":"private-response-sentinel"}


        """.ReplaceLineEndings("\n");

    private static readonly string ResponsesEnd = """
        event: response.completed
        data: {"type":"response.completed","sequence_number":2,"response":{"id":"resp_fixture","status":"completed","usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":3},"output_tokens":4,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":15}}}


        """.ReplaceLineEndings("\n");

    [TestMethod]
    [TestCategory("Benchmark")]
    [DoNotParallelize]
    public void Observe_ReportsPerChunkCpuOverhead()
    {
        const int payloadSize = 4 * 1024 * 1024;
        var json = "{\"content\":\"" + new string('a', payloadSize) +
            "\",\"usage\":{\"input_tokens\":11,\"output_tokens\":4}}";
        var sse = string.Concat(Enumerable.Repeat(
            "data: {\"choices\":[{\"delta\":{\"content\":\"" + new string('a', 1000) + "\"}}]}\n\n", payloadSize / 1000)) +
            "data: {\"usage\":{\"input_tokens\":11,\"output_tokens\":4}}\n\ndata: [DONE]\n\n";
        foreach (var (body, mediaType) in new[] { (json, "application/json"), (sse, "text/event-stream") })
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            foreach (var chunkSize in new[] { 1024, 4096, 16384 })
            {
                var elapsed = new List<double>();
                for (var sample = 0; sample < 6; sample++)
                {
                    using var content = Content("", mediaType);
                    var observer = PassThroughUsageObserver.Create(content.Headers)!;
                    using var stream = observer.Wrap(Stream.Null);
                    var chunks = 0;
                    var started = Stopwatch.GetTimestamp();
                    for (var offset = 0; offset < bytes.Length; offset += chunkSize)
                    {
                        stream.Write(bytes.AsSpan(offset, Math.Min(chunkSize, bytes.Length - offset)));
                        chunks++;
                    }
                    var duration = Stopwatch.GetElapsedTime(started).TotalMicroseconds / chunks;
                    observer.Complete();
                    Assert.IsTrue(observer.GetUsage(null).UsageAvailable);
                    if (sample > 0) elapsed.Add(duration);
                }
                elapsed.Sort();
                TestContext.WriteLine($"{mediaType} {chunkSize} bytes: {elapsed[elapsed.Count / 2]:F3} us/chunk");
            }
        }
    }

    [TestMethod]
    public async Task Json_ObservesUsageAtEveryChunkBoundaryWithoutChangingBytes()
    {
        var expected = Encoding.UTF8.GetBytes(ResponsesJson);
        foreach (var chunkSize in new[] { 1, 2, 3, 5, 7, 16, 64, expected.Length })
        {
            var (output, usage) = await CopyAsync(ResponsesJson, "application/json", chunkSize);
            CollectionAssert.AreEqual(expected, output, $"chunk size {chunkSize}");
            AssertUsage(usage, input: 11, output: 4, cached: 3, $"chunk size {chunkSize}");
            Assert.AreEqual(15, usage.TotalTokens);
        }

        using var content = Content(ResponsesJson, "application/json; charset=utf-8");
        var observer = PassThroughUsageObserver.Create(content.Headers)!;
        using var destination = new MemoryStream();
        await new DefaultStreamProcessor().CopyToAsync(content, observer.Wrap(destination), debug: false);
        observer.Complete();
        CollectionAssert.AreEqual(expected, destination.ToArray());
        AssertUsage(observer.GetUsage(null), input: 11, output: 4, cached: 3, "default processor copy");
    }

    [TestMethod]
    [DataRow("""{"id":"x","output":[]}""", DisplayName = "no usage")]
    [DataRow("""{"usage":{"input_tokens":11}}""", DisplayName = "input only")]
    [DataRow("""{"usage":{"output_tokens":4}}""", DisplayName = "output only")]
    [DataRow("""{"usage":{"input_tokens":11,"output_tokens":null}}""", DisplayName = "null output")]
    [DataRow("""{"usage":{"input_tokens":11,"output_tokens":4}""", DisplayName = "truncated object")]
    [DataRow("""[{"usage":{"input_tokens":11,"output_tokens":4}}""", DisplayName = "truncated array")]
    [DataRow("""{"usage":{"input_tokens":11,"output_tokens":4}} trailing""", DisplayName = "trailing text")]
    [DataRow("""{"usage":{"input_tokens":11.5,"output_tokens":4}}""", DisplayName = "fractional count")]
    [DataRow("""{"usage":{"input_tokens":-1,"output_tokens":4}}""", DisplayName = "negative count")]
    [DataRow("""{"usage":{"input_tokens":11,"output_tokens":99999999999}}""", DisplayName = "count overflow")]
    [DataRow("""{"usage":{"input_tokens":"11 tokens","output_tokens":4}}""", DisplayName = "non-numeric count")]
    [DataRow("""{"usage":{"input_tokens":11,"output_tokens":4},}""", DisplayName = "malformed json")]
    [DataRow("usage: input_tokens=11 output_tokens=4", DisplayName = "not json")]
    public async Task Json_MissingPartialOrInvalidUsageStaysUnknown(string body)
    {
        var (output, usage) = await CopyAsync(body, "application/json", 3);
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(body), output);
        Assert.IsFalse(usage.UsageAvailable);
        Assert.AreEqual(0, usage.InputTokens + usage.OutputTokens + usage.CachedTokens);
    }

    [TestMethod]
    public async Task Json_MeasuredZeroIsReportedAsZero()
    {
        var (_, usage) = await CopyAsync("""{"usage":{"prompt_tokens":7,"completion_tokens":0,"total_tokens":7}}""", "application/json", 4);
        AssertUsage(usage, input: 7, output: 0, cached: 0, "zero output");

        (_, usage) = await CopyAsync("""{"usage":{"prompt_tokens":0,"completion_tokens":0}}""", "application/json", 4);
        AssertUsage(usage, input: 0, output: 0, cached: 0, "zero usage");
    }

    [TestMethod]
    public async Task Usage_IsUnknownUntilTheCopyCompletes()
    {
        var (_, usage) = await CopyAsync(ResponsesJson, "application/json", 16, complete: false);
        Assert.IsFalse(usage.UsageAvailable);

        (_, usage) = await CopyAsync(ChatEvents, "text/event-stream", 16, complete: false);
        Assert.IsFalse(usage.UsageAvailable);
    }

    [TestMethod]
    public void Create_ObservesOnlyUnencodedJsonAndEventStreamContent()
    {
        Assert.IsNull(PassThroughUsageObserver.Create(null));
        foreach (var mediaType in new[] { "text/plain", "application/octet-stream", "text/html", "application/xml" })
        {
            using var content = Content(ResponsesJson, mediaType);
            Assert.IsNull(PassThroughUsageObserver.Create(content.Headers), mediaType);
        }

        using (var untyped = new ByteArrayContent(Encoding.UTF8.GetBytes(ResponsesJson)))
        {
            Assert.IsNull(PassThroughUsageObserver.Create(untyped.Headers));
        }

        using (var encoded = Content(ResponsesJson, "application/json"))
        {
            encoded.Headers.ContentEncoding.Add("gzip");
            Assert.IsNull(PassThroughUsageObserver.Create(encoded.Headers));
        }

        using var json = Content(ResponsesJson, "application/json");
        using var vendorJson = Content(ResponsesJson, "application/vnd.fixture+json");
        using var events = Content(ChatEvents, "text/event-stream");
        Assert.IsFalse(PassThroughUsageObserver.Create(json.Headers)!.IsServerSentEvents);
        Assert.IsFalse(PassThroughUsageObserver.Create(vendorJson.Headers)!.IsServerSentEvents);
        Assert.IsTrue(PassThroughUsageObserver.Create(events.Headers)!.IsServerSentEvents);
    }

    [TestMethod]
    public async Task Wrapper_ForwardsEveryWriteAndFlushUnchangedAndObservesOnlyWrittenBytes()
    {
        using var content = Content(ResponsesJson, "application/json");
        var observer = PassThroughUsageObserver.Create(content.Headers)!;
        var bytes = Encoding.UTF8.GetBytes(ResponsesJson);
        using var destination = new RecordingStream();
        var wrapper = observer.Wrap(destination);

        await wrapper.WriteAsync(bytes.AsMemory(0, 10));
        await wrapper.WriteAsync(bytes, 10, 20);
        wrapper.Write(bytes, 30, 5);
        wrapper.Write(bytes.AsSpan(35, 1));
        wrapper.WriteByte(bytes[36]);
        await wrapper.FlushAsync();
        wrapper.Flush();
        await wrapper.WriteAsync(bytes.AsMemory(37));
        await wrapper.DisposeAsync();

        CollectionAssert.AreEqual(new[] { 10, 20, 5, 1, 1, bytes.Length - 37 }, destination.WriteLengths);
        Assert.AreEqual(2, destination.FlushCount);
        Assert.IsTrue(destination.CanWrite, "Disposing the wrapper must not dispose the destination.");
        CollectionAssert.AreEqual(bytes, destination.ToArray());
        observer.Complete();
        AssertUsage(observer.GetUsage(null), input: 11, output: 4, cached: 3, "mixed write paths");

        using var failingContent = Content(ResponsesJson, "application/json");
        var failingObserver = PassThroughUsageObserver.Create(failingContent.Headers)!;
        using var failing = new RecordingStream { FailOnWrite = 2 };
        var failingWrapper = failingObserver.Wrap(failing);
        await failingWrapper.WriteAsync(bytes.AsMemory(0, bytes.Length - 1));
        var thrown = await Assert.ThrowsExceptionAsync<IOException>(() => failingWrapper.WriteAsync(bytes.AsMemory(bytes.Length - 1)).AsTask());
        Assert.AreSame(failing.Failure, thrown);
        failingObserver.Complete();
        Assert.IsFalse(failingObserver.GetUsage(null).UsageAvailable, "Bytes that were not written must not be observed.");
    }

    [TestMethod]
    public async Task LargeBodies_AreCopiedIdenticallyWithBoundedObserverAllocation()
    {
        var text = new StringBuilder(4 * 1024 * 1024);
        while (text.Length < 4 * 1024 * 1024)
        {
            text.Append("private-sentinel \\\"escaped\\\" \\u00e9 ");
        }
        var json = $$$"""{"instructions":"{{{text}}}","output":[{"content":[{"text":"{{{text}}}"}]}],"usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":3},"output_tokens":4}}""";
        var events = $$$$"""
            event: response.output_text.done
            data: {"type":"response.output_text.done","text":"{{{{text}}}}"}

            event: response.completed
            data: {"type":"response.completed","response":{"instructions":"{{{{text}}}}","usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":3},"output_tokens":4}}}


            """;

        foreach (var (body, mediaType) in new[] { (json, "application/json"), (events, "text/event-stream") })
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            Assert.IsTrue(bytes.Length > 8 * 1024 * 1024);
            var (output, usage) = await CopyAsync(body, mediaType, 16 * 1024);
            Assert.IsTrue(bytes.AsSpan().SequenceEqual(output), mediaType);
            AssertUsage(usage, input: 11, output: 4, cached: 3, mediaType);

            using var content = Content(body, mediaType);
            var warmup = PassThroughUsageObserver.Create(content.Headers)!;
            warmup.Observe(bytes);
            warmup.Complete();
            var observer = PassThroughUsageObserver.Create(content.Headers)!;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var offset = 0; offset < bytes.Length; offset += 16 * 1024)
            {
                observer.Observe(bytes.AsSpan(offset, Math.Min(16 * 1024, bytes.Length - offset)));
            }
            observer.Complete();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.IsTrue(allocated < 32 * 1024, $"{mediaType}: observing {bytes.Length} bytes allocated {allocated} bytes");
            AssertUsage(observer.GetUsage(null), input: 11, output: 4, cached: 3, mediaType);
        }
    }

    [TestMethod]
    public async Task Sse_OpenAiChatUsageCountsOnlyAfterDone()
    {
        foreach (var chunkSize in new[] { 1, 3, 4096 })
        {
            var (output, usage) = await CopyAsync(ChatEvents, "text/event-stream", chunkSize);
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(ChatEvents), output);
            AssertUsage(usage, input: 58, output: 1000, cached: 4, $"chunk size {chunkSize}");
        }

        var withoutDone = ChatEvents[..ChatEvents.IndexOf("data: [DONE]", StringComparison.Ordinal)];
        Assert.IsFalse((await CopyAsync(withoutDone, "text/event-stream", 7)).Usage.UsageAvailable, "usage chunk without [DONE]");

        var withoutUsage = string.Join("\n\n", ChatEvents.Split("\n\n").Where(item => !item.Contains("prompt_tokens", StringComparison.Ordinal)));
        Assert.IsFalse((await CopyAsync(withoutUsage, "text/event-stream", 7)).Usage.UsageAvailable, "no usage chunk");
    }

    [TestMethod]
    public async Task Sse_AnthropicUsesFinalMessageDeltaAndIgnoresProvisionalOutput()
    {
        var events = AnthropicStart + AnthropicEnd;
        foreach (var (body, chunkSize) in new[] { (events, 1), (events, 9), (events.Replace("\n", "\r\n", StringComparison.Ordinal), 5) })
        {
            var (output, usage) = await CopyAsync(body, "text/event-stream", chunkSize, model: "claude-sonnet-4-5");
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(body), output);
            // Anthropic input includes cache reads and writes: 25 + 10 + 5.
            AssertUsage(usage, input: 40, output: 15, cached: 10, $"chunk size {chunkSize}");
        }

        var truncated = await CopyAsync(AnthropicStart, "text/event-stream", 11, model: "claude-sonnet-4-5");
        Assert.IsFalse(truncated.Usage.UsageAvailable, "message_start output is provisional");
    }

    [TestMethod]
    [DataRow((string?)null, DisplayName = "no model label")]
    [DataRow("", DisplayName = "empty model label")]
    [DataRow("deployment-alias", DisplayName = "unmapped deployment alias")]
    [DataRow("us.anthropic.claude-sonnet-4-5-v1:0", DisplayName = "hosted Claude label")]
    [DataRow("gpt-4o", DisplayName = "mismatched model label")]
    public async Task Anthropic_UsesAnthropicRulesWhateverTheModelLabel(string? model)
    {
        var (_, usage) = await CopyAsync(AnthropicStart + AnthropicEnd, "text/event-stream", 7, model);
        AssertUsage(usage, input: 40, output: 15, cached: 10, "event stream");

        (_, usage) = await CopyAsync(AnthropicJson, "application/json", 7, model);
        AssertUsage(usage, input: 40, output: 15, cached: 10, "json");
    }

    [TestMethod]
    [DataRow("""{"usage":{"input_tokens":25,"cache_read_input_tokens":10,"output_tokens":15}}""", (string?)null,
        DisplayName = "Anthropic cache counter without an Anthropic body")]
    [DataRow("""{"object":"response","usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":3},"output_tokens":4}}""",
        "claude-sonnet-4-5", DisplayName = "OpenAI cache counter under Anthropic rules")]
    public async Task CacheCountersTheSelectedRulesIgnore_LeaveUsageUnknown(string body, string? model)
    {
        var (_, usage) = await CopyAsync(body, "application/json", 5, model);
        Assert.IsFalse(usage.UsageAvailable);
        Assert.AreEqual(0, usage.InputTokens + usage.OutputTokens + usage.CachedTokens);
    }

    [TestMethod]
    public async Task Sse_ResponsesUsageComesOnlyFromTerminalEvents()
    {
        var (output, usage) = await CopyAsync(ResponsesStart + ResponsesEnd, "text/event-stream", 13);
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(ResponsesStart + ResponsesEnd), output);
        AssertUsage(usage, input: 11, output: 4, cached: 3, "completed");

        Assert.IsFalse((await CopyAsync(ResponsesStart, "text/event-stream", 13)).Usage.UsageAvailable, "stream ended before a terminal event");

        var failedWithoutUsage = ResponsesStart + ResponsesEnd
            .Replace("response.completed", "response.failed", StringComparison.Ordinal)
            .Replace("""{"input_tokens":11,"input_tokens_details":{"cached_tokens":3},"output_tokens":4,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":15}""", "null", StringComparison.Ordinal);
        Assert.IsFalse((await CopyAsync(failedWithoutUsage, "text/event-stream", 13)).Usage.UsageAvailable, "terminal event without usage");
    }

    [TestMethod]
    public async Task Sse_MalformedDataEventLeavesUsageUnknown()
    {
        var events = "data: {\"choices\":[}\n\n" + ChatEvents;
        var (output, usage) = await CopyAsync(events, "text/event-stream", 6);
        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(events), output);
        Assert.IsFalse(usage.UsageAvailable);
    }

    [TestMethod]
    public void CreateUsageObserver_RequiresOptInObserveOnlyModeDefaultProcessorAndSuccess()
    {
        Assert.IsFalse(new ProxyConfig().ObservePassThroughUsage);
        Assert.IsTrue(ConfigParser.ApplyEnv(new() { ["ObservePassThroughUsage"] = "true" }, new ProxyConfig()).ObservePassThroughUsage);

        var enabled = new ProxyConfig { TokenomicsEnable = false, ObserveRequestMetadata = true, ObservePassThroughUsage = true };
        var request = new RequestData();
        const string Default = StreamProcessorFactory.DEFAULT_PROCESSOR;
        using (var json = Response(HttpStatusCode.OK, "application/json"))
        using (var created = Response(HttpStatusCode.Created, "application/json"))
        using (var events = Response(HttpStatusCode.OK, "text/event-stream"))
        {
            Assert.IsFalse(ProxyWorker.CreateUsageObserver(enabled, request, json, Default, Default)!.IsServerSentEvents);
            Assert.IsNotNull(ProxyWorker.CreateUsageObserver(enabled, request, created, Default, Default));
            Assert.IsTrue(ProxyWorker.CreateUsageObserver(enabled, request, events, Default, Default)!.IsServerSentEvents);

            foreach (var options in new[] {
                new ProxyConfig { TokenomicsEnable = false, ObserveRequestMetadata = true },
                new ProxyConfig { TokenomicsEnable = true, ObserveRequestMetadata = true, ObservePassThroughUsage = true },
                new ProxyConfig { TokenomicsEnable = false, ObserveRequestMetadata = false, ObservePassThroughUsage = true }
            })
            {
                Assert.IsNull(ProxyWorker.CreateUsageObserver(options, request, json, Default, Default));
            }

            foreach (var (requested, resolved) in new[] {
                ("OpenAI", "OpenAI"), ("Tokenomics", "Tokenomics"), ("AllUsage", "AllUsage"),
                (StreamProcessorFactory.MAP_STREAM_PROCESSOR, "ModelMapping"), ("UnknownProcessor", Default)
            })
            {
                Assert.IsNull(ProxyWorker.CreateUsageObserver(enabled, request, json, requested, resolved), requested);
            }

            Assert.IsNull(ProxyWorker.CreateUsageObserver(enabled, new RequestData { IsBackgroundCheck = true }, json, Default, Default));
        }

        foreach (var status in new[] { HttpStatusCode.Found, HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError })
        {
            using var response = Response(status, "application/json");
            Assert.IsNull(ProxyWorker.CreateUsageObserver(enabled, request, response, Default, Default), status.ToString());
        }

        using var text = Response(HttpStatusCode.OK, "text/plain");
        using var empty = new HttpResponseMessage(HttpStatusCode.OK);
        Assert.IsNull(ProxyWorker.CreateUsageObserver(enabled, request, text, Default, Default));
        Assert.IsNull(ProxyWorker.CreateUsageObserver(enabled, request, empty, Default, Default));
    }

    [TestMethod]
    public void ResponseModel_RequiresProofOfAbsenceAndAnExactMap() {
        var options = ConfigParser.ApplyEnv(new() {
            ["TokenomicsEnable"] = "false", ["ObserveRequestMetadata"] = "true", ["ObservePassThroughUsage"] = "true",
            ["ObservePassThroughModel"] = "true", ["EventModelLabels"] = "canonical,second",
            ["EventResponseModelMap"] = "wire=canonical,canonical=canonical,second=second"
        }, new ProxyConfig());
        var policy = new EventExportPolicy(options);
        using var request = new RequestData();
        using var response = Response(HttpStatusCode.OK, "application/json");
        const string processor = StreamProcessorFactory.DEFAULT_PROCESSOR;
        string? Export(string body, string spelling) {
            request.ObserveMetadata(options, Encoding.UTF8.GetBytes(body));
            var observer = ProxyWorker.CreateUsageObserver(options, request, response, processor, processor)!;
            observer.Observe(Encoding.UTF8.GetBytes($$$"""{"model":"{{{spelling}}}","usage":{"input_tokens":2,"output_tokens":1}}"""));
            observer.Complete();
            Assert.IsTrue(observer.GetUsage(null).UsageAvailable);
            var source = request.EventData;
            source.Type = EventType.ProxyRequest;
            source.Status = HttpStatusCode.OK;
            source["ResponseModel"] = "second";
            source.ExportResponseModel = observer.ResponseModel;
            return policy.Project(source).GetValueOrDefault("ResponseModel");
        }
        Assert.AreEqual("canonical", Export("""{"input":[{"model":"nested"}]}""", "wire"), "one lookup only");
        Assert.AreEqual("second", Export("{}", "second"), "explicit self mapping");
        Assert.IsNull(Export("{}", "Wire"));
        Assert.IsNull(Export("{}", "not-listed"));
        foreach (var body in new[] { "", "null", "[]", "42", "{", "{} []", "{\"input\":[", """{"model":null}""",
            """{"model":1}""", """{"model":{}}""", """{"model":[]}""", """{"model":""}""", """{"model":"unknown"}""",
            """{"model":"canonical"}""", """{"model":"a","model":""}""", """{"mo\u0064el":false}""",
            """{"Model":"ambiguous"}""", """{"input":1,"input":2}""", """{"input":"\ud800"}""" }) {
            Assert.IsNull(Export(body, "wire"), body);
        }
        Assert.AreEqual("canonical", Export("{}", "wire"));
        var data = request.EventData;
        data["Model"] = "not-listed";
        Assert.IsFalse(policy.Project(data).ContainsKey("ResponseModel"));
        data.TryRemove("Model", out _);
        data.Type = EventType.BackendRequest;
        Assert.IsFalse(policy.Project(data).ContainsKey("ResponseModel"));
        data.Type = EventType.Tokenomics;
        data["RecordKind"] = "PolicyDecision";
        Assert.IsFalse(policy.Project(data).ContainsKey("ResponseModel"));
        data["RecordKind"] = "RequestOutcome";
        Assert.AreEqual("canonical", policy.Project(data)["ResponseModel"]);
        data.Exception = new IOException("copy failed");
        Assert.IsFalse(policy.Project(data).ContainsKey("ResponseModel"));
        data.Exception = null;
        options.EventResponseModelMap = "wire=canonical";
        data.ExportResponseModel = "canonical";
        Assert.IsFalse(new EventExportPolicy(options).Project(data).ContainsKey("ResponseModel"), "no implicit self mapping");
        options.EventResponseModelMap = "";
        Assert.IsNull(Export("{}", "wire"));
    }

    [TestMethod]
    public void ResponseModel_RejectsMalformedOrAmbiguousMapAtStartup() {
        foreach (var map in new[] { "wire", "wire=", "=canonical", "wire=unlisted", "wire=Canonical", "wire=canonical,",
            "wire=canonical,wire=canonical", "wire=canonical,wire=second", "wire==canonical", "wire=canonical,,x=second",
            "*=canonical", "wire:1=canonical", "wire =canonical", "wire= canonical", ".wire=canonical",
            "wire=canonical,canonical=second", " wire=canonical", "wire=canonical ",
            new string('a', 65) + "=canonical" }) {
            var options = ConfigParser.ApplyEnv(new() { ["EventResponseModelMap"] = map, ["EventModelLabels"] = "canonical,second" }, new());
            Assert.ThrowsException<FormatException>(() => new EventExportPolicy(options), map);
        }
    }

    [TestMethod]
    public void ResponseModel_FollowsOnlyFinalEnvelopeAndNeverChangesUsageOrBytes() {
        const string model = "wire-model";
        var chat = ChatEvents.Replace("\"choices\":[]", "\"model\":\"wire-model\",\"choices\":[]");
        var messages = AnthropicStart.Replace("\"message\":{", "\"message\":{\"model\":\"wire-model\",");
        var terminal = ResponsesEnd.Replace("\"response\":{", "\"response\":{\"model\":\"wire-model\",");
        var json = ResponsesJson.Replace("\"object\":", "\"model\":\"wire-model\",\"object\":");
        var longest = new string('m', 64);
        foreach (var (body, sse, expected) in new (string, bool, string?)[] {
            (json, false, model), (json.Replace(model, longest), false, longest),
            (json.Replace(model, longest + "x"), false, null), (json + " broken", false, null),
            ("""{"output":[{"model":"wire-model"}],"tools":[{"model":"wire-model"}]}""", false, null),
            ("""{"response":{"model":"wire-model"}}""", false, null),
            ("""{"model":"wire-model","model":"wire-model"}""", false, null),
            ("""{"model":null,"model":"wire-model"}""", false, null),
            ("""{"model":"wire-model","usage":{"input_tokens":1e}}""", false, null),
            ("""{"model":"wire-model","status":"failed"}""", false, null),
            ("""{"model":"wire-model","type":"error"}""", false, null),
            (chat, true, model), (chat.Replace("data: [DONE]", ""), true, null),
            (messages + AnthropicEnd, true, model), (messages, true, null),
            (messages + ChatEvents, true, null), (terminal + AnthropicEnd, true, null),
            (ResponsesStart + terminal, true, model), (terminal + "data: {", true, null),
            ("data: {\"type\":\"response.function_call_arguments.delta\"}\n\n" + terminal, true, model),
            (terminal + terminal.Replace(model, "different"), true, null),
            (terminal.Replace("\"response\":{", "\"response\":{},\"response\":{"), true, null),
            (terminal.Replace("\"type\":", "\"type\":\"response.failed\",\"type\":"), true, null),
            (terminal.Replace("\"completed\"", "\"incomplete\""), true, null),
            (terminal + "data: {\"type\":\"response.failed\"}\n\n", true, null),
            (terminal + "data: {\"error\":{\"message\":\"private\"}}\n\n", true, null),
            (ResponsesStart.Replace("\"response\":{", "\"response\":{\"model\":\"wire-model\",") + ResponsesEnd, true, null),
            (ResponsesEnd.Replace("\"response\":{", "\"response\":{\"output\":[{\"model\":\"wire-model\"}],"), true, null)
        }) {
            using var content = Content("", sse ? "text/event-stream" : "application/json");
            var bytes = Encoding.UTF8.GetBytes(body);
            var original = PassThroughUsageObserver.Create(content.Headers)!;
            original.Observe(bytes);
            original.Complete();
            Assert.IsNull(original.ResponseModel);
            var observer = PassThroughUsageObserver.Create(content.Headers, observeModel: true)!;
            using var destination = new MemoryStream();
            using var wrapper = observer.Wrap(destination);
            foreach (var b in bytes) wrapper.WriteByte(b);
            Assert.IsNull(observer.ResponseModel);
            observer.Complete();
            Assert.AreEqual(expected, observer.ResponseModel, body);
            CollectionAssert.AreEqual(bytes, destination.ToArray());
            var before = original.GetUsage(null);
            var after = observer.GetUsage(null);
            Assert.AreEqual((before.UsageAvailable, before.InputTokens, before.OutputTokens, before.CachedTokens),
                (after.UsageAvailable, after.InputTokens, after.OutputTokens, after.CachedTokens));
        }
    }

    [TestMethod]
    public async Task ObservedUsage_KeepsTheOutcomeExportShape()
    {
        var options = new ProxyConfig { TokenomicsEnable = false, ObserveRequestMetadata = true, ObservePassThroughUsage = true };
        var observed = (await CopyAsync(ResponsesJson, "application/json", 32)).Usage;
        Assert.IsTrue(observed.UsageAvailable);
        Assert.AreEqual(1, observed.ReasoningTokens, "computed internally");
        Assert.AreEqual(2, observed.CacheCreationTokens, "computed internally");

        var request = new RequestData { Path = "/responses", Method = "POST" };
        request.ObserveMetadata(options, Encoding.UTF8.GetBytes("""{"input":"private-request-sentinel"}"""));
        var summary = request.TokenomicsSummary!;
        var policy = new EventExportPolicy(options);
        foreach (var usage in new[] { observed, new LLMStats() })
        {
            summary.PrepForFinalStats(HttpStatusCode.OK, TimeSpan.FromMilliseconds(5), "", "", 1, 1, usage);
            summary.TryRemove("EffectiveModel", out _);
            summary.TryRemove("Cost", out _);
            var projected = policy.Project(summary);
            var usageKeys = projected.Keys
                .Where(key => key.Contains("Token", StringComparison.OrdinalIgnoreCase) || key.Contains("Usage", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("Cost", StringComparison.OrdinalIgnoreCase) || key.Contains("Reasoning", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("Cache", StringComparison.OrdinalIgnoreCase) || key.Contains("Parse", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (usage.UsageAvailable)
            {
                CollectionAssert.AreEqual(new[] { "CachedTokens", "InputTokens", "OutputTokens", "UsageAvailable" }, usageKeys);
                Assert.AreEqual("true", projected["UsageAvailable"]);
                Assert.AreEqual("11", projected["InputTokens"]);
                Assert.AreEqual("4", projected["OutputTokens"]);
                Assert.AreEqual("3", projected["CachedTokens"]);
            }
            else
            {
                CollectionAssert.AreEqual(new[] { "UsageAvailable" }, usageKeys);
                Assert.AreEqual("false", projected["UsageAvailable"]);
            }
            Assert.IsFalse(projected.ContainsKey("Model"));
            Assert.IsFalse(string.Join("|", projected.Values).Contains("sentinel", StringComparison.Ordinal));
        }
    }

    private static async Task<(byte[] Output, LLMStats Usage)> CopyAsync(
        string body, string mediaType, int chunkSize, string? model = null, bool complete = true)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        using var content = Content(body, mediaType);
        var observer = PassThroughUsageObserver.Create(content.Headers)!;
        using var destination = new MemoryStream();
        await using (var stream = observer.Wrap(destination))
        {
            for (var offset = 0; offset < bytes.Length; offset += chunkSize)
            {
                await stream.WriteAsync(bytes.AsMemory(offset, Math.Min(chunkSize, bytes.Length - offset)));
            }
        }
        if (complete)
        {
            observer.Complete();
        }
        return (destination.ToArray(), observer.GetUsage(model));
    }

    private static ByteArrayContent Content(string body, string mediaType)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        return content;
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string mediaType) =>
        new(status) { Content = Content("{}", mediaType) };

    private static void AssertUsage(LLMStats usage, int input, int output, int cached, string message)
    {
        Assert.IsTrue(usage.UsageAvailable, message);
        Assert.AreEqual(input, usage.InputTokens, message);
        Assert.AreEqual(output, usage.OutputTokens, message);
        Assert.AreEqual(cached, usage.CachedTokens, message);
    }

    private sealed class RecordingStream : MemoryStream
    {
        private int _writes;

        public List<int> WriteLengths { get; } = [];

        public int FlushCount { get; private set; }

        public int FailOnWrite { get; init; }

        public IOException Failure { get; } = new("destination closed");

        public override void Write(byte[] buffer, int offset, int count)
        {
            Record(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Record(buffer.Length);
            base.Write(buffer.ToArray(), 0, buffer.Length);
        }

        private void Record(int length)
        {
            if (++_writes == FailOnWrite)
            {
                throw Failure;
            }
            WriteLengths.Add(length);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush()
        {
            FlushCount++;
            base.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCount++;
            return Task.CompletedTask;
        }
    }
}
