# CompanionApp

CompanionApp is a .NET Blazor application that is meant to be deployed as a container app.  On startup, it completes setup for a proxy by creating the configuration settings.  It is also meant to be usued to configure the running settings.  When not needed, it is safe to stop the service and the proxy will continue operation uninterrupted.

After initial deployment, the Companion app will warn you if you have not setup authentication to protect the interface.  

The recommented approach is to add github as a auth provider by following the onscreen prompts.

Once protected, you can follow the quick guides below for your scenario.

<table>
<thead>
<tr>
<th width="33%"><a href="delpoyment.md">Deployment</a></th>
<th width="33%"><a href="configuration.md">Configuration updates</a></th>
<th width="33%"><a href="testing.md">Request testing</a></th>
</tr>
</thead>
<tbody>
<tr>
<td valign="top"><a href="img/image-1.png"><img src="img/image-1.png" alt="Deployment Setup review with resource summary and deployment methods" width="100%"></a></td>
<td valign="top"><a href="img/image-2.png"><img src="img/image-2.png" alt="Proxy Configuration editor showing staged changes" width="100%"></a></td>
<td valign="top"><a href="img/image.png"><img src="img/image.png" alt="Investigator request editor with model selection" width="100%"></a></td>
</tr>
<tr><td><a href="delpoyment.md#deployment-prerequisites">Prepare and deploy SimpleL7Proxy</a></td>
<td><a href="configuration.md#configuration-prerequisites">Change an existing proxy's settings</a></td>
<td><a href="testing.md#request-testing-prerequisites">Send requests and inspect results</a></td>
</tr>
</tbody>
</table>

## Build the container locally

From the repository root, build without logging into ACR or pushing an image:

```bash
docker build --tag companionapp:local --file src/CompanionApp/Dockerfile .
```

The repository root is the required build context because CompanionApp references shared projects and embeds files from `deployment/`. The Dockerfile copies the deployment directory as a whole so new deployment assets do not require individual copy rules.

`Dockerfile.dockerignore` excludes build outputs, local environment overrides, deployment parameter values, telemetry files, and credential files. It must not enumerate application source files or feature directories. Keep local settings in `appsettings.Development.json` and deployment values in `deploy.parameters.sh` or `parameters.json`; these files are excluded from the build context. The tracked base settings and parameter example remain available.

Use this container build to validate changes to project references or embedded resources; a successful local `dotnet build` does not validate Docker's build inputs. The image build also checks that both Blazor JavaScript entry points are published. `build.sh` logs into ACR, builds, and pushes the versioned image; it is not a build-only check.

## Update images and restart

Open **Image Synchronization**. The page automatically compares the public CompanionApp image for the running version with the deployment registry. When it shows **Update available**, select **Update now**. The page verifies the copied digest before offering **Restart CompanionApp**.

Restart gracefully exits only the current CompanionApp process; ACA manages its restart. The button is unavailable outside ACA. The browser connection closes during restart; wait for the app to return, then reload the page. Restart does not update other replicas or change the configured image reference, and a copied registry image does not prove which digest is running.

For a different CompanionApp version, expand **Details**, copy the desired tag, then set that image tag in the Container App's **Containers > Edit and deploy** workflow. For a same-tag update, confirm the configured registry and tag match the copied image and verify the resulting running image after restart; do not assume a mutable tag guarantees the new digest.

To update the other services:

1. Expand **Details** and copy the required proxy, metrics server, or health probe image. Wait for successful completion.
2. Open that service's Container App in the Azure Portal. Use **Containers > Edit and deploy** to apply a different image tag or digest and create a revision.
3. To restart an existing revision without changing its image reference, use **Revisions and replicas**, select the active revision, and choose **Restart**. Repeat for each active revision that needs restarting.
4. Wait for healthy replicas and verify the running version or digest and startup logs.

The proxy and metrics server have separate Container Apps. A health probe deployed as a sidecar belongs to the proxy's Container App; edit its `health` container to update it, and remember that restarting the revision also restarts the proxy. A separately deployed health probe uses its own app. An internal probe has no separate image to update. The page includes these instructions under **Restart the other apps**.

## Read startup logs

Normal console messages show the result without repeated component, instance or revision prefixes. Warnings and errors are marked explicitly; there is no `INFO` column. The existing optional timestamp behavior is unchanged. Exceptions show their message and root cause without a stack trace. Debug and Trace entries retain component and container identity, plus full exceptions when supplied; profile storage and configuration failures also emit Debug entries with the full exception.

- **Profile storage:** a successful write names the `hello.json` blob. A skipped check explicitly says this startup did not write it. A failed check does not stop startup.
- **Configuration:** the result names the endpoint, label and settings count. Existing labels are left unchanged; a missing label is created with defaults. Errors include recovery guidance.
- **Event Hub:** connecting, successful partition discovery, and received Tokenomics entry counts are separate signals. A zero count alone does not prove a failure or a healthy connection. A missing local import file does not prevent live reading.
- **Web server:** startup completion means the server started, not that every optional startup check succeeded. Instance and revision identify which startup or shutdown a message belongs to when logs are interleaved.
- **Image copy:** completion means the image was copied to the target registry, not that a running app has been updated.

Framework warnings remain visible. Container-local protection keys can be lost when the container is replaced, invalidating protected cookies or tokens; configure persistent key storage to retain them. The separate encryption warning means the application has not configured encryption for stored protection keys. An HTTPS redirect warning means the application could not find a redirect port; check whether TLS is handled by Container Apps ingress or by the app before changing redirect settings. For a token deserialization failure, inspect the component and exception details rather than assuming an expired login.

## Set up CompanionApp

The default settings in the file should be sufficient, however you want to override the default values you can update either settings.   If you deployed to Azure Container Apps, the settings will be in the Azure Portal for the Container Environment variables.  If running locally from the repo, the application configuration file is located in the application root folder at: `src/CompanionApp`.  
You will want to configure the app for your environment so that you don't have to keep editing them in the UI.  These settings are stored in your local `src/CompanionApp/appsettings.json` or `src/CompanionApp/appsettings.Development.json` file.  As a best practice, your local changes should be made to `src/CompanionApp/appsettings.Development.json` as it distingueshes your settings vs the repo settings.  If it doesn't already exist, create a new file and start with a copy of the `CompanionApp` section:

```json
{
	"CompanionApp": {
		"AppConfigurationEndpoint": "https://nvm2-tc26-appcfg.azconfig.io",
		"AppConfigurationLabel": "ACA-L7-2",
		// Copy other sections as needed
	}
}
```

The settings below are all under `CompanionApp`. Each description explains what the setting controls and why you might customize it for your scenario.

### Connection and request defaults

- `AppConfigurationEndpoint`: The HTTPS URL of the Azure App Configuration store you want to edit, ending in `.azconfig.io`. Use your store's endpoint, or leave it empty when you aren't using the configuration editor.
- `AppConfigurationLabel`: The exact, case-sensitive label your proxy reads from that store. Match the proxy's label, or leave it empty for unlabeled settings.
- `AppConfiguration:ReadOnly`: Opens every label read-only when `true`; default `false`. Labels also open read-only when CompanionApp's identity can't write to the store. Opening a read-only label stages nothing. See [View configuration read-only](configuration.md#view-configuration-read-only).
- `ServerBaseUrl`: The base URL of your deployed proxy or backend for request testing. Change it when switching environments, or use a local URL such as `http://localhost:8000` for a local proxy.
- `AuthorizationHeaderName`: The request header used to send your API key or token, such as `S7P-KEY`, `api-key`, or `Authorization`. Match the header your endpoint expects; this is the name, not the credential.
- `AuthorizationHeaderPrefix`: The prefix for token authentication, normally `Bearer`. This is not an API key or access token; choose the authentication mode and supply the credential in the request form.
- `UserHeaderName`: The request header that carries the selected user identity. Use `X-UserID` or the header name your proxy is configured to read.
- `PriorityKeyHeader`: The request header that carries the selected priority key. Use `S7PPriorityKey` or your proxy's configured header name; the proxy determines how that key maps to a priority.

### Saved requests and conversations

`History` controls storage for saved request/response records, while `Conversations` controls storage for multi-turn chat sessions. You can configure them independently; the fields below apply inside either section, for example `History.Mode` and `Conversations.Mode`.

- `Mode`: Where to save the records: `Disk`, `BlobStorage`, or `CosmosDb`. Keep `Disk` for local use without an Azure storage dependency, or choose a cloud backend when you need records stored outside the app's local filesystem.
- `DiskPath`: The directory used in `Disk` mode. Relative paths resolve from the app's content root; keep `data/history` and `data/conversations`, or choose other writable directories.
- `StorageAccountName`: The Azure Storage account used in `BlobStorage` mode. Enter the account name, not its URL or a connection string.
- `BlobContainerName`: The container within that storage account used in `BlobStorage` mode. Use `history` and `conversations`, or set these to your own container names.
- `CosmosAccount`: The Cosmos DB account used in `CosmosDb` mode. Enter the account name or its full endpoint URL, not an account key.
- `CosmosDatabase`: The database within that Cosmos DB account. The supplied value is `chat-tester`; keep your existing database name when you want to continue reading previously saved data.
- `CosmosContainer`: The container within that database used for the records. Use `history` and `conversations`, or set these to your own container names.

Only the fields for the selected backend are used. Blob Storage and Cosmos DB authenticate with CompanionApp's Azure identity, which needs access to the selected storage resources.

### Event Hub monitoring

`EventHubMonitor` configures the shared event feed used by **EventHub Monitor**, **Insights**, and **Tokenomics**. The fields below belong inside `CompanionApp.EventHubMonitor`.

- `eventhub_enabled`: Whether CompanionApp connects to the live Event Hub. Set it to `false` to disable live reading; local-file import still runs when `LocalFilePath` is set.
- `LocalFilePath`: An optional JSON event-log file to import at startup. Use an absolute path, or set it to `""` to skip import; relative paths resolve from the running app's output directory, not its content root.
- `ConnectionString`: An Event Hub namespace connection string with receive/listen access, for connection-string authentication. Leave it empty to use an Azure identity instead, and keep credentials out of source control.
- `EventHubName`: The name of the Event Hub your proxy publishes to. This is the hub name, not the namespace name.
- `EventHubNamespace`: The namespace hostname ending in `.servicebus.windows.net`, used for Azure-identity authentication. Set it along with `EventHubName` when `ConnectionString` is empty.
- `ConsumerGroup`: The existing consumer group CompanionApp reads through. Use the built-in `$Default` group or a group created for this reader; this setting does not create a group.
- `CheckpointStorage`: Not used by the current reader. Leave it empty; setting a value does not enable saved checkpoints.
- `StartPosition`: Where reading begins when the reader starts. Use `latest` for new events or `earliest` to also read retained events; the reader does not resume from a saved checkpoint after a restart.
- `RefreshSeconds`: How often the monitoring pages refresh, in seconds. A value of `5` refreshes the views every five seconds; it does not control how often the proxy publishes events.
- `RequestRetentionHours`: How many hours **EventHub Monitor** and **Insights** keep each request in memory after CompanionApp receives it. The default `1` keeps the last hour; set `168` to keep a week, for example to see nightly batches. Values below `1` use `1`. Tokenomics has its own retained window, described below.
- `MaxRetainedRequests`: The most requests kept in memory, default `20000`. When the cap is reached, the oldest requests are dropped first, so memory stays bounded even with a long retention. Each request holds its event fields and phase text; lower the cap on small replicas. Values below `1` use the default.

Both pages have a **Last 1 h**, **Last 24 h**, and **Last 7 d** window selector, defaulting to **Last 1 h**. The window filters the request list, Paths, Users, Applications, Endpoints, the Request and Server tiles, and the Insights charts; backend health, fleet values, rates and enqueue counts stay global. A window longer than `RequestRetentionHours` shows only the retained requests, and the Request tile says so, for example `last 24 h · 1 h retained`. A request is placed at the time CompanionApp observed its final event, except that a final event observed more than five minutes after the proxy completed the request, such as an event replayed at startup with `StartPosition=earliest`, is placed at the proxy's completion time.

See [Event Hub setup](testing.md#event-hub-setup-for-eventhub-monitor-and-insights) for the required permissions, authentication choices, and live-telemetry checks.

### Application names

`ApplicationNames` maps validated caller application (client) IDs to display names. **Tokenomics**, **EventHub Monitor**, and **Insights** show the name wherever they would show the ID; unnamed IDs still appear as the ID. Add one key per application, for example the environment variable `CompanionApp__ApplicationNames__00000000-0000-0000-0000-000000000001=Contoso Portal`, or in JSON:

```json
"ApplicationNames": {
	"00000000-0000-0000-0000-000000000001": "Contoso Portal"
}
```

- Default: empty, so every view shows application IDs.
- Keys must be application IDs; entries with any other key or an empty name are ignored and logged as a warning at startup.
- IDs that share a name are grouped together. Names are read at startup; restart CompanionApp after changing them.

### Original item links

Open a request under **Request Status** in **EventHub Monitor** or **Insights** to see the proxy's user alias and feature when available. **Open original** is off by default. Use a trusted proxy event feed and [enable item export](../../docs/concepts/observability.md#link-a-request-to-the-original-item) only for apps that issue opaque, non-secret item handles.

Set one `CompanionApp:ItemLinks` array entry per exact application ID, feature and kind, then restart CompanionApp. For example:

```text
CompanionApp__ItemLinks__0=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/read/book=https://demo.example/#/library/
```

Use a fixed HTTPS host and a fragment route ending in `/`. Simple path segments can contain ASCII letters, digits, `_` and `-`. Credentials, queries, placeholders and duplicate bindings are rejected. Companion appends only the 32 lowercase hex digits after the final slash; it never fetches the destination or sends a referrer.

The final root event must carry the matching `ValidatedCallerAppId`, `CallerFeature`, `CallerItemKind` and `CallerItemHandle` together. A display name, a matching `MID` alone or an earlier phase cannot supply missing fields. Conflicting phases and legacy records do not produce links. **The destination app must authenticate the viewer and check access to the item.**

### Sign in for Azure workflows

If your workflow accesses Azure, sign in locally before you start CompanionApp:

```bash
az login
export AZURE_TOKEN_CREDENTIALS=AzureCliCredential
```

The `export` command tells `DefaultAzureCredential` to use your Azure CLI identity. It doesn't grant any permissions. Check the [deployment guide](delpoyment.md#check-your-azure-permissions), [configuration prerequisites](configuration.md#configuration-prerequisites), or [request-testing prerequisites](testing.md#request-testing-prerequisites) for the roles your workflow needs.

If you host CompanionApp in Azure with a managed identity, do not set `AZURE_TOKEN_CREDENTIALS=AzureCliCredential`.

### Start the app

From the CompanionApp directory, run:

```bash
dotnet restore
dotnet run
```

To start the UI without App Configuration startup access or the Event Hub reader, run `dotnet run -- --uionly`. This skips App Configuration loading and label creation, live Event Hub consumption, and Event Hub local-file import even when they are configured. The startup log confirms that UI-only mode is active.

This flag does not block Azure actions you explicitly initiate in the UI or change the configured history and conversation storage modes. Keep those modes set to `Disk` when you do not want cloud storage access.

To read **Tokenomics** summaries from Event Hub, configure the `EventHubMonitor` settings above and run `dotnet run` without `--uionly` or `--run`. Connection-string authentication requires receive/listen access; Azure identity authentication requires **Azure Event Hubs Data Receiver** access. The existing `EVENTHUB_NAMESPACE`, `EVENTHUB_NAME`, `EVENTHUB_CONNECTIONSTRING`, and `EVENTHUB_CONSUMER_GROUP` environment overrides also apply.

Open `/tokenomics` and publish proxy `S7P-Tokenomics` summaries with `RecordKind` equal to `RequestOutcome` or `PolicyDecision`. The dashboard replaces sample data when the configured reader starts and publishes buffered summaries once per second. Ordinary Tokenomics diagnostic logs and unrelated event types do not contribute; malformed summaries are logged and skipped without stopping consumption.

The period controls apply one window to every dashboard widget. **This hour (UTC)**, **Today (UTC)**, and **This month (UTC)** are UTC calendar periods: This hour (UTC) is selected by default and shows all 60 minutes in the current hour; Today (UTC) shows all 24 hours today; This month (UTC) shows every day in the current month. **Last 24 h** shows the current UTC hour and the 23 before it, in hourly buckets; **Last 7 d** shows the current UTC day and the 6 before it, in daily buckets. Empty chart buckets remain visible with zero usage. Live periods use each summary's `TimestampUtc` and refresh idle data every minute. Historical replay periods are anchored to the latest replayed event.

The live dashboard aggregates the latest **10,000 valid summary records** received by this process, across all partitions. Totals and deduplication apply only to that retained window, not lifetime usage. `StartPosition=latest` requires new events after startup; use `earliest` to include retained Event Hub events. Restarting resets the in-memory window and reads from the configured start position; no checkpoints are saved. A configured `LocalFilePath` import also feeds Tokenomics before live consumption.

To replay an NDJSON event file locally instead, run from this directory:

```bash
dotnet run -- --uionly --run events /absolute/path/tokenomics-summary-events.ndjson
```

The whole file is validated before startup. Replay replaces synthetic data immediately, applies ten events each second (a smaller final batch is allowed), and stops at EOF without looping. The final dashboard remains available at `/tokenomics`; stopping the app cancels replay safely. Events are not published to Azure. `--uionly` is optional and independently skips App Configuration startup access.

Both sources use the same validation and aggregation rules. Every view labels a record's model the same way: `EffectiveModel`, then `Model`, then `RequestedModel`; policy decisions use `ModelAfter`, then `ModelBefore` first. A record that names no model appears as `(no model) · <MatchedRoute>`, or `(no model)` when no route was recorded; EventHub Monitor endpoint cards use the same label. The **Workload** filter and **Spend by Workload** use each summary's `Workload`, then `Tenant`; when both are absent, they group by the validated caller application (shown by its configured name) and then by `MatchedRoute`. **Applications** lists validated caller applications only. Request counts use distinct `MID` values; success rate uses HTTP outcomes only. Policy Actions counts recorded policy decisions, including None and Bypass; 429 Throttles counts distinct requests with a throttle decision or HTTP 429. Cached input is a subset of input, not additional tokens. Spend uses the current App Configuration label's saved `Warm:Tokenomics:Options` model prices: non-cached input, cached input, and output tokens use their corresponding USD-per-token rates, and unlisted models are excluded. Spend remains unavailable when the current label has no valid model prices. When some calls have no price for their model or no complete usage, spend shows the priced and unpriced parts separately, for example `$0.67 priced · 1 call / 13.9K tokens unpriced`; KPI cards, Spend by Workload, Applications rows, and model rows use this format, and the unpriced token count includes only known usage. Spend is an estimate: it excludes the cache-write premium that some providers charge for writing prompt-cache tokens, because summaries do not carry cache-write tokens. Quota bars compare a calendar period's token usage with `HourlyTokenLimit`, `DailyTokenLimit`, or `MonthlyTokenLimit` from those same saved settings; the rolling **Last 24 h** and **Last 7 d** periods show quota data as unavailable because the proxy enforces limits per calendar period. A missing or nonpositive period limit leaves quota unavailable. Events contain no previous-period data, so percentage changes are omitted. File replay does not start the Event Hub reader. UI-only mode and unconfigured or disabled readers retain synthetic Tokenomics updates when no file replay or local import is active.

Open the URL shown in the terminal. The included launch profiles use:

- http://localhost:5259
- https://localhost:7117

The launch profiles set `ASPNETCORE_ENVIRONMENT=Development`. Restart CompanionApp whenever you change your local settings.

> [!TIP]
> If your changes don't appear, check the exact property name, the settings file for the active environment, and any environment-variable overrides. For request defaults, also check your Development model files and saved **User Preferences**.

## Deploy SimpleL7Proxy

The [Deploy SimpleL7Proxy](delpoyment.md#deployment-prerequisites) guide walks you through the prerequisites and Azure roles, then shows you how to deploy, verify, and troubleshoot your setup.

## Update Azure App Configuration

Follow [Update Azure App Configuration](configuration.md#configuration-prerequisites) to connect to your store, edit and publish settings, and check that your proxy has picked up the changes. The guide also covers prerequisites and troubleshooting.

## Test HTTP and LLM endpoints

Follow [Test HTTP and LLM endpoints](testing.md#request-testing-prerequisites) to check what you need, send requests, and inspect the results. The guide also covers saved history, optional telemetry, and troubleshooting.
