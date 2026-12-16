using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using CompanionApp.Components.Shared;
using CompanionApp.Components.Shared.EventHub;
using CompanionApp.Tokenomics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SimpleL7Proxy.Events;
using SimpleL7Proxy.Tokenomics;
using SharedParser.Tokenomics.LLM.Catalog;
using SharedParser.Tokenomics.LLM.Usage;

namespace EventHubMonitorTests;

/// <summary>Exercises startup validation, local cadence and immutable replay aggregation.</summary>
[TestClass]
public sealed class TokenomicsReplayTests {
    private string _directory = null!;

    [TestInitialize]
    public void Initialize() {
        _directory = Path.Combine(Directory.GetCurrentDirectory(), "artifacts", $"tokenomics-replay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    public async Task MetadataObservation_UnknownPartialAndMeasuredZeroRemainDistinct() {
        var app = Guid.NewGuid().ToString("D");
        var records = new List<string>();
        foreach (var kind in new[] { "known", "missing", "partial", "zero" }) {
            var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(Event(kind, "RequestOutcome"))!;
            fields.Remove("UserId");
            fields.Remove("EffectiveModel");
            fields.Remove("RequestedModel");
            fields["Model"] = kind;
            fields["ValidatedCallerAppId"] = app;
            if (kind == "missing") {
                fields["UsageAvailable"] = "false";
                fields.Remove("InputTokens");
                fields.Remove("OutputTokens");
                fields.Remove("CachedTokens");
            }
            if (kind == "partial") fields.Remove("OutputTokens");
            if (kind == "zero") {
                fields["UsageAvailable"] = "true";
                fields["InputTokens"] = fields["CachedTokens"] = fields["OutputTokens"] = "0";
            }
            records.Add(JsonSerializer.Serialize(fields));
        }
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var replay = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(string.Join("\n", records))]),
            store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        await replay.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        clock.AdvanceSecond();
        await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        var snapshot = store.GetSnapshot();
        Assert.AreEqual("120 (partial)", snapshot.TotalTokens);
        Assert.AreEqual("Unknown", snapshot.Models.Single(model => model.Name == "missing").Tokens);
        Assert.AreEqual("Unknown", snapshot.Models.Single(model => model.Name == "partial").Tokens);
        Assert.AreEqual("0", snapshot.Models.Single(model => model.Name == "zero").Tokens);
        Assert.IsTrue(snapshot.Users.IsEmpty);
        Assert.AreEqual(app, snapshot.Applications.Single().Name);
        Assert.AreEqual(4, snapshot.Applications.Single().Requests);
        Assert.AreEqual("120 (partial)", snapshot.Applications.Single().Tokens);
        Assert.AreEqual("4 calls / 120 tokens unpriced", snapshot.Applications.Single().Spend,
            "Sample prices exist but cover none of these models, so every call is reported as unpriced.");
        Assert.IsTrue(snapshot.UnknownUsageBuckets.Count > 0);
        Assert.IsTrue(snapshot.SpendLine.IsEmpty);
        Assert.AreEqual("conic-gradient(#9ba9c1 0% 100%)", snapshot.ModelGradient);

        var priced = (TokenomicsDashboardSnapshot)typeof(TokenomicsEventReplay)
            .GetMethod("CreateSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(replay, [null, null, new Dictionary<string, ModelTokenPricing> {
                ["known"] = new() { Input = 1m, CachedInput = 0.1m, Output = 2m },
                ["zero"] = new() { Input = 1m, CachedInput = 0.1m, Output = 2m }
            }, null])!;
        Assert.AreEqual("$117.50 priced · 2 calls unpriced", priced.Applications.Single().Spend);
        Assert.IsTrue(priced.SpendLine.IsEmpty, "Do not draw measured spend through a partially observed bucket.");
        Assert.IsFalse(priced.ConnectSpendPoints);

        var widget = new CompanionApp.Components.Widgets.Tokenomics.TokenomicsUsersTableWidget();
        Microsoft.AspNetCore.Components.ParameterView.FromDictionary(new Dictionary<string, object?> { ["Snapshot"] = priced })
            .SetParameterProperties(widget);
        using var builder = new Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder();
        typeof(CompanionApp.Components.Widgets.Tokenomics.TokenomicsUsersTableWidget)
            .GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(widget, [builder]);
#pragma warning disable BL0006 // Inspect the compiled Razor output without starting an interactive server.
        var frames = builder.GetFrames();
        var rendered = string.Concat(frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => frame.TextContent,
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => ""
        }));
#pragma warning restore BL0006
        StringAssert.Contains(rendered, "Applications");
        StringAssert.Contains(rendered, "$117.50 priced · 2 calls unpriced");
        Assert.IsFalse(rendered[..rendered.IndexOf("Applications", StringComparison.Ordinal)].Contains(app));
    }

    [TestMethod]
    public void Arguments_PreserveNormalAndUiOnlyFlags_AndRejectInvalidReplay() {
        var normal = TokenomicsReplayOptions.Parse(["--uionly", "--urls", "http://localhost:5259"]);
        Assert.IsNull(normal.FileName);
        CollectionAssert.AreEqual(new[] { "--uionly", "--urls", "http://localhost:5259" }, normal.ApplicationArgs);
        var file = WriteFile("");
        var replay = TokenomicsReplayOptions.Parse(["--uionly", "--run", "events", file, "--urls", "http://localhost:5259"]);
        CollectionAssert.AreEqual(normal.ApplicationArgs, replay.ApplicationArgs);
        Assert.AreEqual(file, replay.FileName);
        foreach (var args in new[] {
            new[] { "--run" }, new[] { "--run", "events" }, new[] { "--run", "other", file },
            new[] { "--run", "events", "--uionly" }, new[] { "--run=events" },
            new[] { "--run", "events", file, "--run", "events", file }
        }) {
            Assert.ThrowsException<ArgumentException>(() => TokenomicsReplayOptions.Parse(args));
        }
    }

    [TestMethod]
    public void Settings_NewPeriodFields_RoundTripThroughStringFormat() {
        var source = new TokenomicsSettings {
            DefaultModelAPI = LLMApiEnum.OpenAIChatCompletions,
            DefaultLimitsAndBudgets = new LimitsAndBudgets {
                HourlyTokenLimit = 321,
                HourlyBudgetUsd = 12.345m
            },
            PrivilegedExceedActions = new ExceededActions {
                HourlyLimitAction = TokenActionEnum.IncreaseLimit,
                DailyLimitAction = TokenActionEnum.Bypass,
                MonthlyLimitAction = TokenActionEnum.Cap,
                HourlyBudgetExceededAction = TokenActionEnum.UpgradeModel
            },
            DefaultExceededActions = new ExceededActions {
                HourlyLimitAction = TokenActionEnum.Throttle,
                HourlyBudgetExceededAction = TokenActionEnum.Reject
            },
            ModelHostOptions = new Dictionary<string, Dictionary<string, TokenomicsHostOptions>>(StringComparer.OrdinalIgnoreCase) {
                ["gpt-4o"] = new Dictionary<string, TokenomicsHostOptions>(StringComparer.OrdinalIgnoreCase) {
                    ["Host_apim"] = new TokenomicsHostOptions {
                        APIs = new Dictionary<LLMApiEnum, TokenomicsApiOptions> {
                            [LLMApiEnum.OpenAIChatCompletions] = new TokenomicsApiOptions {
                                OverridePath = true,
                                Path = "/custom/chat"
                            },
                            [LLMApiEnum.OpenAIResponses] = new TokenomicsApiOptions {
                                PassThrough = true
                            },
                            [LLMApiEnum.AnthropicMessages] = new TokenomicsApiOptions()
                        }
                    },
                    ["Host_disabled"] = new TokenomicsHostOptions { Enabled = false }
                }
            }
        };

        var serialized = source.ToString();

        StringAssert.Contains(serialized, "DefaultModelAPI=OpenAI%20Chat%20Completions");
        StringAssert.Contains(serialized, "HourlyTokenLimit=321");
        StringAssert.Contains(serialized, "HourlyBudgetUsd=12.345");
        StringAssert.Contains(serialized, "PrivilegedExceedActions.HourlyLimitAction=increaseLimit");
        StringAssert.Contains(serialized, "PrivilegedExceedActions.DailyLimitAction=bypass");
        StringAssert.Contains(serialized, "PrivilegedExceedActions.MonthlyLimitAction=cap");
        StringAssert.Contains(serialized, "PrivilegedExceedActions.HourlyBudgetExceededAction=upgradeModel");
        StringAssert.Contains(serialized, "HourlyLimitAction=throttle");
        StringAssert.Contains(serialized, "HourlyBudgetExceededAction=reject");
        StringAssert.Contains(serialized, "ModelHostOptions=gpt-4o=Host_apim=Enabled:true");
        StringAssert.Contains(serialized, "ModelHostOptions=gpt-4o=Host_disabled=Enabled:false");
        StringAssert.Contains(serialized, "Api:OpenAI%20Chat%20Completions:false:true:%2Fcustom%2Fchat");
        StringAssert.Contains(serialized, "Api:OpenAI%20Responses:true:false");
        StringAssert.Contains(serialized, "Api:Anthropic%20Messages:false:false");

        var parsed = new TokenomicsSettings();
        Assert.IsTrue(parsed.TryParse(serialized));
        Assert.AreEqual(source.DefaultModelAPI, parsed.DefaultModelAPI);
        Assert.AreEqual(source.DefaultLimitsAndBudgets.HourlyTokenLimit, parsed.DefaultLimitsAndBudgets.HourlyTokenLimit);
        Assert.AreEqual(source.DefaultLimitsAndBudgets.HourlyBudgetUsd, parsed.DefaultLimitsAndBudgets.HourlyBudgetUsd);
        Assert.AreEqual(source.PrivilegedExceedActions.HourlyLimitAction, parsed.PrivilegedExceedActions.HourlyLimitAction);
        Assert.AreEqual(source.PrivilegedExceedActions.DailyLimitAction, parsed.PrivilegedExceedActions.DailyLimitAction);
        Assert.AreEqual(source.PrivilegedExceedActions.MonthlyLimitAction, parsed.PrivilegedExceedActions.MonthlyLimitAction);
        Assert.AreEqual(source.DefaultExceededActions.HourlyLimitAction, parsed.DefaultExceededActions.HourlyLimitAction);
        Assert.AreEqual(source.DefaultExceededActions.HourlyBudgetExceededAction, parsed.DefaultExceededActions.HourlyBudgetExceededAction);
        Assert.AreEqual(source.PrivilegedExceedActions.HourlyBudgetExceededAction, parsed.PrivilegedExceedActions.HourlyBudgetExceededAction);
        CollectionAssert.AreEquivalent(
            source.ModelHostOptions["gpt-4o"].Keys.ToArray(),
            parsed.ModelHostOptions["gpt-4o"].Keys.ToArray());
        Assert.IsFalse(parsed.ModelHostOptions["gpt-4o"]["Host_disabled"].Enabled);
        var parsedApis = parsed.ModelHostOptions["gpt-4o"]["Host_apim"].APIs;
        Assert.IsFalse(parsedApis[LLMApiEnum.OpenAIChatCompletions].PassThrough);
        Assert.IsTrue(parsedApis[LLMApiEnum.OpenAIChatCompletions].OverridePath);
        Assert.AreEqual("/custom/chat", parsedApis[LLMApiEnum.OpenAIChatCompletions].Path);
        Assert.IsTrue(parsedApis[LLMApiEnum.OpenAIResponses].PassThrough);
        Assert.IsFalse(parsedApis[LLMApiEnum.OpenAIResponses].OverridePath);
        Assert.IsFalse(parsedApis[LLMApiEnum.AnthropicMessages].PassThrough);
        Assert.IsFalse(parsedApis[LLMApiEnum.AnthropicMessages].OverridePath);
        Assert.IsNull(parsedApis[LLMApiEnum.AnthropicMessages].Path);

        var semicolonSeparated = new TokenomicsSettings();
        Assert.IsTrue(semicolonSeparated.TryParse(
            "ModelHostOptions=my-aunt-jane=Host_apim-a=Enabled:true;ModelHostOptions=my-aunt-jane=Host_apim-b=Enabled:false;DailyTokenLimit=25"));
        CollectionAssert.AreEquivalent(
            new[] { "Host_apim-a", "Host_apim-b" },
            semicolonSeparated.ModelHostOptions["my-aunt-jane"].Keys.ToArray());
        Assert.AreEqual(25, semicolonSeparated.DefaultLimitsAndBudgets.DailyTokenLimit);
        Assert.IsTrue(semicolonSeparated.TryParse("AllowedHosts=my-aunt-jane=apim-a,apim-b"));
        CollectionAssert.Contains(semicolonSeparated.IgnoredFields.ToArray(), "AllowedHosts");
    }

    [TestMethod]
    public void Settings_InvalidPart_IsReportedWhileValidPartsApply() {
        var settings = new TokenomicsSettings {
            DefaultLimitsAndBudgets = new LimitsAndBudgets { DailyTokenLimit = 25 }
        };
        settings.ModelHostOptions["gpt-4o"] = new Dictionary<string, TokenomicsHostOptions>(StringComparer.OrdinalIgnoreCase) {
            ["Host_apim"] = new TokenomicsHostOptions { Enabled = false }
        };

        Assert.IsTrue(settings.TryParse("DailyTokenLimit=50;ModelHostOptions=gpt-4o=Host_apim=Enabled:true;NotARealProperty=1"));
        Assert.AreEqual(50, settings.DefaultLimitsAndBudgets.DailyTokenLimit);
        CollectionAssert.AreEqual(new[] { "NotARealProperty" }, settings.IgnoredFields.ToArray());
        CollectionAssert.AreEquivalent(
            new[] { "Host_apim" },
            settings.ModelHostOptions["gpt-4o"].Keys.ToArray());
        Assert.IsTrue(settings.ModelHostOptions["gpt-4o"]["Host_apim"].Enabled);
    }

    /// <summary>Every workload field retains its own scope and canonical value through serialization.</summary>
    [TestMethod]
    public void Settings_WorkloadFields_RoundTripThroughDottedKeys() {
        var source = new TokenomicsSettings();
        var scopeNames = new[] {
            nameof(TokenomicsSettings.PremiumLimitsAndBudgets),
            nameof(TokenomicsSettings.PremiumExceedActions),
            nameof(TokenomicsSettings.PrivilegedLimitsAndBudgets),
            nameof(TokenomicsSettings.PrivilegedExceedActions)
        };
        var actions = new[] {
            TokenActionEnum.Bypass, TokenActionEnum.Reject, TokenActionEnum.Delay,
            TokenActionEnum.Requeue, TokenActionEnum.Throttle, TokenActionEnum.IncreaseLimit
        };
        for (var scopeIndex = 0; scopeIndex < scopeNames.Length; scopeIndex++) {
            var scope = typeof(TokenomicsSettings).GetProperty(scopeNames[scopeIndex])!.GetValue(source)!;
            var fields = scope.GetType().GetProperties();
            for (var fieldIndex = 0; fieldIndex < fields.Length; fieldIndex++) {
                object value = fields[fieldIndex].PropertyType == typeof(int)
                    ? (object)(2000 + scopeIndex * 100 + fieldIndex)
                    : fields[fieldIndex].PropertyType == typeof(decimal)
                        ? 20.125m + scopeIndex + fieldIndex
                        : actions[(scopeIndex + fieldIndex) % actions.Length];
                fields[fieldIndex].SetValue(scope, value);
            }
        }

        var previousCulture = CultureInfo.CurrentCulture;
        try {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var serialized = source.ToString();
            var parts = serialized.Split("; ", StringSplitOptions.None);
            var parsed = new TokenomicsSettings();
            Assert.IsTrue(parsed.TryParse(serialized));
            Assert.AreEqual(serialized, parsed.ToString());
            foreach (var scopeName in scopeNames) {
                var property = typeof(TokenomicsSettings).GetProperty(scopeName)!;
                var originalScope = property.GetValue(source)!;
                var parsedScope = property.GetValue(parsed)!;
                Assert.AreNotSame(originalScope, parsedScope);
                foreach (var field in originalScope.GetType().GetProperties()) {
                    var expected = field.GetValue(originalScope)!;
                    Assert.AreEqual(expected, field.GetValue(parsedScope), $"{scopeName}.{field.Name}");
                    Assert.AreEqual(1, parts.Count(part => part.StartsWith($"{scopeName}.{field.Name}=", StringComparison.Ordinal)));
                }
            }
            Assert.AreEqual(new LimitsAndBudgets().HourlyTokenLimit, parsed.DefaultLimitsAndBudgets.HourlyTokenLimit);
            Assert.AreEqual(new ExceededActions().HourlyLimitAction, parsed.DefaultExceededActions.HourlyLimitAction);
        }
        finally {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    /// <summary>Partial workload updates preserve omitted fields, defaults, and model override syntax.</summary>
    [TestMethod]
    public void Settings_WorkloadUpdates_PreserveIndependentScopesAndOmittedFields() {
        var settings = new TokenomicsSettings();
        Assert.IsTrue(settings.TryParse(
            "PremiumLimitsAndBudgets.HourlyTokenLimit=2100;PremiumLimitsAndBudgets.DailyTokenLimit=2200;" +
            "PrivilegedLimitsAndBudgets.HourlyTokenLimit=3100;PrivilegedLimitsAndBudgets.DailyTokenLimit=3200;" +
            "PremiumExceedActions.DailyLimitAction=reject;" +
            "PrivilegedExceedActions.DailyLimitAction=bypass"));
        var premiumLimits = settings.PremiumLimitsAndBudgets;
        var criticalLimits = settings.PrivilegedLimitsAndBudgets;
        var premiumActions = settings.PremiumExceedActions;
        var criticalActions = settings.PrivilegedExceedActions;

        Assert.IsTrue(settings.TryParse(
            "premiumlimitsandbudgets.hourlytokenlimit=2300,PRIVILEGEDEXCEEDACTIONS.HOURLYLIMITACTION=THROTTLE," +
            "DailyTokenLimit=42,DailyLimitAction=delay," +
            "ModelLimitsAndBudgets=model%3Bone=DailyTokenLimit:77|DailyBudgetUsd:1.25," +
            "ModelExceedActions=model%3Bone=DailyLimitAction:requeue"));
        Assert.AreEqual(2300, settings.PremiumLimitsAndBudgets.HourlyTokenLimit);
        Assert.AreEqual(2200, settings.PremiumLimitsAndBudgets.DailyTokenLimit);
        Assert.AreEqual(3100, settings.PrivilegedLimitsAndBudgets.HourlyTokenLimit);
        Assert.AreEqual(3200, settings.PrivilegedLimitsAndBudgets.DailyTokenLimit);
        Assert.AreEqual(TokenActionEnum.Throttle, settings.PrivilegedExceedActions.HourlyLimitAction);
        Assert.AreEqual(TokenActionEnum.Bypass, settings.PrivilegedExceedActions.DailyLimitAction);
        Assert.AreEqual(TokenActionEnum.Reject, settings.PremiumExceedActions.DailyLimitAction);
        Assert.AreEqual(42, settings.DefaultLimitsAndBudgets.DailyTokenLimit);
        Assert.AreEqual(TokenActionEnum.Delay, settings.DefaultExceededActions.DailyLimitAction);
        Assert.AreEqual(77, settings.ModelLimitsAndBudgets["model;one"].DailyTokenLimit);
        Assert.AreEqual(1.25m, settings.ModelLimitsAndBudgets["model;one"].DailyBudgetUsd);
        Assert.AreEqual(TokenActionEnum.Requeue, settings.ModelExceedActions["model;one"].DailyLimitAction);
        Assert.AreEqual(2100, premiumLimits.HourlyTokenLimit);
        Assert.AreEqual(3100, criticalLimits.HourlyTokenLimit);
        Assert.AreEqual(TokenActionEnum.Reject, premiumActions.DailyLimitAction);
        Assert.AreEqual(new ExceededActions().HourlyLimitAction, criticalActions.HourlyLimitAction);
        Assert.AreNotSame(premiumLimits, settings.PremiumLimitsAndBudgets);
        Assert.AreNotSame(criticalLimits, settings.PrivilegedLimitsAndBudgets);
        Assert.AreNotSame(premiumActions, settings.PremiumExceedActions);
        Assert.AreNotSame(criticalActions, settings.PrivilegedExceedActions);
        var roundTrip = new TokenomicsSettings();
        Assert.IsTrue(roundTrip.TryParse(settings.ToString()));
        Assert.AreEqual(settings.ToString(), roundTrip.ToString());
    }

    /// <summary>A rejected part cannot leak mutations from any workload container.</summary>
    [DataTestMethod]
    [DataRow("UnknownWorkloadLimits.HourlyTokenLimit=1")]
    [DataRow("PremiumLimitsAndBudgets.NotAField=1")]
    [DataRow("PrivilegedLimitsAndBudgets.HourlyTokenLimit=1.5")]
    [DataRow("PremiumLimitsAndBudgets.HourlyBudgetUsd=NaN")]
    [DataRow("PrivilegedExceedActions.DailyLimitAction=notAnAction")]
    [DataRow("PremiumExceedActions.DailyLimitAction=999")]
    [DataRow("PremiumExceedActions.DailyLimitAction=1")]
    [DataRow("PrivilegedExceedActions.HourlyTokenLimit=1")]
    [DataRow("PrivilegedLimitsAndBudgets.DailyLimitAction=bypass")]
    [DataRow("PrivilegedExceedActions.=bypass")]
    [DataRow("PrivilegedExceedActions.Nested.DailyLimitAction=bypass")]
    [DataRow("PrivilegedExceedActions=bypass")]
    [DataRow("HourlyQuotaGovernanceAction=bypass")]
    [DataRow("DailyBudgetEntitledTenantAction=bypass")]
    public void Settings_InvalidWorkloadPart_DoesNotMutateSettings(string invalidPart) {
        var settings = new TokenomicsSettings();
        Assert.IsTrue(settings.TryParse(
            "DailyTokenLimit=99;PremiumLimitsAndBudgets.DailyTokenLimit=1100;" +
            "PrivilegedLimitsAndBudgets.DailyTokenLimit=2200;" +
            "PremiumExceedActions.DailyLimitAction=reject;" +
            "PrivilegedExceedActions.DailyLimitAction=bypass"));
        var before = settings.ToString();
        var premiumLimits = settings.PremiumLimitsAndBudgets;
        var criticalLimits = settings.PrivilegedLimitsAndBudgets;
        var premiumActions = settings.PremiumExceedActions;
        var criticalActions = settings.PrivilegedExceedActions;
        Assert.IsTrue(settings.TryParse(invalidPart));
        CollectionAssert.AreEqual(new[] { invalidPart.Split('=', 2)[0] }, settings.IgnoredFields.ToArray());
        Assert.AreEqual(before, settings.ToString());
        Assert.AreSame(premiumLimits, settings.PremiumLimitsAndBudgets);
        Assert.AreSame(criticalLimits, settings.PrivilegedLimitsAndBudgets);
        Assert.AreSame(premiumActions, settings.PremiumExceedActions);
        Assert.AreSame(criticalActions, settings.PrivilegedExceedActions);
    }

    /// <summary>Existing flat settings load recognized values without restoring retired properties.</summary>
    [TestMethod]
    public void Settings_ExistingFlatOptions_LoadWithIgnoredFieldWarnings() {
        const string raw = """
            MonthlyTokenLimit=10000; DailyTokenLimit=1000; HourlyTokenLimit=100; HourlyBudgetUsd=10; DailyBudgetUsd=50; MonthlyBudgetUsd=1000; HourlyQuotaGovernanceAction=bypass; DailyQuotaGovernanceAction=increaseLimit; MonthlyQuotaGovernanceAction=reject; HourlyQuotaExceededAction=downgradeModel; DailyQuotaExceededAction=downgradeModel; MonthlyQuotaExceededAction=reject; HourlyBudgetExceededAction=downgradeModel; DailyBudgetExceededAction=downgradeModel; MonthlyBudgetExceededAction=downgradeModel; HourlyBudgetEntitledTenantAction=bypass; DailyBudgetEntitledTenantAction=bypass; MonthlyBudgetEntitledTenantAction=downgradeModel; DelayDuration=10:000; CurrentCapacityUtilizationPercent=0; CapacityConstraintThresholdPercent=80; HighQueueDepthThreshold=0.9; LargeContextThreshold=2048; CriticalPriority=1; HighPriority=2; DefaultWorkload=Contoso; DefaultModel=gpt-4o; DefaultModelAPI=; ModelCostPerToken.gpt-4o=Input:0.23|CachedInput:0.23|Output:0.23; ModelCostPerToken.gpt-4.1=Input:0.23|CachedInput:0.23|Output:0.23; ModelCostPerToken.gpt-6-sol=Input:0.46|CachedInput:0.46|Output:0.46; ModelHierarchy=gpt: [gpt-6-sol, gpt-4o, gpt-4.1]; ModelHostOptions=gpt-4o=Host_apim=Enabled:true|Api:OpenAI%20Chat%20Completions:false:true:%2Fcl%2Fopenai%2Fv1%2Fchat%2Fcompletions|Api:OpenAI%20Responses:false:false; ModelHostOptions=gpt-6.1-sol=Host_6sol=Enabled:true|Api:OpenAI%20Chat%20Completions:false:false|Api:OpenAI%20Responses:false:false; ModelHostOptions=gpt-6-sol=Host_6sol=Enabled:true|Api:OpenAI%20Chat%20Completions:false:false|Api:OpenAI%20Responses:false:false; ModelHostOptions=gpt-6-sol=Host_apim=Enabled:true|Api:OpenAI%20Chat%20Completions:false:true:%2Fcl%2Fopenai%2Fv1%2Fchat%2Fcompletions|Api:OpenAI%20Responses:false:true:%2Fcl%2Fopenai%2Fv1%2Fchat%2Fcompletions; AbuseDetectedAction=reject; AdministratorOverrideAction=bypass; CapacityCriticalWorkloadAction=increasePriority; CapacityHighPriorityAction=requeue; CapacityConstrainedAction=delay; QueueCriticalPriorityAction=increasePriority; QueueDepthHighAction=requeue; PreferredModelReplacementAction=none; PreferredModelUnavailableAction=reject; LargeContextCapacityAvailableAction=upgradeModel; LargeContextRequestAction=changeModel; CriticalPriorityAction=increasePriority; HighPriorityEntitledTenantAction=increasePriority; TenantEntitlementAction=increaseLimit; GovernanceWorkloadAction=bypass; DefaultAction=none
            """;
        var settings = new TokenomicsSettings();
        Assert.IsTrue(settings.TryParse(raw));
        CollectionAssert.AreEqual(new[] {
            "HourlyQuotaGovernanceAction", "DailyQuotaGovernanceAction", "MonthlyQuotaGovernanceAction",
            "HourlyQuotaExceededAction", "DailyQuotaExceededAction", "MonthlyQuotaExceededAction",
            "HourlyBudgetEntitledTenantAction", "DailyBudgetEntitledTenantAction", "MonthlyBudgetEntitledTenantAction"
        }, settings.IgnoredFields.ToArray());
        Assert.AreEqual(100, settings.DefaultLimitsAndBudgets.HourlyTokenLimit);
        Assert.AreEqual(1000, settings.DefaultLimitsAndBudgets.DailyTokenLimit);
        Assert.AreEqual(10000, settings.DefaultLimitsAndBudgets.MonthlyTokenLimit);
        Assert.AreEqual(50m, settings.DefaultLimitsAndBudgets.DailyBudgetUsd);
        Assert.AreEqual(TokenActionEnum.DowngradeModel, settings.DefaultExceededActions.HourlyBudgetExceededAction);
        Assert.AreEqual(TokenActionEnum.DowngradeModel, settings.PrivilegedExceedActions.HourlyLimitAction);
        Assert.AreEqual(10000, settings.DelayDuration);
        Assert.AreEqual("Contoso", settings.DefaultWorkload);
        Assert.AreEqual("gpt-4o", settings.DefaultModel);
        Assert.AreEqual(LLMApiEnum.Unknown, settings.DefaultModelAPI);
        Assert.AreEqual(3, settings.ModelCostPerToken.Count);
        Assert.AreEqual(0.46m, settings.ModelCostPerToken["gpt-6-sol"].Output);
        CollectionAssert.AreEqual(new[] { "gpt-6-sol", "gpt-4o", "gpt-4.1" }, settings.ModelHierarchy["gpt"].Select(entry => entry.Model).ToArray());
        Assert.IsTrue(settings.ModelHierarchy["gpt"].All(entry => entry.APIName == LLMApiEnum.Unknown));
        Assert.AreEqual(3, settings.ModelHostOptions.Count);
        Assert.AreEqual(4, settings.ModelHostOptions.Values.Sum(hosts => hosts.Count));
        Assert.AreEqual("/cl/openai/v1/chat/completions",
            settings.ModelHostOptions["gpt-6-sol"]["Host_apim"].APIs[LLMApiEnum.OpenAIResponses].Path);
        Assert.AreEqual(TokenActionEnum.None, settings.DefaultAction);
        var canonical = settings.ToString();
        Assert.IsFalse(canonical.Contains("IgnoredFields", StringComparison.Ordinal));
        Assert.IsFalse(canonical.Contains("QuotaGovernanceAction", StringComparison.Ordinal));
        var roundTrip = new TokenomicsSettings();
        Assert.IsTrue(roundTrip.TryParse(canonical));
        Assert.AreEqual(0, roundTrip.IgnoredFields.Count);
        Assert.AreEqual(canonical, roundTrip.ToString());
    }

    /// <summary>Invalid compound entries roll back only themselves and warnings clear after a clean parse.</summary>
    [TestMethod]
    public void Settings_IgnoredEntries_DoNotLeakPartialChangesOrSerializeDiagnostics() {
        var settings = new TokenomicsSettings();
        settings.ModelLimitsAndBudgets["one"] = new LimitsAndBudgets { DailyTokenLimit = 77 };
        Assert.IsTrue(settings.TryParse(
            "ModelLimitsAndBudgets=one=DailyTokenLimit:99|NotAField:1;" +
            "ModelLimitsAndBudgets=two=DailyTokenLimit:99|NotAField:1;" +
            "DailyTokenLimit=not-a-number;InvalidValue=secret-value;broken-entry;" +
            "dailyTokenLimit=still-invalid;DefaultModel=kept"));
        Assert.AreEqual(77, settings.ModelLimitsAndBudgets["one"].DailyTokenLimit);
        Assert.IsFalse(settings.ModelLimitsAndBudgets.ContainsKey("two"));
        Assert.AreEqual(new LimitsAndBudgets().DailyTokenLimit, settings.DefaultLimitsAndBudgets.DailyTokenLimit);
        Assert.AreEqual("kept", settings.DefaultModel);
        CollectionAssert.AreEqual(new[] {
            "ModelLimitsAndBudgets", "DailyTokenLimit", "InvalidValue", "(malformed entry)"
        }, settings.IgnoredFields.ToArray());
        Assert.IsFalse(string.Join(", ", settings.IgnoredFields).Contains("secret-value", StringComparison.Ordinal));
        Assert.IsFalse(settings.ToString().Contains("IgnoredFields", StringComparison.Ordinal));
        Assert.IsTrue(settings.TryParse("DailyTokenLimit=250"));
        Assert.AreEqual(250, settings.DefaultLimitsAndBudgets.DailyTokenLimit);
        Assert.AreEqual(0, settings.IgnoredFields.Count);
    }

    [TestMethod]
    public void Settings_NestedFormats_RoundTrip() {
        var source = new TokenomicsSettings {
            DelayDuration = 1250,
            ModelCostPerToken = {
                ["gpt-4o"] = new ModelTokenPricing { Input = 1.1m, CachedInput = 0.2m, Output = 3.3m }
            },
            ModelHierarchy = {
                ["gpt"] = [
                    new ModelHierarchyEntry { Model = "gpt-4o", APIName = LLMApiEnum.OpenAIResponses },
                    new ModelHierarchyEntry { Model = "gpt-4o", APIName = LLMApiEnum.OpenAIChatCompletions },
                    new ModelHierarchyEntry { Model = "gpt-4o-mini", APIName = LLMApiEnum.OpenAIChatCompletions }
                ]
            }
        };

        var parsed = new TokenomicsSettings();
        Assert.IsTrue(parsed.TryParse(source.ToString()));
        Assert.AreEqual(1250, parsed.DelayDuration);
        Assert.AreEqual(1.1m, parsed.ModelCostPerToken["gpt-4o"].Input);
        Assert.AreEqual(0.2m, parsed.ModelCostPerToken["gpt-4o"].CachedInput);
        Assert.AreEqual(3.3m, parsed.ModelCostPerToken["gpt-4o"].Output);
        CollectionAssert.AreEqual(
            new[] { "gpt-4o", "gpt-4o", "gpt-4o-mini" },
            parsed.ModelHierarchy["gpt"].Select(entry => entry.Model).ToArray());
        CollectionAssert.AreEqual(
            new[] { LLMApiEnum.OpenAIResponses, LLMApiEnum.OpenAIChatCompletions, LLMApiEnum.OpenAIChatCompletions },
            parsed.ModelHierarchy["gpt"].Select(entry => entry.APIName).ToArray());
        Assert.AreEqual(source.ToString(), parsed.ToString());
    }

    [TestMethod]
    public void Settings_HierarchyPairs_PreserveEscapedNamesAndRollbackInvalidEntries() {
        var settings = new TokenomicsSettings();
        Assert.IsTrue(settings.TryParse("DefaultModelAPI=openai-responses;" +
            "ModelHostOptions=model=host=Enabled:true|Api:openai-responses:false:false;" +
            "ModelHierarchy=model: [model%7Cone|openai-responses, model-two|]"));
        Assert.AreEqual(LLMApiEnum.OpenAIResponses, settings.DefaultModelAPI);
        Assert.IsTrue(settings.ModelHostOptions["model"]["host"].APIs.ContainsKey(LLMApiEnum.OpenAIResponses));
        Assert.AreEqual("model|one", settings.ModelHierarchy["model"][0].Model);
        Assert.AreEqual(LLMApiEnum.OpenAIResponses, settings.ModelHierarchy["model"][0].APIName);
        Assert.AreEqual(LLMApiEnum.Unknown, settings.ModelHierarchy["model"][1].APIName);
        var canonical = settings.ToString();
        StringAssert.Contains(canonical, "DefaultModelAPI=OpenAI%20Responses");
        Assert.IsTrue(settings.TryParse("DefaultModelAPI=unknown-api;" +
            "ModelHostOptions=model=host=Enabled:false|Api:unknown-api:false:false;" +
            "ModelHierarchy=model: [model%7Cone|API%2Cone%7Ctwo]"));
        CollectionAssert.AreEquivalent(new[] { "DefaultModelAPI", "ModelHostOptions", "ModelHierarchy" },
            settings.IgnoredFields.ToArray());
        Assert.AreEqual(canonical, settings.ToString());
        Assert.IsTrue(settings.TryParse("ModelHostOptions=model=host=Enabled:false|Api:openai-responses:false:false|Api:OpenAI%20Responses:false:false"));
        CollectionAssert.Contains(settings.IgnoredFields.ToArray(), nameof(TokenomicsSettings.ModelHostOptions));
        Assert.AreEqual(canonical, settings.ToString());
        Assert.IsTrue(settings.TryParse("ModelHierarchy=model: [changed|API, invalid|API|extra]"));
        CollectionAssert.Contains(settings.IgnoredFields.ToArray(), nameof(TokenomicsSettings.ModelHierarchy));
        Assert.AreEqual(canonical, settings.ToString());
    }

    [TestMethod]
    public void Settings_DelayDuration_ParsesSuffixesAndClock() {
        var milliseconds = new TokenomicsSettings();
        Assert.IsTrue(milliseconds.TryParse("DelayDuration=1500ms"));
        Assert.AreEqual(1500, milliseconds.DelayDuration);

        var seconds = new TokenomicsSettings();
        Assert.IsTrue(seconds.TryParse("DelayDuration=2s"));
        Assert.AreEqual(2000, seconds.DelayDuration);

        var clock = new TokenomicsSettings();
        Assert.IsTrue(clock.TryParse("DelayDuration=01:02:003"));
        Assert.AreEqual(62003, clock.DelayDuration);
    }

    [TestMethod]
    public void Settings_LegacyModelCost_TreatsScalarAsOutputPrice() {
        var parsed = new TokenomicsSettings();
        Assert.IsTrue(parsed.TryParse("ModelCostPerToken.gpt-4o=5"));
        Assert.AreEqual(0m, parsed.ModelCostPerToken["gpt-4o"].Input);
        Assert.AreEqual(0m, parsed.ModelCostPerToken["gpt-4o"].CachedInput);
        Assert.AreEqual(5m, parsed.ModelCostPerToken["gpt-4o"].Output);
    }

    [TestMethod]
    public async Task LivePipeline_SkipsMalformedSummaries_AndAggregatesValidRecordsAcrossBatches() {
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var live = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse([]), store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        using var reader = new EventHubReader(new EventHubMonitorStore(), new ProxyMetricsCatalog(),
            Options.Create(new EventHubMonitorOptions()), NullLogger<EventHubReader>.Instance, live);
        Assert.IsTrue(store.GetSnapshot().IsSampleData, "Unconfigured readers must not disable sample data.");
        live.BeginLive();
        await live.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        var initial = store.GetSnapshot();
        Assert.IsFalse(initial.IsSampleData);
        Assert.AreEqual("0", Metric(store, "Total Requests"));
        var invalid = new[] {
            "not json", "[]",
            "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"bad\",\"RecordKind\":\"unknown\"}",
            "{\"Type\":\"S7P-Tokenomics\",\"RecordKind\":\"RequestOutcome\",\"Status\":\"200\"}",
            "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"bad\",\"SchemaVersion\":\"1\"}",
            "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"bad\",\"RecordKind\":\"PolicyDecision\"}",
            "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"bad\",\"MID\":\"duplicate\",\"RecordKind\":\"PolicyDecision\",\"PolicyAction\":\"Throttle\"}",
            Event("bad", "RequestOutcome", input: "-1"), Event("bad", "RequestOutcome", cached: "101"),
            Event("bad", "RequestOutcome", status: "OK"), Event("bad", "RequestOutcome", timestamp: "bad"),
            Event("bad", "RequestOutcome").Replace("\"RecordKind\"", "\"recordKind\"", StringComparison.Ordinal),
            Event("bad", "RequestOutcome").Replace("\"Type\"", "\"TYPE\"", StringComparison.Ordinal),
            Event("bad", "RequestOutcome").Replace("\"UserId\":\"user\"", "\"UserId\":{}", StringComparison.Ordinal)
        };
        var pipeline = typeof(EventHubReader).GetMethod("RunPipeline", BindingFlags.Instance | BindingFlags.NonPublic)!;
        pipeline.Invoke(reader, [invalid, "test partition"]);
        Assert.AreSame(initial, store.GetSnapshot());
        pipeline.Invoke(reader, [new[] {
            "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"ordinary\",\"Status\":\"403\"}",
            "{\"Type\":\"other\",\"MID\":\"unrelated\"}",
            Event("same", "PolicyDecision", action: "Throttle"),
            Event("same", "RequestOutcome", status: "429")
        }, "test partition 0"]);
        Assert.AreSame(initial, store.GetSnapshot(), "Live ingestion must not rebuild snapshots for each event.");
        clock.AdvanceSecond();
        await WaitUntil(() => Metric(store, "Total Requests") == "1");
        var first = store.GetSnapshot();
        Assert.AreEqual("1", Metric(store, "Total Requests"));
        Assert.AreEqual("1", Metric(store, "Policy Actions"));
        Assert.AreEqual("1", Metric(store, "429 Throttles"));
        Assert.AreEqual("0.0%", Metric(store, "Success Rate"));
        pipeline.Invoke(reader, [new[] {
            Event("same", "PolicyDecision", action: "Throttle"),
            Event("same", "RequestOutcome", status: "429"),
            Event("successful", "RequestOutcome", model: "requested", effectiveModel: "effective")
        }, "test partition 1"]);
        clock.AdvanceSecond();
        await WaitUntil(() => Metric(store, "Total Requests") == "2");
        var snapshot = store.GetSnapshot();
        Assert.AreEqual("2", Metric(store, "Total Requests"));
        Assert.AreEqual("1", Metric(store, "Policy Actions"));
        Assert.AreEqual("1", Metric(store, "429 Throttles"));
        Assert.AreEqual("50.0%", Metric(store, "Success Rate"));
        Assert.AreEqual("240", snapshot.TotalTokens);
        Assert.AreEqual(150.0, snapshot.Trend.Sum(point => point.InputNet));
        Assert.AreEqual(50.0, snapshot.Trend.Sum(point => point.Cached));
        Assert.AreEqual(40.0, snapshot.Trend.Sum(point => point.Output));
        Assert.AreEqual("120", snapshot.Models.Single(model => model.Name == "effective").Tokens);
        Assert.AreEqual("0", snapshot.Models.Single(model => model.Name == "requested").Tokens);
        Assert.AreEqual("Unavailable", Metric(store, "Total Spend (USD)"));
        StringAssert.Contains(snapshot.SnapshotLabel, "Event Hub");
        CollectionAssert.AreEqual(new[] { "Retained events" }, snapshot.TimePeriods.ToArray());
        Assert.AreEqual("120", first.TotalTokens, "Published snapshots must remain immutable.");
        Assert.AreEqual("0", initial.TotalTokens);
        clock.AdvanceSecond();
        await Task.Delay(20);
        Assert.AreSame(snapshot, store.GetSnapshot(), "Idle ticks must not republish unchanged snapshots.");
        await live.StopAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task LiveReader_LocalImportFeedsTokenomicsWithLiveConsumptionDisabled() {
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var live = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse([]), store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        using var reader = new EventHubReader(new EventHubMonitorStore(), new ProxyMetricsCatalog(),
            Options.Create(new EventHubMonitorOptions {
                EventHubEnabled = false,
                LocalFilePath = WriteFile(Event("imported", "RequestOutcome") + "\n" + Event("imported", "PolicyDecision"))
            }), NullLogger<EventHubReader>.Instance, live);
        await live.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        await reader.StartAsync(CancellationToken.None);
        await reader.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        await reader.StopAsync(CancellationToken.None);
        clock.AdvanceSecond();
        await WaitUntil(() => Metric(store, "Total Requests") == "1");
        Assert.IsFalse(store.GetSnapshot().IsSampleData);
        Assert.AreEqual("120", store.GetSnapshot().TotalTokens);
        Assert.AreEqual("1", Metric(store, "Total Requests"));
        Assert.AreEqual("1", Metric(store, "Policy Actions"));
        await live.StopAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task LiveAggregation_SerializesConcurrentPartitions_AndBoundsRetention() {
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var live = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse([]), store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        live.BeginLive();
        await live.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        var options = TokenomicsReplayOptions.Parse(["--run", "events",
            WriteFile(string.Join("\n", Enumerable.Range(0, 10_001).Select(index =>
                Event($"request-{index}", "RequestOutcome", user: $"user-{index}"))))]);
        var records = options.Events.Select(fields => new ParsedEventRecord("", fields)).ToArray();
        await Task.WhenAll(Enumerable.Range(0, 10).Select(index => Task.Run(() =>
            live.PublishRecords(records.Skip(index * 10).Take(10).ToArray()))));
        clock.AdvanceSecond();
        await WaitUntil(() => Metric(store, "Total Requests") == "100");
        Assert.AreEqual("100", Metric(store, "Total Requests"));
        Assert.AreEqual("12,000", store.GetSnapshot().TotalTokens);
        live.PublishRecords(records);
        clock.AdvanceSecond();
        await WaitUntil(() => Metric(store, "Total Requests") == "10,000");
        var snapshot = store.GetSnapshot();
        Assert.AreEqual("10,000", Metric(store, "Total Requests"));
        Assert.AreEqual("1,200,000", snapshot.TotalTokens);
        Assert.AreEqual(10_000, snapshot.Users.Length);
        StringAssert.Contains(snapshot.SnapshotLabel, "latest 10,000 retained");
        live.PublishRecords([new ParsedEventRecord("", options.Events[0])]);
        clock.AdvanceSecond();
        await WaitUntil(() => !ReferenceEquals(snapshot, store.GetSnapshot()));
        Assert.AreEqual("10,000", Metric(store, "Total Requests"));
        Assert.AreEqual("1,200,000", store.GetSnapshot().TotalTokens);
        await live.StopAsync(CancellationToken.None);
    }

    [TestMethod]
    public void FileReplay_IgnoresLivePublication_AndKeepsItsOwnSnapshot() {
        using var store = new TokenomicsDashboardStore();
        var options = TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(Event("replay", "RequestOutcome"))]);
        using var replay = new TokenomicsEventReplay(options, store, NullLogger<TokenomicsEventReplay>.Instance);
        var initial = store.GetSnapshot();
        replay.BeginLive();
        replay.PublishRecords([new ParsedEventRecord("", options.Events[0])]);
        Assert.AreSame(initial, store.GetSnapshot());
        StringAssert.Contains(initial.SnapshotLabel, "Local replay");
    }

    [TestMethod]
    public void FileValidation_RejectsMissingAndMalformedFilesBeforeAnyReplay() {
        var missing = Assert.ThrowsException<ArgumentException>(() =>
            TokenomicsReplayOptions.Parse(["--run", "events", Path.Combine(_directory, "missing.ndjson")]));
        StringAssert.Contains(missing.Message, "Cannot read replay file");
        foreach (var bad in new[] {
            "not json", "[]", "{}", "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"a\",\"RecordKind\":\"other\"}",
            Event("a", "RequestOutcome", input: "-1"), Event("a", "RequestOutcome", cached: "101"),
            Event("a", "RequestOutcome", status: "OK"), Event("a", "RequestOutcome", timestamp: "bad"),
            "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"a\",\"RecordKind\":\"PolicyDecision\"}",
            "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"a\",\"SchemaVersion\":\"1\"}",
            "{\"Type\":\"S7P-Tokenomics\",\"MID\":\"a\",\"RecordKind\":\"\"}",
            "{\"Type\":\"S7P-Tokenomics\",\"RecordKind\":\"RequestOutcome\",\"Status\":\"200\"}"
        }) {
            var file = WriteFile(Event("valid", "RequestOutcome") + "\n" + bad);
            var error = Assert.ThrowsException<FormatException>(() => TokenomicsReplayOptions.Parse(["--run", "events", file]));
            StringAssert.Contains(error.Message, "line 2");
            StringAssert.Contains(error.Message, file);
        }
    }

    [TestMethod]
    public async Task Startup_InvalidArgumentsAndFilesExitWithUsefulErrors() {
        foreach (var args in new[] {
            new[] { "--run", "events" },
            new[] { "--uionly", "--run", "events", Path.Combine(_directory, "missing.ndjson") },
            new[] { "--run", "events", WriteFile("broken json") }
        }) {
            var start = new ProcessStartInfo("dotnet") {
                RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false
            };
            start.ArgumentList.Add(typeof(TokenomicsEventReplay).Assembly.Location);
            foreach (var argument in args) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(1, process.ExitCode);
            StringAssert.Contains((await error).ToLowerInvariant(), "replay");
            Assert.IsFalse((await output).Contains("Now listening", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task Startup_UiOnlyReplay_RendersFinalDataWithoutSyntheticOrInvalidQuotaWidths() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var assembly = typeof(TokenomicsEventReplay).Assembly.Location;
        var start = new ProcessStartInfo("dotnet") {
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false
        };
        foreach (var argument in new[] { assembly, "--uionly", "--run", "events",
            WriteFile(Event("rendered", "RequestOutcome")), "--urls", $"http://127.0.0.1:{port}" }) {
            start.ArgumentList.Add(argument);
        }
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["CompanionApp__History__Mode"] = "Disk";
        start.Environment["CompanionApp__Conversations__Mode"] = "Disk";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            string html = "";
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(20) && !process.HasExited) {
                try {
                    html = await client.GetStringAsync($"http://127.0.0.1:{port}/tokenomics");
                    if (html.Contains("1/1 events", StringComparison.Ordinal)) break;
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
                await Task.Delay(100);
            }
            StringAssert.Contains(html, "1/1 events");
            StringAssert.Contains(html, "EOF");
            StringAssert.Contains(html, "120");
            StringAssert.Contains(html, "no price data");
            Assert.IsFalse(html.Contains("Sample data", StringComparison.Ordinal));
            Assert.IsFalse(html.Contains("vs. previous period", StringComparison.Ordinal));
            Assert.IsFalse(html.Contains("width: Unavailable", StringComparison.Ordinal));
            Assert.IsFalse(html.Contains("Increasing usage trend", StringComparison.Ordinal));
        }
        finally {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        StringAssert.Contains(await output, "UI-only mode");
        Assert.IsFalse((await error).Contains("Unhandled exception", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Replay_PublishesTenEachSecond_StopsAtEof_AndRetainsImmutableFinalSnapshot() {
        var options = TokenomicsReplayOptions.Parse(["--run", "events",
            WriteFile(string.Join("\n", Enumerable.Range(0, 23).Select(index => Event($"request-{index}", "RequestOutcome"))))]);
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var replay = new TokenomicsEventReplay(options, store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        var initial = store.GetSnapshot();
        Assert.IsFalse(initial.IsSampleData);
        Assert.IsTrue(initial.Users.IsEmpty);
        Assert.IsTrue(initial.Trend.IsEmpty);
        Assert.IsTrue(initial.Models.IsEmpty);
        Assert.IsTrue(initial.Reports.IsEmpty);
        Assert.IsTrue(initial.TenantSpend.IsEmpty);
        Assert.IsTrue(initial.Quotas.IsEmpty);
        await replay.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        Assert.AreSame(initial, store.GetSnapshot(), "No events before the first one-second tick.");
        clock.AdvanceSecond();
        await WaitUntil(() => Metric(store, "Total Requests") == "10");
        var first = store.GetSnapshot();
        Assert.AreEqual("1,200", first.TotalTokens);
        clock.AdvanceSecond();
        await WaitUntil(() => Metric(store, "Total Requests") == "20");
        clock.AdvanceSecond();
        await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        var final = store.GetSnapshot();
        StringAssert.Contains(final.SnapshotLabel, "23/23 events · EOF");
        Assert.AreEqual("2,760", final.TotalTokens);
        Assert.AreEqual("10", first.Metrics.Single(metric => metric.Name == "Total Requests").Value);
        Assert.AreEqual(0, initial.Trend.Length);
        clock.AdvanceSecond();
        await Task.Delay(1100);
        Assert.AreSame(final, store.GetSnapshot(), "EOF must neither loop nor restart synthetic updates.");
        await replay.StopAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task OrdinaryTokenomicsLogs_ConsumeCadenceWithoutContributingToAggregation() {
        var ordinary = JsonSerializer.Serialize(new Dictionary<string, string> {
            ["Type"] = "S7P-Tokenomics", ["MID"] = "rejected", ["Status"] = "403",
            ["Error"] = "Request Rejected", ["UserId"] = "ordinary-user", ["Tenant"] = "ordinary-tenant",
            ["RequestedModel"] = "ordinary-model", ["InputTokens"] = "999", ["TimestampUtc"] = "not-a-summary-timestamp"
        });
        var records = Enumerable.Repeat(ordinary, 9)
            .Append("{\"Type\":\"S7P-Tokenomics\",\"Status\":\"403\",\"Error\":\"Request Rejected\"}")
            .Append(Event("outcome", "RequestOutcome"))
            .Append(Event("decision", "PolicyDecision"));
        var options = TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(string.Join("\n", records))]);
        Assert.AreEqual(12, options.Events.Length);
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var replay = new TokenomicsEventReplay(options, store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        await replay.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        clock.AdvanceSecond();
        await WaitUntil(() => store.GetSnapshot().SnapshotLabel.Contains("10/12 events", StringComparison.Ordinal));
        var first = store.GetSnapshot();
        Assert.AreEqual("0", first.TotalTokens);
        Assert.AreEqual("0", Metric(store, "Total Requests"));
        Assert.AreEqual("0", Metric(store, "Policy Actions"));
        Assert.IsTrue(first.Users.IsEmpty && first.Models.IsEmpty && first.Trend.IsEmpty);
        Assert.IsFalse(replay.ExecuteTask!.IsCompleted);
        clock.AdvanceSecond();
        await replay.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
        var final = store.GetSnapshot();
        StringAssert.Contains(final.SnapshotLabel, "12/12 events · EOF");
        Assert.AreEqual("120", final.TotalTokens);
        Assert.AreEqual("2", Metric(store, "Total Requests"));
        Assert.AreEqual("100.0%", Metric(store, "Success Rate"));
        Assert.AreEqual("1", Metric(store, "Policy Actions"));
        Assert.AreEqual("1", Metric(store, "429 Throttles"));
        Assert.AreEqual(1, final.Users.Length);
        Assert.AreEqual(1, final.Models.Length);
        Assert.IsFalse(final.Tenants.Contains("ordinary-tenant"));
    }

    [TestMethod]
    public async Task Cancellation_BeforeFirstTickAndBetweenBatches_IsNotFaulted() {
        foreach (var submitFirstBatch in new[] { false, true }) {
            var options = TokenomicsReplayOptions.Parse(["--run", "events",
                WriteFile(string.Join("\n", Enumerable.Range(0, 15).Select(index => Event(index.ToString(), "RequestOutcome"))))]);
            using var store = new TokenomicsDashboardStore();
            var clock = new ReplayClock();
            using var replay = new TokenomicsEventReplay(options, store, NullLogger<TokenomicsEventReplay>.Instance, clock);
            await replay.StartAsync(CancellationToken.None);
            await WaitUntil(() => clock.HasTimer);
            if (submitFirstBatch) {
                clock.AdvanceSecond();
                await WaitUntil(() => Metric(store, "Total Requests") == "10");
            }
            var last = store.GetSnapshot();
            await replay.StopAsync(CancellationToken.None);
            Assert.IsTrue(replay.ExecuteTask!.IsCompletedSuccessfully);
            clock.AdvanceSecond();
            Assert.AreSame(last, store.GetSnapshot());
            Assert.IsFalse(last.IsSampleData);
        }
    }

    [TestMethod]
    public async Task ProductionSample_950OutcomesAnd50Decisions_HasNoInventedUsageOrPrices() {
        string[] models = ["gpt-4o", "gpt-4o-mini", "gpt-5", "gpt-5-mini"];
        var actions = Enum.GetValues<TokenActionEnum>();
        var records = Enumerable.Range(0, 1000).Select(index => {
            var summary = new TokenomicsSummaryEvent($"request-{index}", 1, $"user-{index % 20}",
                $"tenant-{index % 4}", models[index % 4], models[index % 4], 2, "sample", actions[index % actions.Length]);
            if (index < 950) {
                summary.PrepForFinalStats(HttpStatusCode.OK, TimeSpan.FromMilliseconds(100), "backend",
                    models[index % 4], 1, 1, new LLMStats { UsageAvailable = true, InputTokens = 100, CachedTokens = 25, OutputTokens = 20 });
            }
            else if (actions[index % actions.Length] == TokenActionEnum.Throttle) {
                summary.SetLocalStatus(429);
            }
            return ProxyEvent.ConvertToJson(summary, new Dictionary<string, string> {
                ["MID"] = summary.MID!, ["Type"] = "S7P-Tokenomics",
                ["Status"] = ((int)summary.Status).ToString(CultureInfo.InvariantCulture)
            });
        }).ToArray();
        var options = TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(string.Join("\n", records))]);
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var replay = new TokenomicsEventReplay(options, store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        await replay.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        for (var batch = 1; batch <= 100; batch++) {
            clock.AdvanceSecond();
            await WaitUntil(() => store.GetSnapshot().SnapshotLabel.Contains($"{batch * 10}/1000 events", StringComparison.Ordinal));
        }
        await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        var snapshot = store.GetSnapshot();
        Assert.AreEqual("114,000", snapshot.TotalTokens);
        Assert.AreEqual("1,000", Metric(store, "Total Requests"));
        Assert.AreEqual("100.0%", Metric(store, "Success Rate"));
        Assert.AreEqual(Enumerable.Range(950, 50).Count(index =>
            actions[index % actions.Length] is not (TokenActionEnum.Bypass or TokenActionEnum.None)).ToString(),
            Metric(store, "Policy Actions"));
        Assert.AreEqual(Enumerable.Range(950, 50).Count(index => actions[index % actions.Length] == TokenActionEnum.Throttle).ToString(), Metric(store, "429 Throttles"));
        Assert.AreEqual(20, snapshot.Users.Length);
        Assert.AreEqual(5, snapshot.Tenants.Length);
        Assert.AreEqual(4, snapshot.Models.Length);
        Assert.AreEqual(950 * 75, snapshot.Trend.Sum(point => point.InputNet));
        Assert.AreEqual(950 * 25, snapshot.Trend.Sum(point => point.Cached));
        Assert.AreEqual(950 * 20, snapshot.Trend.Sum(point => point.Output));
        Assert.IsTrue(snapshot.Metrics.All(metric => metric.Change == ""));
        Assert.AreEqual("Unavailable", Metric(store, "Total Spend (USD)"));
        Assert.IsTrue(snapshot.Users.All(user => user.Spend == "Unavailable" && user.Quota == "Unavailable" && user.Sparkline == ""));
        Assert.IsTrue(snapshot.SpendLine.IsEmpty);
        Assert.IsTrue(snapshot.SpendAxisTicks.IsEmpty);
        Assert.IsTrue(snapshot.TenantSpend.IsEmpty);
        Assert.IsTrue(snapshot.Quotas.IsEmpty);
        Assert.IsFalse(snapshot.ModelGradient.Contains("NaN", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ModelSubstitution_ShowsRequestedAndEffectiveModels_AndZeroUsageIsSafe() {
        var records = new[] {
            Event("routed", "RequestOutcome", model: "requested", effectiveModel: "effective"),
            Event("zero", "RequestOutcome", input: "0", cached: "0", model: "zero-model", output: "0")
        };
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var replay = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(string.Join("\n", records))]),
            store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        await replay.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        clock.AdvanceSecond();
        await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        var snapshot = store.GetSnapshot();
        Assert.AreEqual("0", snapshot.Models.Single(model => model.Name == "requested").Tokens);
        Assert.AreEqual("120", snapshot.Models.Single(model => model.Name == "effective").Tokens);
        Assert.AreEqual("0.0%", snapshot.Models.Single(model => model.Name == "zero-model").Share);
        Assert.AreEqual("100.0%", Metric(store, "Success Rate"));
        Assert.IsTrue(snapshot.TokenAxisMaximum > 0);
    }

    [TestMethod]
    public async Task DecisionsAndOutcomes_SharingMid_DoNotDoubleCountRequestsOrThrottles() {
        var records = new[] {
            Event("same", "PolicyDecision", action: "Throttle"),
            Event("same", "RequestOutcome", status: "429"),
            Event("same", "RequestOutcome", status: "429"),
            Event("decision-only", "PolicyDecision", action: "Bypass", user: "only-user", tenant: "only-tenant", model: "only-model"),
            Event("decision-only", "RequestOutcome", status: "200", action: "Bypass", user: "only-user", tenant: "only-tenant", model: "only-model")
        };
        foreach (var index in new[] { 1, 3 }) {
            var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(records[index])!;
            fields["Workload"] = fields["Tenant"];
            fields.Remove("Tenant");
            if (index == 1) fields["Tenant"] = "ignored-legacy";
            records[index] = JsonSerializer.Serialize(fields);
        }
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var replay = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(string.Join("\n", records))]),
            store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        await replay.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        clock.AdvanceSecond();
        await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        var snapshot = store.GetSnapshot();
        Assert.AreEqual("2", Metric(store, "Total Requests"));
        Assert.AreEqual("50.0%", Metric(store, "Success Rate"));
        Assert.AreEqual("1", Metric(store, "Policy Actions"));
        Assert.AreEqual("1", Metric(store, "429 Throttles"));
        Assert.AreEqual("120", snapshot.TotalTokens);
        Assert.IsTrue(snapshot.Users.Any(user => user.Name == "only-user" && user.Total == "0"));
        Assert.IsTrue(snapshot.Tenants.Contains("only-tenant"));
        Assert.IsTrue(snapshot.Models.Any(model => model.Name == "only-model" && model.Share == "0.0%"));
        Assert.IsFalse(snapshot.Tenants.Contains("ignored-legacy"));
        Assert.IsTrue(snapshot.RoutingEvents.All(fields => fields.ContainsKey("Workload")));
        Assert.IsTrue(snapshot.PolicyDecisions.All(fields => fields.ContainsKey("Workload")));
        var filtered = store.GetSnapshot(TokenomicsPeriod.Monthly, tenantFilter: "tenant");
        Assert.AreEqual(1, filtered.PolicyDecisions.Length);
        Assert.IsFalse(filtered.RoutingEvents.IsEmpty);
        Assert.IsTrue(filtered.RoutingEvents.All(fields => fields["Workload"] == "tenant"));
    }

    [TestMethod]
    public async Task EmptyAndDecisionOnlyReplay_HavePositiveAxisAndNoSampleFallback() {
        foreach (var content in new[] { "", Event("only", "PolicyDecision"), Event("zero", "RequestOutcome", input: "0", cached: "0", output: "0") }) {
            using var store = new TokenomicsDashboardStore();
            var clock = new ReplayClock();
            using var replay = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(content)]),
                store, NullLogger<TokenomicsEventReplay>.Instance, clock);
            await replay.StartAsync(CancellationToken.None);
            if (content.Length > 0) {
                await WaitUntil(() => clock.HasTimer);
                clock.AdvanceSecond();
            }
            await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
            var snapshot = store.GetSnapshot();
            Assert.AreEqual("0", snapshot.TotalTokens);
            Assert.IsTrue(snapshot.TokenAxisMaximum > 0 && double.IsFinite(snapshot.TokenAxisMaximum));
            Assert.AreEqual(content.Contains("RequestOutcome", StringComparison.Ordinal) ? "100.0%" : "Unavailable", Metric(store, "Success Rate"));
            Assert.IsFalse(snapshot.IsSampleData);
            Assert.IsTrue(snapshot.Trend.All(point => point.InputNet + point.Cached + point.Output == 0));
            Assert.IsTrue(snapshot.Reports.IsEmpty);
            Assert.IsFalse(snapshot.ModelGradient.Contains("NaN", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    [DataRow(TokenomicsPeriod.Hourly, 60)]
    [DataRow(TokenomicsPeriod.Daily, 24)]
    [DataRow(TokenomicsPeriod.Monthly, 31)]
    public async Task TrendBuckets_DistinguishEmptyFuturePartialUnknownAndCompleteBuckets(TokenomicsPeriod period, int columns) {
        var culture = CultureInfo.InvariantCulture;
        string At(int slot) => period switch {
            TokenomicsPeriod.Hourly => FormattableString.Invariant($"2026-01-01T10:{slot:00}:30Z"),
            TokenomicsPeriod.Daily => FormattableString.Invariant($"2026-01-01T{slot:00}:15:00Z"),
            _ => FormattableString.Invariant($"2026-01-{slot:00}T06:00:00Z")
        };
        string Label(int slot) => period == TokenomicsPeriod.Monthly ? slot.ToString(culture) : slot.ToString("00", culture);
        int Index(int slot) => period == TokenomicsPeriod.Monthly ? slot - 1 : slot;
        var records = new[] {
            Event("complete", "RequestOutcome", timestamp: At(5)),
            Event("partial-known", "RequestOutcome", timestamp: At(7)),
            UnknownUsageEvent("partial-unknown", At(7)),
            UnknownUsageEvent("unknown-only", At(9)),
            Event("latest", "RequestOutcome", timestamp: At(20))
        };
        using var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        using var replay = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(string.Join("\n", records))]),
            store, NullLogger<TokenomicsEventReplay>.Instance, clock);
        await replay.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        clock.AdvanceSecond();
        await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        var snapshot = store.GetSnapshot(period);
        double Known((string Date, double InputNet, double Cached, double Output) point) => point.InputNet + point.Cached + point.Output;
        Assert.AreEqual(columns, snapshot.Trend.Length);
        CollectionAssert.AreEquivalent(new[] { Label(7), Label(9) }, snapshot.UnknownUsageBuckets.ToArray(),
            "Only buckets with unknown-usage outcomes are flagged; empty and future buckets are not.");
        Assert.AreEqual((1, 2), snapshot.UnknownUsageCounts[Label(7)]);
        Assert.AreEqual((1, 1), snapshot.UnknownUsageCounts[Label(9)]);
        Assert.AreEqual(120, Known(snapshot.Trend[Index(7)]), "A partial bucket keeps its known tokens.");
        Assert.AreEqual(0, Known(snapshot.Trend[Index(9)]));
        Assert.AreEqual(0, Known(snapshot.Trend[Index(6)]));
        Assert.AreEqual(0, Known(snapshot.Trend[Index(22)]));
        CollectionAssert.AreEqual(new[] { "150", "100", "50", "0" }, snapshot.TokenAxisTicks.ToArray());
        Assert.AreEqual(150, snapshot.TokenAxisMaximum);
        Assert.AreEqual("", snapshot.TokenAxisEmptyState);
        Assert.AreEqual("360 (partial)", snapshot.TotalTokens);
        Assert.AreEqual("3 of 5 outcomes have complete usage; unknown/partial usage is not zero.", snapshot.UsageCoverage);

        var priced = (TokenomicsDashboardSnapshot)typeof(TokenomicsEventReplay)
            .GetMethod("CreateSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(replay, [period, DateTimeOffset.Parse(At(20), culture), new Dictionary<string, ModelTokenPricing> {
                ["model"] = new() { Input = 1m, CachedInput = 0.1m, Output = 2m }
            }, null])!;
        int X(int slot) => (int)Math.Round((Index(slot) + 0.5) * 800 / columns);
        var segments = priced.SpendSegments.Select(segment => segment.Select(point => point.X).ToArray()).ToArray();
        Assert.AreEqual(3, segments.Length, "Spend breaks only at the two unknown-usage buckets and ends before future buckets.");
        CollectionAssert.AreEqual(Enumerable.Range(period == TokenomicsPeriod.Monthly ? 1 : 0, period == TokenomicsPeriod.Monthly ? 6 : 7).Select(X).ToArray(), segments[0]);
        CollectionAssert.AreEqual(new[] { X(8) }, segments[1]);
        CollectionAssert.AreEqual(Enumerable.Range(10, 11).Select(X).ToArray(), segments[2]);
        Assert.AreEqual(155, priced.SpendSegments[0].Single(point => point.X == X(6)).Y, "An empty past bucket is known zero spend.");
        Assert.AreEqual(5, priced.SpendSegments[0].Single(point => point.X == X(5)).Y);
        CollectionAssert.AreEqual(priced.SpendSegments.SelectMany(segment => segment).ToArray(), priced.SpendLine.ToArray());
        Assert.IsFalse(priced.ConnectSpendPoints);
        Assert.AreEqual(priced.TokenAxisTicks.Length, priced.SpendAxisTicks.Length, "Both axes share the same gridlines.");

        foreach (var tab in new[] { "overview", "tokens" }) {
            var rendered = RenderQuotaBudgetWidget(priced, tab);
            Assert.AreEqual(2, Count(rendered, "class=\"trend-unknown\""), tab);
            Assert.AreEqual(3, Count(rendered, "class=\"trend-bar\""), $"{tab}: empty, future and all-unknown buckets draw no bar.");
            StringAssert.Contains(rendered, "title=\"1 of 2 outcomes have unknown usage\"");
            StringAssert.Contains(rendered, "title=\"1 of 1 outcomes have unknown usage\"");
            Assert.IsFalse(rendered.Contains("[Unknown]", StringComparison.Ordinal), $"{tab}: the old wide text marker is gone.");
            foreach (var tick in new[] { "150", "100", "50", "0" }) StringAssert.Contains(rendered, $"[{tick}]");
            StringAssert.Contains(rendered, "--trend-grid-steps: 3", $"{tab}: gridlines follow the four token ticks.");
        }
        Assert.AreEqual(2, Count(RenderQuotaBudgetWidget(priced, "overview"), "<polyline"), "Single-point runs draw a marker only.");
        Assert.AreEqual(2, Count(RenderQuotaBudgetWidget(priced, "spend"), "<polyline"));
    }

    [TestMethod]
    public async Task TrendBuckets_WithoutKnownUsage_ShowIndicatorsAndEmptyStateInsteadOfZeroTicks() {
        var cases = new[] {
            (Records: new[] { UnknownUsageEvent("a", "2026-01-01T10:05:00Z"), UnknownUsageEvent("b", "2026-01-01T10:09:00Z") },
                State: "No known token usage in this window", Unknown: 2, Total: "Unknown"),
            (Records: new[] { Event("zero", "RequestOutcome", input: "0", cached: "0", output: "0", timestamp: "2026-01-01T10:05:00Z") },
                State: "No tokens recorded in this window", Unknown: 0, Total: "0")
        };
        foreach (var testCase in cases) {
            using var store = new TokenomicsDashboardStore();
            var clock = new ReplayClock();
            using var replay = new TokenomicsEventReplay(
                TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(string.Join("\n", testCase.Records))]),
                store, NullLogger<TokenomicsEventReplay>.Instance, clock);
            await replay.StartAsync(CancellationToken.None);
            await WaitUntil(() => clock.HasTimer);
            clock.AdvanceSecond();
            await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

            var snapshot = store.GetSnapshot(TokenomicsPeriod.Hourly);
            Assert.IsTrue(snapshot.TokenAxisTicks.IsEmpty, testCase.State);
            Assert.AreEqual(testCase.State, snapshot.TokenAxisEmptyState);
            Assert.AreEqual(1, snapshot.TokenAxisMaximum);
            Assert.AreEqual(testCase.Unknown, snapshot.UnknownUsageBuckets.Count);
            Assert.AreEqual(testCase.Total, snapshot.TotalTokens, "Unknown usage is never reported as zero.");
            foreach (var tab in new[] { "overview", "tokens" }) {
                var rendered = RenderQuotaBudgetWidget(snapshot, tab);
                Assert.AreEqual(testCase.Unknown, Count(rendered, "class=\"trend-unknown\""), tab);
                Assert.AreEqual(0, Count(rendered, "class=\"trend-bar\""), tab);
                StringAssert.Contains(rendered, $"[{testCase.State}]");
            }
        }
    }

    [TestMethod]
    public void TokenAxis_UsesDistinctNiceStepsAndOmitsTicksWithoutKnownUsage() {
        void Check(double knownMaximum, double axisMaximum, params string[] ticks) {
            var axis = TokenomicsEventReplay.CreateTokenAxis(knownMaximum);
            Assert.AreEqual(axisMaximum, axis.Maximum, knownMaximum.ToString(CultureInfo.InvariantCulture));
            CollectionAssert.AreEqual(ticks, axis.Ticks.ToArray(), knownMaximum.ToString(CultureInfo.InvariantCulture));
        }
        Check(0, 1);
        Check(-5, 1);
        Check(double.NaN, 1);
        Check(1, 1, "1", "0");
        Check(3, 3, "3", "2", "1", "0");
        Check(7, 8, "8", "6", "4", "2", "0");
        Check(120, 150, "150", "100", "50", "0");
        Check(1_000, 1_000, "1K", "500", "0");
        Check(1_234_567, 1_500_000, "1.5M", "1M", "500K", "0");
        Check(8_000_000, 8_000_000, "8M", "6M", "4M", "2M", "0");
        Check(3_200_000_000, 4_000_000_000, "4B", "3B", "2B", "1B", "0");
        foreach (var maximum in Enumerable.Range(1, 2_000).Select(value => (double)value)
            .Concat(new[] { 12_345d, 99_999d, 250_001d, 7_654_321d, 987_654_321d })) {
            var axis = TokenomicsEventReplay.CreateTokenAxis(maximum);
            Assert.IsTrue(axis.Maximum >= maximum, $"{maximum}");
            Assert.IsTrue(axis.Ticks.Length is >= 2 and <= 5, $"{maximum}");
            Assert.AreEqual(axis.Ticks.Length, axis.Ticks.Distinct(StringComparer.Ordinal).Count(), $"{maximum}: {string.Join(",", axis.Ticks)}");
            Assert.AreEqual("0", axis.Ticks[^1]);
        }
    }

    [TestMethod]
    public async Task NormalStore_ContinuesOneSecondSyntheticUpdates() {
        using var store = new TokenomicsDashboardStore();
        var initial = store.GetSnapshot();
        await WaitUntil(() => !ReferenceEquals(initial, store.GetSnapshot()));
        Assert.IsTrue(store.GetSnapshot().IsSampleData);
        Assert.IsFalse(store.GetSnapshot().Users.IsEmpty);
    }

    [TestMethod]
    public async Task ModelLabels_UseOneResolverAndNameModelLessOutcomesByRoute() {
        const string noModel = "(no model) · Path_contoso";
        var (store, replay) = await ReplayAsync([
            Edited(Event("no-model", "RequestOutcome"), fields => {
                fields.Remove("RequestedModel");
                fields.Remove("EffectiveModel");
                fields["MatchedRoute"] = "Path_contoso";
            }),
            Edited(Event("model-field", "RequestOutcome", model: "requested-b"), fields => fields["Model"] = "model-b"),
            Edited(Event("decision", "PolicyDecision", action: "Reject", model: "requested-c"), fields => {
                fields["ModelBefore"] = "before-c";
                fields["ModelAfter"] = "after-c";
            })
        ]);
        using (store)
        using (replay) {
            var snapshot = store.GetSnapshot();
            Assert.AreEqual("120", snapshot.Models.Single(model => model.Name == noModel).Tokens);
            Assert.AreEqual("120", snapshot.Models.Single(model => model.Name == "model-b").Tokens, "Model wins over RequestedModel.");
            Assert.AreEqual("0", snapshot.Models.Single(model => model.Name == "requested-b").Tokens);
            Assert.IsFalse(snapshot.Models.Any(model => model.Name == "(unknown)"));
            Assert.IsTrue(snapshot.ModelFilters.Contains(noModel));
            Assert.AreEqual("after-c", snapshot.AtRiskRequests.Single().Model, "Decisions resolve ModelAfter first.");
            var filtered = store.GetSnapshot(TokenomicsPeriod.Monthly, modelFilter: noModel);
            Assert.AreEqual("no-model", filtered.RoutingEvents.Select(fields => fields["MID"]).Distinct().Single());
        }
        Assert.AreEqual("(no model)", TokenomicsModelResolver.Label(new Dictionary<string, string>()));
        Assert.AreEqual("after", TokenomicsModelResolver.Label(new Dictionary<string, string> {
            ["RecordKind"] = "PolicyDecision", ["ModelBefore"] = "before", ["ModelAfter"] = "after", ["EffectiveModel"] = "effective"
        }));
        Assert.AreEqual("effective", TokenomicsModelResolver.Label(new Dictionary<string, string> {
            ["RecordKind"] = "RequestOutcome", ["EffectiveModel"] = "effective", ["Model"] = "model", ["RequestedModel"] = "requested"
        }));
    }

    [TestMethod]
    public async Task Workloads_FallBackToNamedAppThenRouteWhenWorkloadAndTenantAreAbsent() {
        var named = Guid.NewGuid().ToString("D");
        var unnamed = Guid.NewGuid().ToString("D");
        var names = new ApplicationNames([new(named.ToUpperInvariant(), " Contoso Portal ")]);
        string Untenanted(string mid, Action<Dictionary<string, string>> edit) =>
            Edited(Event(mid, "RequestOutcome"), fields => { fields.Remove("Tenant"); fields.Remove("UserId"); edit(fields); });
        var (store, replay) = await ReplayAsync([
            Untenanted("named-app", fields => { fields["ValidatedCallerAppId"] = named; fields["MatchedRoute"] = "Path_contoso"; }),
            Untenanted("unnamed-app", fields => fields["ValidatedCallerAppId"] = unnamed),
            Untenanted("route-only", fields => fields["MatchedRoute"] = "Path_fabrikam"),
            Event("tenant-call", "RequestOutcome")
        ], names);
        using (store)
        using (replay) {
            var snapshot = store.GetSnapshot();
            CollectionAssert.AreEquivalent(new[] { "All workloads", "Contoso Portal", unnamed, "Path_fabrikam", "tenant" }, snapshot.Tenants.ToArray());
            CollectionAssert.AreEquivalent(new[] { "Contoso Portal", unnamed }, snapshot.Applications.Select(app => app.Name).ToArray(),
                "Applications list validated apps only, by configured name or ID.");
            CollectionAssert.AreEquivalent(new[] { "Contoso Portal", unnamed, "Path_fabrikam", "tenant" }, snapshot.TenantSpend.Select(tenant => tenant.Name).ToArray());
            var filtered = store.GetSnapshot(TokenomicsPeriod.Monthly, tenantFilter: "Contoso Portal");
            Assert.AreEqual("named-app", filtered.RoutingEvents.Select(fields => fields["MID"]).Distinct().Single());
        }
    }

    [TestMethod]
    public void ApplicationNames_ReadGuidKeysAndIgnoreUnusableEntries() {
        var app = Guid.NewGuid();
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [$"{ApplicationNames.SectionName}:{app:D}"] = "Contoso Portal",
            [$"{ApplicationNames.SectionName}:not-a-guid"] = "Ignored",
            [$"{ApplicationNames.SectionName}:{Guid.NewGuid():D}"] = " ",
            [$"{ApplicationNames.SectionName}:{Guid.Empty:D}"] = "Ignored"
        }).Build();
        var names = ApplicationNames.FromConfiguration(configuration);
        Assert.AreEqual(1, names.Count);
        Assert.AreEqual("Contoso Portal", names.Label(app.ToString("N").ToUpperInvariant()));
        var other = Guid.NewGuid();
        Assert.AreEqual(other.ToString("D"), names.Label(other.ToString("N")), "Unnamed IDs fall back to the normalized ID.");
        Assert.IsNull(names.Label("not-a-guid"));
        Assert.IsNull(names.Label(Guid.Empty.ToString()));
        Assert.IsNull(names.Label(null));
    }

    [TestMethod]
    public async Task Spend_ReportsPricedAndUnpricedPartsSeparately() {
        const string noModel = "(no model) · Path_contoso";
        var (store, replay) = await ReplayAsync([
            Event("priced", "RequestOutcome", model: "priced-model"),
            Edited(Event("unpriced", "RequestOutcome", input: "13868", cached: "0", output: "18"), fields => {
                fields.Remove("RequestedModel");
                fields.Remove("EffectiveModel");
                fields["MatchedRoute"] = "Path_contoso";
            })
        ]);
        using (store)
        using (replay) {
            var snapshot = (TokenomicsDashboardSnapshot)typeof(TokenomicsEventReplay)
                .GetMethod("CreateSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(replay, [null, null, new Dictionary<string, ModelTokenPricing> {
                    ["priced-model"] = new() { Input = 0.01m, CachedInput = 0.01m, Output = 0.01m }
                }, null])!;
            const string total = "$1.20 priced · 1 call / 13.9K tokens unpriced";
            Assert.AreEqual(total, snapshot.Metrics.Single(metric => metric.Name.EndsWith("Spend (USD)", StringComparison.Ordinal)).Value);
            Assert.AreEqual(total, snapshot.TenantSpend.Single().Amount);
            Assert.AreEqual("$1.20", snapshot.ModelSpend["priced-model"]);
            Assert.AreEqual("1 call / 13.9K tokens unpriced", snapshot.ModelSpend[noModel]);
            StringAssert.Contains(snapshot.SpendNote, "excludes the cache-write premium");

            var kpis = RenderWidget<CompanionApp.Components.Widgets.Tokenomics.TokenomicsKpiCardsWidget>(snapshot);
            StringAssert.Contains(kpis, "<p class=\"kpi-value\"[$1.20 priced]");
            StringAssert.Contains(kpis, "<p class=\"kpi-detail\"[1 call / 13.9K tokens unpriced]");
            StringAssert.Contains(kpis, "[Spend is an estimate from the current label's model prices; it excludes the cache-write premium.]");
            StringAssert.Contains(RenderWidget<CompanionApp.Components.Widgets.Tokenomics.TokenomicsModelBreakdownWidget>(snapshot),
                "<span class=\"model-spend\"[1 call / 13.9K tokens unpriced]");
        }
        Assert.AreEqual(("$1.20", (string?)null), TokenomicsDashboardSnapshot.SplitLabel("$1.20"));
    }

    [TestMethod]
    public async Task RollingPeriods_CoverTrailingBucketsAndCalendarPeriodsStayUnchanged() {
        var (store, replay) = await ReplayAsync([
            Event("latest", "RequestOutcome", timestamp: "2026-01-08T10:30:00Z"),
            Event("day-edge-in", "RequestOutcome", timestamp: "2026-01-07T11:15:00Z"),
            Event("day-edge-out", "RequestOutcome", timestamp: "2026-01-07T10:45:00Z"),
            Event("week-edge-in", "RequestOutcome", timestamp: "2026-01-02T09:00:00Z"),
            Event("week-edge-out", "RequestOutcome", timestamp: "2026-01-01T23:00:00Z"),
            Event("decision-latest", "PolicyDecision", timestamp: "2026-01-08T10:30:00Z"),
            Event("decision-first-hour", "PolicyDecision", timestamp: "2026-01-07T11:15:00Z")
        ]);
        using (store)
        using (replay) {
            var day = store.GetSnapshot(TokenomicsPeriod.Last24Hours);
            Assert.AreEqual(24, day.Trend.Length);
            Assert.AreEqual("11", day.Trend[0].Date, "Last 24 h starts at the hour after the anchor's hour, a day earlier.");
            Assert.AreEqual("10", day.Trend[^1].Date);
            Assert.AreEqual("240", day.TotalTokens);
            CollectionAssert.AreEqual(new[] { "Last 24 h" }, day.TimePeriods.ToArray());
            Assert.AreEqual(DateTimeOffset.Parse("2026-01-08T10:30:00Z", CultureInfo.InvariantCulture), day.RangeEndUtc);
            var limits = new TokenomicsSettings {
                DefaultLimitsAndBudgets = new LimitsAndBudgets { HourlyTokenLimit = 1000, DailyTokenLimit = 1000, MonthlyTokenLimit = 1000 }
            };
            bool HasQuota(TokenomicsPeriod period) => ((TokenomicsDashboardSnapshot)typeof(TokenomicsEventReplay)
                .GetMethod("CreateSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(replay, [period, day.RangeEndUtc, new Dictionary<string, ModelTokenPricing>(), limits])!).HasQuotaData;
            Assert.IsTrue(HasQuota(TokenomicsPeriod.Daily));
            Assert.IsFalse(HasQuota(TokenomicsPeriod.Last24Hours), "Quota limits apply to calendar periods only.");
            Assert.IsFalse(HasQuota(TokenomicsPeriod.Last7Days));

            var week = store.GetSnapshot(TokenomicsPeriod.Last7Days);
            CollectionAssert.AreEqual(new[] { "2", "3", "4", "5", "6", "7", "8" }, week.Trend.Select(point => point.Date).ToArray());
            Assert.AreEqual("480", week.TotalTokens);

            Assert.AreEqual("120", store.GetSnapshot(TokenomicsPeriod.Hourly).TotalTokens);
            Assert.AreEqual("120", store.GetSnapshot(TokenomicsPeriod.Daily).TotalTokens);
            Assert.AreEqual("600", store.GetSnapshot(TokenomicsPeriod.Monthly).TotalTokens);
            Assert.AreEqual(31, store.GetSnapshot(TokenomicsPeriod.Monthly).Trend.Length);

            var report = new CompanionApp.Components.Widgets.Tokenomics.PolicyDecisionsReportContent();
            Microsoft.AspNetCore.Components.ParameterView.FromDictionary(new Dictionary<string, object?> {
                ["Snapshot"] = day, ["Period"] = TokenomicsPeriod.Last24Hours
            }).SetParameterProperties(report);
            typeof(CompanionApp.Components.Widgets.Tokenomics.PolicyDecisionsReportContent)
                .GetMethod("OnParametersSet", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(report, null);
            var timeline = ((Array)typeof(CompanionApp.Components.Widgets.Tokenomics.PolicyDecisionsReportContent)
                .GetField("_timeline", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(report)!)
                .Cast<System.Runtime.CompilerServices.ITuple>().ToArray();
            Assert.AreEqual(24, timeline.Length);
            Assert.AreEqual("11:00", timeline[0][0]);
            Assert.AreEqual(1, timeline[0][1]);
            Assert.AreEqual("10:00", timeline[^1][0]);
            Assert.AreEqual(1, timeline[^1][1]);
        }
    }

    [TestMethod]
    public void Periods_DefineWindowsBucketsAndLabels() {
        var anchor = DateTimeOffset.Parse("2026-02-10T13:45:10Z", CultureInfo.InvariantCulture);
        DateTimeOffset At(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
        Assert.AreEqual((At("2026-02-10T13:00:00Z"), At("2026-02-10T14:00:00Z")), TokenomicsPeriod.Hourly.Window(anchor));
        Assert.AreEqual((At("2026-02-10T00:00:00Z"), At("2026-02-11T00:00:00Z")), TokenomicsPeriod.Daily.Window(anchor));
        Assert.AreEqual((At("2026-02-01T00:00:00Z"), At("2026-03-01T00:00:00Z")), TokenomicsPeriod.Monthly.Window(anchor));
        Assert.AreEqual((At("2026-02-09T14:00:00Z"), At("2026-02-10T14:00:00Z")), TokenomicsPeriod.Last24Hours.Window(anchor));
        Assert.AreEqual((At("2026-02-04T00:00:00Z"), At("2026-02-11T00:00:00Z")), TokenomicsPeriod.Last7Days.Window(anchor));
        CollectionAssert.AreEqual(new[] { 60, 24, 28, 24, 7 }, Enum.GetValues<TokenomicsPeriod>().Select(period => period.Buckets(anchor).Length).ToArray());
        Assert.AreEqual(-1, TokenomicsPeriod.Last24Hours.BucketIndex(anchor, At("2026-02-09T13:59:59Z")));
        Assert.AreEqual(0, TokenomicsPeriod.Last24Hours.BucketIndex(anchor, At("2026-02-09T14:00:00Z")));
        Assert.AreEqual(6, TokenomicsPeriod.Last7Days.BucketIndex(anchor, anchor));
        CollectionAssert.AreEqual(new[] { "This hour (UTC)", "Today (UTC)", "This month (UTC)", "Last 24 h", "Last 7 d" },
            Enum.GetValues<TokenomicsPeriod>().Select(period => period.DisplayName()).ToArray());
        Assert.AreEqual("Feb 4", TokenomicsPeriod.Last7Days.ReportLabel(At("2026-02-04T00:00:00Z")));
        Assert.AreEqual("per hour", TokenomicsPeriod.Last24Hours.IntervalLabel());
    }

    private async Task<(TokenomicsDashboardStore Store, TokenomicsEventReplay Replay)> ReplayAsync(IEnumerable<string> records,
        ApplicationNames? applicationNames = null) {
        var store = new TokenomicsDashboardStore();
        var clock = new ReplayClock();
        var replay = new TokenomicsEventReplay(TokenomicsReplayOptions.Parse(["--run", "events", WriteFile(string.Join("\n", records))]),
            store, NullLogger<TokenomicsEventReplay>.Instance, clock, applicationNames: applicationNames);
        await replay.StartAsync(CancellationToken.None);
        await WaitUntil(() => clock.HasTimer);
        clock.AdvanceSecond();
        await replay.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        return (store, replay);
    }

    private static string Edited(string record, Action<Dictionary<string, string>> edit) {
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(record)!;
        edit(fields);
        return JsonSerializer.Serialize(fields);
    }

    private string WriteFile(string content) {
        var file = Path.Combine(_directory, $"{Guid.NewGuid():N}.ndjson");
        File.WriteAllText(file, content);
        return file;
    }

    private static string Metric(TokenomicsDashboardStore store, string name) =>
        store.GetSnapshot().Metrics.Single(metric => metric.Name == name).Value;

    private static string UnknownUsageEvent(string mid, string timestamp) {
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(Event(mid, "RequestOutcome", timestamp: timestamp))!;
        fields["UsageAvailable"] = "false";
        fields.Remove("InputTokens");
        fields.Remove("OutputTokens");
        fields.Remove("CachedTokens");
        return JsonSerializer.Serialize(fields);
    }

    private static int Count(string text, string value) {
        var count = 0;
        for (var index = text.IndexOf(value, StringComparison.Ordinal); index >= 0; index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    /// <summary>Flattens compiled Razor frames into element, attribute and [text] tokens without starting a renderer.</summary>
    private static string RenderQuotaBudgetWidget(TokenomicsDashboardSnapshot snapshot, string tab) =>
        RenderWidget<CompanionApp.Components.Widgets.Tokenomics.TokenomicsQuotaBudgetWidget>(snapshot, ("SelectedTab", tab));

    private static string RenderWidget<T>(TokenomicsDashboardSnapshot snapshot, params (string Name, object? Value)[] parameters)
        where T : Microsoft.AspNetCore.Components.ComponentBase, new() {
        var widget = new T();
        var values = new Dictionary<string, object?> { ["Snapshot"] = snapshot };
        foreach (var (name, value) in parameters) values[name] = value;
        Microsoft.AspNetCore.Components.ParameterView.FromDictionary(values).SetParameterProperties(widget);
        using var builder = new Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder();
        typeof(T).GetMethod("BuildRenderTree", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(widget, [builder]);
#pragma warning disable BL0006 // Inspect the compiled Razor output without starting an interactive server.
        var frames = builder.GetFrames();
        return string.Concat(frames.Array.Take(frames.Count).Select(frame => frame.FrameType switch {
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Element => $"<{frame.ElementName}",
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Attribute => $" {frame.AttributeName}=\"{frame.AttributeValue}\"",
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Text => $"[{frame.TextContent}]",
            Microsoft.AspNetCore.Components.RenderTree.RenderTreeFrameType.Markup => frame.MarkupContent,
            _ => ""
        }));
#pragma warning restore BL0006
    }

    private static string Event(string mid, string kind, string status = "200", string input = "100", string cached = "25",
        string action = "Throttle", string timestamp = "2026-01-01T00:00:00Z", string user = "user", string tenant = "tenant", string model = "model", string output = "20", string effectiveModel = "") =>
        JsonSerializer.Serialize(new Dictionary<string, string> {
            ["Type"] = "S7P-Tokenomics", ["MID"] = mid, ["RecordKind"] = kind,
            ["StatusCode"] = status, ["Status"] = status, ["InputTokens"] = input, ["CachedTokens"] = cached,
            ["OutputTokens"] = output, ["PolicyAction"] = action, ["TimestampUtc"] = timestamp,
            ["UserId"] = user, ["Tenant"] = tenant, ["RequestedModel"] = model, ["EffectiveModel"] = effectiveModel
        });

    private static async Task WaitUntil(Func<bool> condition) {
        var timeout = Stopwatch.StartNew();
        while (!condition() && timeout.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(5);
        Assert.IsTrue(condition(), "Timed out waiting for replay state.");
    }

    private sealed class ReplayClock : TimeProvider {
        private ReplayTimer? _timer;
        public bool HasTimer => Volatile.Read(ref _timer) is { Active: true };
        public void AdvanceSecond() => Volatile.Read(ref _timer)?.Tick();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            var timer = new ReplayTimer(callback, state);
            Volatile.Write(ref _timer, timer);
            return timer;
        }

        private sealed class ReplayTimer(TimerCallback callback, object? state) : ITimer {
            private int _active = 1;
            public bool Active => Volatile.Read(ref _active) == 1;
            public void Tick() { if (Active) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => Active;
            public void Dispose() => Interlocked.Exchange(ref _active, 0);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
