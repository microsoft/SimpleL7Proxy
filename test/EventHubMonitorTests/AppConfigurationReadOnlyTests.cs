using System.Net;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.AppConfiguration;
using Azure.Identity;
using CompanionApp.Components.Shared;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace EventHubMonitorTests;

/// <summary>Validates read-only label mode: the write check, staging nothing, and refusing saves.</summary>
[TestClass]
public sealed class AppConfigurationReadOnlyTests {
    private const string Endpoint = "https://contoso.azconfig.io";

    [TestMethod]
    public async Task WriteCheck_PreconditionFailed_KeepsEditing_AndRefusedSaveTurnsReadOnly() {
        var store = new StubStore(writeCheckStatus: HttpStatusCode.PreconditionFailed, writeStatus: HttpStatusCode.Forbidden);
        var service = CreateService(store);

        var settings = await service.LoadAsync(Endpoint);

        var check = store.Requests.Single(request => request.Method == "PUT");
        StringAssert.StartsWith(check.Path, "/kv/companion-write-check");
        Assert.AreEqual("*", check.IfMatch, "The write check must be conditional so it can never create a key.");
        Assert.IsFalse(service.IsReadOnly(Endpoint));
        Assert.AreEqual(string.Empty, service.ReadOnlyReason(Endpoint));
        Assert.AreEqual(1, settings.Count(setting => setting.IsChanged), "A writable label stages the Tokenomics options cleanup.");
        var missing = service.CreateMissingTokenomicsSettings(Endpoint, string.Empty, LabelSettings(settings, string.Empty));
        Assert.IsTrue(missing.Count > 0 && missing.All(setting => setting.IsNew), "A writable label stages its missing Tokenomics keys.");

        var refused = await Assert.ThrowsExceptionAsync<RequestFailedException>(() =>
            service.UpdateAsync(Endpoint, string.Empty, LabelSettings(settings, string.Empty)));
        Assert.AreEqual(403, refused.Status);
        Assert.IsTrue(service.IsReadOnly(Endpoint), "A save the store refuses turns the label read-only.");
    }

    [TestMethod]
    public async Task WriteCheck_Forbidden_OpensLabelsReadOnly_WithNothingStaged() {
        var store = new StubStore(writeCheckStatus: HttpStatusCode.Forbidden);
        var service = CreateService(store);

        var settings = await service.LoadAsync(Endpoint);

        Assert.IsTrue(service.IsReadOnly(Endpoint));
        StringAssert.Contains(service.ReadOnlyReason(Endpoint), "cannot write");
        Assert.AreEqual(0, settings.Count(setting => setting.IsChanged), "Local change review must stay at 0.");
        AssertMissingTokenomicsShownUnstaged(service, settings);

        var requestsBeforeSave = store.Requests.Count;
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            service.UpdateAsync(Endpoint, string.Empty, LabelSettings(settings, string.Empty)));
        Assert.AreEqual(requestsBeforeSave, store.Requests.Count, "A read-only save sends nothing.");
    }

    [TestMethod]
    public async Task WriteCheck_Inconclusive_KeepsEditing_AndRepeatsOnNextLoad() {
        var store = new StubStore(writeCheckStatus: HttpStatusCode.InternalServerError);
        var service = CreateService(store);

        await service.LoadAsync(Endpoint);
        Assert.IsFalse(service.IsReadOnly(Endpoint));

        store.WriteCheckStatus = HttpStatusCode.Forbidden;
        await service.LoadAsync(Endpoint);

        Assert.AreEqual(2, store.Requests.Count(request => request.Method == "PUT"));
        Assert.IsTrue(service.IsReadOnly(Endpoint));
    }

    [TestMethod]
    public async Task ReadOnlySetting_SkipsWriteCheck_AndStagesNothing() {
        var store = new StubStore(writeCheckStatus: HttpStatusCode.PreconditionFailed);
        var service = CreateService(store, readOnly: true);

        var settings = await service.LoadAsync(Endpoint);

        Assert.IsFalse(store.Requests.Any(request => request.Method != "GET"), "Read-only mode must not send the write check.");
        Assert.IsTrue(service.IsReadOnly(Endpoint));
        StringAssert.Contains(service.ReadOnlyReason(Endpoint), "CompanionApp:AppConfiguration:ReadOnly");
        Assert.AreEqual(0, settings.Count(setting => setting.IsChanged));
        AssertMissingTokenomicsShownUnstaged(service, settings);
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
            service.UpdateAsync(Endpoint, string.Empty, LabelSettings(settings, string.Empty)));
    }

    // A read-only label still shows the Tokenomics keys the store lacks, as unchanged proxy defaults.
    private static void AssertMissingTokenomicsShownUnstaged(AppConfigurationScaffoldService service, IEnumerable<AppConfigurationScaffoldSetting> settings) {
        var label = LabelSettings(settings, "fabrikam");
        var missing = service.CreateMissingTokenomicsSettings(Endpoint, "fabrikam", label);
        Assert.IsTrue(missing.Any(setting => setting.Key == "Warm:Tokenomics:Enable" && setting.DraftValue == "true"));
        Assert.AreEqual(0, label.Concat(missing).Count(setting => setting.IsChanged), "Local change review must stay at 0.");
    }

    private static List<AppConfigurationScaffoldSetting> LabelSettings(IEnumerable<AppConfigurationScaffoldSetting> settings, string label) =>
        settings.Where(setting => setting.Label == label).ToList();

    private static AppConfigurationScaffoldService CreateService(StubStore store, bool readOnly = false) {
        var options = new CompanionAppOptions { AppConfigurationEndpoint = Endpoint };
        options.AppConfiguration.ReadOnly = readOnly;
        var clientOptions = new ConfigurationClientOptions { Transport = new HttpClientTransport(new HttpClient(store)) };
        clientOptions.Retry.MaxRetries = 0;
        return new AppConfigurationScaffoldService(
            Options.Create(options),
            NullLogger<AppConfigurationScaffoldService>.Instance,
            new StubCredential(),
            new StubHostEnvironment(),
            clientOptions);
    }

    /// <summary>Answers the label download and the write check like App Configuration, recording each request.</summary>
    private sealed class StubStore(HttpStatusCode writeCheckStatus, HttpStatusCode writeStatus = HttpStatusCode.OK) : HttpMessageHandler {
        private const string Items = """
            {"items":[
              {"etag":"e1","key":"Warm:Sentinel","label":null,"value":"100","tags":{},"locked":false,"last_modified":"2026-12-16T00:00:00+00:00"},
              {"etag":"e2","key":"Warm:Tokenomics:Options","label":null,"value":"NotARealField=1","tags":{},"locked":false,"last_modified":"2026-12-16T00:00:00+00:00"},
              {"etag":"e3","key":"Warm:Sentinel","label":"fabrikam","value":"100","tags":{},"locked":false,"last_modified":"2026-12-16T00:00:00+00:00"}
            ]}
            """;

        public HttpStatusCode WriteCheckStatus { get; set; } = writeCheckStatus;

        public List<(string Method, string Path, string? IfMatch)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            var path = request.RequestUri!.AbsolutePath;
            var ifMatch = request.Headers.TryGetValues("If-Match", out var values) ? string.Join(",", values) : null;
            Requests.Add((request.Method.Method, path, ifMatch));
            if (request.Method == HttpMethod.Get && path == "/kv") {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(Items, Encoding.UTF8, "application/vnd.microsoft.appconfig.kvset+json")
                });
            }

            var status = path.StartsWith("/kv/companion-write-check", StringComparison.Ordinal) ? WriteCheckStatus : writeStatus;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(string.Empty) });
        }
    }

    private sealed class StubCredential : DefaultAzureCredential {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("test-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class StubHostEnvironment : IHostEnvironment {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "CompanionApp";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
