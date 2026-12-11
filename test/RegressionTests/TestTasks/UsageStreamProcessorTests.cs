using System.Text;
using SimpleL7Proxy.StreamProcessor;
using SharedParser.Tokenomics.LLM.Usage;

namespace SimpleL7Proxy.Test;

[TestClass]
public sealed class UsageStreamProcessorTests
{
    [TestMethod]
    public async Task TokenomicsProcessor_ExtractsPrettyPrintedOpenAiUsageAfterPreamble()
    {
        const string responseBody = """
            Submit search feedback
            {
              "usage": {
                "prompt_tokens": 71,
                "completion_tokens": 200,
                "total_tokens": 271,
                "prompt_tokens_details": {
                  "cached_tokens": 0
                }
              },
              "prompt_filter_results": [
                {
                  "content_filter_results": {
                    "jailbreak": { "detected": true },
                    "hate": { "filtered": true }
                  }
                }
              ]
            }
            """;

        var (output, stats) = await ProcessAsync(responseBody);

        Assert.AreEqual(responseBody, output);
        Assert.AreEqual("71", stats["Usage.Prompt_Tokens"]);
        Assert.AreEqual("200", stats["Usage.Completion_Tokens"]);
        Assert.AreEqual("271", stats["Usage.Total_Tokens"]);
        Assert.AreEqual("0", stats["Usage.Cached_Tokens"]);
        Assert.AreEqual("True", stats["Usage.Available"]);
        Assert.AreEqual("True", stats["Usage.Is_Jailbreak_Detected"]);
        Assert.AreEqual("True", stats["Usage.Is_Content_Filtered"]);
        Assert.IsFalse(stats.ContainsKey("Usage.ParseError"));
    }

    [TestMethod]
    public async Task TokenomicsProcessor_UsesFinalNonNullSseUsage()
    {
        const string responseBody = """
            data: {"choices":[],"usage":null}

            data: {"choices":[],"usage":{"prompt_tokens":58,"completion_tokens":1000,"total_tokens":1058,"prompt_tokens_details":{"cached_tokens":4}}}

            data: [DONE]

            """;

        var (output, stats) = await ProcessAsync(responseBody);

        Assert.AreEqual(responseBody, output);
        Assert.AreEqual("58", stats["Usage.Prompt_Tokens"]);
        Assert.AreEqual("1000", stats["Usage.Completion_Tokens"]);
        Assert.AreEqual("1058", stats["Usage.Total_Tokens"]);
        Assert.AreEqual("4", stats["Usage.Cached_Tokens"]);
        Assert.IsFalse(stats.ContainsKey("Usage.ParseError"));
    }

    [TestMethod]
    public async Task TokenomicsProcessor_EmitsNativeGeminiFieldsForModelNormalization()
    {
        const string responseBody = """
            {
              "usageMetadata": {
                "promptTokenCount": 11,
                "cachedContentTokenCount": 2,
                "candidatesTokenCount": 7,
                "totalTokenCount": 21,
                "thoughtsTokenCount": 3
              }
            }
            """;

        var (_, stats) = await ProcessAsync(responseBody);
        var usage = LLMHandler.PopulateUsage("gemini-2.5-pro", stats);

        Assert.AreEqual(11, usage.InputTokens);
        Assert.AreEqual(10, usage.OutputTokens);
        Assert.AreEqual(2, usage.CachedTokens);
        Assert.AreEqual(21, usage.TotalTokens);
        Assert.AreEqual("True", stats["Usage.Available"]);
    }

    [TestMethod]
    public async Task ModelPreferredNormalization_FallsBackForOpenAiCompatibleGeminiResponse()
    {
        const string responseBody = """
            {
              "model": "google/gemini-2.5-pro",
              "usage": {
                "prompt_tokens": 8,
                "completion_tokens": 750,
                "total_tokens": 758
              }
            }
            """;

        var (_, stats) = await ProcessAsync(responseBody);
        var usage = LLMHandler.PopulateUsage("gemini-2.5-pro", stats);

        Assert.AreEqual(UsageProvider.OpenAI, usage.Provider);
        Assert.IsTrue(usage.UsageAvailable);
        Assert.AreEqual(8, usage.InputTokens);
        Assert.AreEqual(750, usage.OutputTokens);
        Assert.AreEqual(758, usage.TotalTokens);
    }

    [TestMethod]
    public async Task TokenomicsProcessor_EmitsAnthropicSseFieldsForModelNormalization()
    {
        const string responseBody = """
            event: message_start
            data: {"type":"message_start","message":{"model":"claude-sonnet","id":"msg-1","usage":{"input_tokens":10,"cache_creation_input_tokens":4,"cache_read_input_tokens":3,"output_tokens":1}}}

            event: message_delta
            data: {"type":"message_delta","usage":{"output_tokens":35}}

            """;

        var (_, stats) = await ProcessAsync(responseBody);
        var usage = LLMHandler.PopulateUsage(UsageProvider.Anthropic, stats);

        Assert.AreEqual(17, usage.InputTokens);
        Assert.AreEqual(35, usage.OutputTokens);
        Assert.AreEqual(3, usage.CachedTokens);
        Assert.AreEqual("True", stats["Usage.Available"]);
        var modelUsage = LLMHandler.PopulateUsage("claude-sonnet-4-5", stats);
        Assert.IsTrue(modelUsage.UsageAvailable);
        Assert.AreEqual(UsageProvider.Anthropic, modelUsage.Provider);
        Assert.AreEqual(17, modelUsage.InputTokens);
        Assert.AreEqual(35, modelUsage.OutputTokens);
        Assert.AreEqual(3, modelUsage.CachedTokens);
        Assert.AreEqual(4, modelUsage.CacheCreationTokens);
    }

    [TestMethod]
    public async Task TokenomicsProcessor_EmitsBedrockFieldsForModelNormalization()
    {
        const string responseBody = """
            {
              "metadata": {
                "usage": {
                  "inputTokens": 13,
                  "outputTokens": 21,
                  "totalTokens": 34,
                  "cacheReadInputTokens": 5
                }
              }
            }
            """;

        var (_, stats) = await ProcessAsync(responseBody);
        var usage = LLMHandler.PopulateUsage("amazon.nova-pro", stats);

        Assert.AreEqual(UsageProvider.Bedrock, usage.Provider);
        Assert.AreEqual(13, usage.InputTokens);
        Assert.AreEqual(21, usage.OutputTokens);
        Assert.AreEqual(5, usage.CachedTokens);
        Assert.AreEqual(34, usage.TotalTokens);
    }

    [TestMethod]
    public async Task TokenomicsProcessor_EmitsCohereFieldsForModelNormalization()
    {
        const string responseBody = """
            {
              "meta": {
                "billed_units": {
                  "input_tokens": 6,
                  "output_tokens": 9
                }
              }
            }
            """;

        var (_, stats) = await ProcessAsync(responseBody);
        var usage = LLMHandler.PopulateUsage("command-r-plus", stats);

        Assert.AreEqual(UsageProvider.Cohere, usage.Provider);
        Assert.AreEqual(6, usage.InputTokens);
        Assert.AreEqual(9, usage.OutputTokens);
        Assert.AreEqual(15, usage.TotalTokens);
    }

    [TestMethod]
    public async Task MissingUsage_RemainsUnavailableInsteadOfBecomingMeasuredZeros()
    {
        const string responseBody = "{\"choices\":[]}";

        var (_, stats) = await ProcessAsync(responseBody);
        var usage = LLMHandler.PopulateUsage("gpt-4o", stats);

        Assert.AreEqual("False", stats["Usage.Available"]);
        Assert.IsFalse(usage.UsageAvailable);
        Assert.IsFalse(stats.ContainsKey("Usage.Prompt_Tokens"));
        Assert.IsFalse(stats.ContainsKey("Usage.Completion_Tokens"));
        Assert.IsFalse(stats.ContainsKey("Usage.Total_Tokens"));
    }

    [TestMethod]
    [DataRow("\"usage\": {\"prompt_tokens\": 11, \"completion_tokens\": 7, \"total_tokens\": 18}", true)]
    [DataRow("\"usage\": {\"prompt_tokens\": 11}", false)]
    [DataRow("\"usage\": {\"completion_tokens\": 7}", false)]
    [DataRow("\"usage\": {\"prompt_tokens\": null, \"completion_tokens\": 7}", false)]
    [DataRow("\"usage\": {\"prompt_tokens\": 2147483648, \"completion_tokens\": 7}", false)]
    [DataRow("\"object\": \"chat.completion\"", false)]
    public async Task OpenAIProcessor_ForwardsOnlyCountersPresentOnTheWire(string tail, bool available)
    {
        var body = "{\"id\": \"chatcmpl-fixture\", \"choices\": [{\"index\": 0, \"message\": " +
            "{\"role\": \"assistant\", \"content\": \"fixture-sentinel-response\"}}], " + tail + "}";
        using var processor = new OpenAIProcessor();
        var (_, stats) = await ProcessAsync(processor, body);
        var usage = LLMHandler.PopulateUsage("gpt-4o", stats);

        Assert.AreEqual(available, usage.UsageAvailable);
        foreach (var counter in new[] { "prompt_tokens", "completion_tokens", "total_tokens" })
        {
            if (!tail.Contains($"\"{counter}\": "))
            {
                Assert.IsFalse(stats.ContainsKey("Usage." + counter), counter);
            }
        }
        if (available)
        {
            Assert.AreEqual(11, usage.InputTokens);
            Assert.AreEqual(7, usage.OutputTokens);
            Assert.AreEqual(18, usage.TotalTokens);
        }
    }

    private static async Task<(string Output, Dictionary<string, string> Stats)> ProcessAsync(string responseBody)
    {
        using var processor = new TokenomicsProcessor();
        return await ProcessAsync(processor, responseBody);
    }

    [TestMethod]
    [DataRow("{\"usage\":{\"prompt_tokens\":0,\"completion_tokens\":0}}", true)]
    [DataRow("{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2}}", true)]
    [DataRow("{\"usage\":{\"prompt_tokens\":10}}", false)]
    [DataRow("{\"usage\":{\"completion_tokens\":2}}", false)]
    [DataRow("{\"usage\":{\"total_tokens\":12}}", false)]
    [DataRow("{\"usage\":{\"prompt_tokens\":-1,\"completion_tokens\":2}}", false)]
    [DataRow("{\"usage\":{\"prompt_tokens\":2147483648,\"completion_tokens\":2}}", false)]
    [DataRow("{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":-1}}}", false)]
    [DataRow("{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"prompt_tokens_details\":{\"cached_tokens\":11}}}", false)]
    [DataRow("{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2}", false)]
    public async Task UsageAvailability_RequiresCompleteValidUsageWithoutChangingResponse(string body, bool available)
    {
        var (output, stats) = await ProcessAsync(body);
        Assert.AreEqual(body, output);
        Assert.AreEqual(available, LLMHandler.PopulateUsage("gpt-4o", stats).UsageAvailable);
    }

    [TestMethod]
    [DataRow(-1L, false)]
    [DataRow(11L, false)]
    [DataRow(2147483648L, false)]
    [DataRow(2L, true)]
    public void ResponsesUsage_InvalidCacheCannotFallBackToAnotherProvider(long cachedTokens, bool available)
    {
        var fields = new Dictionary<string, string> {
            ["Usage.Input_Tokens"] = "10",
            ["Usage.Output_Tokens"] = "2",
            ["Usage.Input_Tokens_Details.Cached_Tokens"] = cachedTokens.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        foreach (var (model, provider) in new[] {
            ("gpt-4o", UsageProvider.OpenAI),
            ("gemini-2.5-pro", UsageProvider.OpenAI),
            ("unknown-model", UsageProvider.OpenAI),
            ("claude-sonnet-4-5", UsageProvider.Anthropic),
            ("decision-1", UsageProvider.SystemOne)
        })
        {
            var usage = LLMHandler.PopulateUsage(model, fields);
            Assert.AreEqual(available, usage.UsageAvailable, model);
            if (available)
            {
                Assert.AreEqual(provider, usage.Provider, model);
                Assert.AreEqual(10, usage.InputTokens, model);
                Assert.AreEqual(2, usage.OutputTokens, model);
                Assert.AreEqual(provider == UsageProvider.OpenAI ? cachedTokens : 0L, (long)usage.CachedTokens, model);
            }
        }
    }

    private static async Task<(string Output, Dictionary<string, string> Stats)> ProcessAsync(
        IStreamProcessor processor,
        string responseBody)
    {
        using var content = new StringContent(responseBody, Encoding.UTF8, "text/event-stream");
        using var output = new MemoryStream();

        await processor.CopyToAsync(content, output, debug: false);

        var stats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var response = new HttpResponseMessage();
        processor.GetStats(stats, response.Headers);

        return (Encoding.UTF8.GetString(output.ToArray()), stats);
    }
}