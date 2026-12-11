using System.Net;
using System.Text;
using SimpleL7Proxy.Config;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Tokenomics;
using SharedParser.Tokenomics.LLM.Usage;

namespace SimpleL7Proxy.Test;

[TestClass]
public sealed class MetadataObservationTests {
    [TestMethod]
    public void ObserveMetadata_DefaultOffAndTokenomicsOnLeaveRequestUnchanged() {
        var defaults = new ProxyConfig();
        Assert.IsFalse(defaults.ObserveRequestMetadata);
        var enabled = ConfigParser.ApplyEnv(new() { ["ObserveRequestMetadata"] = "true" }, defaults);
        Assert.IsTrue(enabled.ObserveRequestMetadata);
        var body = Encoding.UTF8.GetBytes("""{"model":"gpt-4o","messages":[{"content":"unchanged"}]}""");
        foreach (var options in new[] {
            new ProxyConfig { TokenomicsEnable = false },
            new ProxyConfig { TokenomicsEnable = true, ObserveRequestMetadata = true }
        }) {
            var request = new RequestData { Path = "/chat/completions", OriginalModel = "route-model", EffectiveModel = "route-model" };
            request.ObserveMetadata(options, body);
            Assert.AreEqual("", request.ObservedModel);
            Assert.IsNull(request.TokenomicsSummary);
            Assert.AreEqual("route-model", request.OriginalModel);
            Assert.AreEqual("route-model", request.EffectiveModel);
            Assert.AreEqual(0, request.BackendAttempts);
            Assert.AreEqual(0, request.Headers.Count);
        }
    }

    [TestMethod]
    public void ObserveMetadata_OnlyProjectsAllowlistedModelAndTrustedIdentity() {
        var body = Encoding.UTF8.GetBytes("""{"model":"gpt-4o","messages":[{"content":"private-sentinel"}]}""");
        var before = body.ToArray();
        var options = new ProxyConfig { TokenomicsEnable = false, ObserveRequestMetadata = true, EventModelLabels = ["gpt-4o"] };
        var app = Guid.NewGuid();
        var request = new RequestData { Path = "/chat/completions", Method = "POST", OriginalModel = "routing", EffectiveModel = "routing" };
        request.EventData.ExportCaller = app;
        request.EventData.ExportRoute = "Path_catalog";
        request.ObserveMetadata(options, body);
        CollectionAssert.AreEqual(before, body);
        Assert.AreEqual("gpt-4o", request.ObservedModel);
        Assert.AreEqual("routing", request.OriginalModel);
        Assert.AreEqual("routing", request.EffectiveModel);
        Assert.AreEqual(0, request.Headers.Count);
        Assert.AreEqual(0, request.BackendAttempts);
        var summary = request.TokenomicsSummary!;
        summary.PrepForFinalStats(HttpStatusCode.OK, TimeSpan.FromMilliseconds(10), "", "", 1, 1, new LLMStats());
        var projected = new EventExportPolicy(options).Project(summary);
        Assert.AreEqual("gpt-4o", projected["Model"]);
        Assert.AreEqual("POST", projected["Method"]);
        Assert.AreEqual(app.ToString("D"), projected["ValidatedCallerAppId"]);
        Assert.AreEqual("Path_catalog", projected["MatchedRoute"]);
        Assert.AreEqual("false", projected["UsageAvailable"]);
        Assert.IsFalse(projected.ContainsKey("InputTokens") || projected.ContainsKey("OutputTokens"));
        Assert.IsFalse(string.Join("|", projected.Values).Contains("private-sentinel"));
        summary.PrepForFinalStats(HttpStatusCode.OK, TimeSpan.FromMilliseconds(10), "", "", 1, 1,
            new LLMStats { UsageAvailable = true, InputTokens = 10, OutputTokens = 2 });
        var noModelLabels = new EventExportPolicy().Project(summary);
        Assert.IsFalse(noModelLabels.ContainsKey("Model"));
        Assert.AreEqual("true", noModelLabels["UsageAvailable"]);
        Assert.AreEqual("10", noModelLabels["InputTokens"]);
        Assert.AreEqual("2", noModelLabels["OutputTokens"]);
        request.ObserveMetadata(options, Encoding.UTF8.GetBytes("""{"model":"unknown-model"}"""));
        var unknownModel = new EventExportPolicy(options).Project(summary);
        Assert.IsFalse(unknownModel.ContainsKey("Model"));
        Assert.AreEqual("true", unknownModel["UsageAvailable"]);
        Assert.AreEqual("10", unknownModel["InputTokens"]);
        Assert.AreEqual("2", unknownModel["OutputTokens"]);
        request.ObserveMetadata(options, Encoding.UTF8.GetBytes("""{"messages":[]}"""));
        Assert.IsFalse(summary.ContainsKey("Model"));
    }

    [TestMethod]
    public void Summary_UnknownUsageRemovesPriorCountsAndDoesNotInventCost() {
        var summary = new TokenomicsSummaryEvent();
        summary.PrepForFinalStats(HttpStatusCode.OK, TimeSpan.Zero, "", "", 1, 1,
            new LLMStats { UsageAvailable = true, InputTokens = 0, OutputTokens = 0 });
        Assert.AreEqual("true", summary["UsageAvailable"]);
        Assert.AreEqual("0", summary["InputTokens"]);
        summary.PrepForFinalStats(HttpStatusCode.OK, TimeSpan.Zero, "", "", 1, 1, new LLMStats());
        Assert.AreEqual("false", summary["UsageAvailable"]);
        Assert.IsFalse(summary.ContainsKey("InputTokens") || summary.ContainsKey("OutputTokens") || summary.ContainsKey("Cost"));
        summary.PrepForExceptionStats(HttpStatusCode.BadGateway, TimeSpan.Zero, "Backend", false, "", 1, 1, "");
        Assert.IsFalse(summary.ContainsKey("CachedTokens") || summary.ContainsKey("Cost"));
    }
}
