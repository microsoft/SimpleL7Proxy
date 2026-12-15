# Run SimpleL7Proxy

Start SimpleL7Proxy, connect one backend, and confirm that a request reaches it.

## TL;DR

1. **Choose:** deploy to Azure for a hosted environment, or run locally to try a release or develop changes.
2. **Connect:** add one backend through CompanionApp or environment variables.
3. **Verify:** check readiness, then send a model request and confirm its response and `BackendHost`.

<a id="1-run"></a>

## Deployment Scenario

Choose **Azure deployment** or **Local deployment**, then select its link to follow the setup instructions.

<table width="100%">
<thead>
<tr>
<th width="50%">Azure deployment</th>
<th width="50%">Local deployment</th>
</tr>
</thead>
<tbody>
<tr>
<td><strong>Benefit:</strong> get a hosted proxy and CompanionApp using prebuilt images.</td>
<td><strong>Benefit:</strong> run locally with .NET, build a Docker image from source, or try a prebuilt Docker image.</td>
</tr>
<tr>
<td><strong>Tradeoff:</strong> creates billable Azure resources.</td>
<td><strong>Tradeoff:</strong> you manage the local process or container; CompanionApp is a separate setup.</td>
</tr>
<tr>
<td><strong>Scenario:</strong> complete install.</td>
<td><strong>Scenario:</strong> runs only the proxy.</td>
</tr>
<tr>
<td><a href="../../deployment/README.md">Deploy to Azure</a></td>
<td><a href="../getting-started-developer/README.md">Open the local deployment guide</a></td>
</tr>
</tbody>
</table>

<a id="2-connect"></a>

## How do I connect a backend?

Need an endpoint first? [Get a model endpoint](get-an-endpoint.md) using the included LLM Simulator, Foundry, or APIM.

There are three ways to add a backend.

<table width="100%">
<thead>
<tr>
<th width="33%">CompanionApp</th>
<th width="34%">App Configuration</th>
<th width="33%">Environment variables</th>
</tr>
</thead>
<tbody>
<tr>
<td>Use the interface to add a backend, enter its connection details, and save the configuration.</td>
<td>Add the backend's connection settings directly to the proxy's configuration store, then trigger a refresh.</td>
<td>Add the backend's connection settings to the proxy's startup environment, then restart the proxy.</td>
</tr>
</tbody>
</table>

**Choose a backend your proxy can reach, then configure its connection.** A real endpoint needs its own credentials; the simulator returns canned model responses without a model account.

| Backend | Connection guide |
|---|---|
| Azure OpenAI or a supported Azure AI Foundry endpoint | [Connect an endpoint](connect-endpoint.md) with its required authentication. |
| APIM in front of model endpoints | [Connect APIM](connect-apim.md) with gateway authentication and a working probe operation. |
| No model endpoint yet | [Use the LLM Simulator](connect-llm-simulator.md); for an Azure proxy, use a simulator URL reachable from Azure rather than your computer's localhost. |

With **CompanionApp**, connect to the proxy's [App Configuration store and label](../../src/CompanionApp/configuration.md#configuration-prerequisites), [add a host](companionapp-add-host.md), then [assign models and APIs](companionapp-model-routing.md) and save the configuration. You can also [set up CompanionApp](../../src/CompanionApp/readme.md#set-up-companionapp) separately for a local proxy.

With **environment variables**, use the values from your connection guide. For a source run, export them in the proxy terminal before restarting. For Docker, export the host variable in your shell, then add it to the run command, for example `--env Host1`. Changing a shell variable does not update an existing container; create a new container with the updated environment.

> [!TIP]
> If a backend setting has no effect, confirm the proxy reads the store and exact label you updated. App Configuration can override environment values; see [configuration precedence](../reference/configuration.md). Inside a container, `localhost` refers to that container, not your computer.

<a id="3-verify"></a>

## How do I know it worked?

We'll check the proxy's health, then send a request to the backend you connected. **Liveness confirms that the listener responds; the expected model response confirms forwarding.**

In a second Bash terminal, set the proxy URL. For Azure, replace the local value with the HTTPS proxy URL from deployment output; for a different local host port, update `8000`.

```bash
PROXY_URL="http://localhost:8000"

# Check liveness, then readiness.
curl -i "$PROXY_URL/liveness"
curl -i "$PROXY_URL/readiness"
```

Next, [send a request with Investigator](companionapp-investigator.md) or use the model request from your connection guide. If you enabled inbound proxy authentication, include its required credentials.

- [ ] `/liveness` returns HTTP 200: the proxy listener responds.
- [ ] `/readiness` returns HTTP 200: the proxy's health gates permit traffic.
- [ ] The model request returns the expected backend response body.
- [ ] Its `BackendHost` response header identifies your selected backend.

> [!TIP]
> A readiness HTTP 503 before backend setup is the signal to connect a backend. After configuration, repeat the check; if it stays at 503, inspect [health status](../reference/health-endpoints.md). For a direct-mode host, use the model response to verify credentials because that host is not actively probed.

For more diagnostic signals, follow [Verify SimpleL7Proxy](verify.md).

## What next?

You now have a proxy that forwards requests to a backend. [Inspect request details](companionapp-request-details.md) to follow its processing, or explore the [CompanionApp guides](companionapp-visual-guide.md) for routing, pricing, and reports. Before sharing access, [configure security](../how-to/configure-security.md); use the [configuration reference](../reference/configuration.md) when you need more control.
