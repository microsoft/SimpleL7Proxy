# Run SimpleL7Proxy

Start SimpleL7Proxy, connect one backend, and confirm that a request reaches it.

## TL;DR

1. **Choose:** deploy to Azure for a hosted environment, or run locally to try a release or develop changes.
2. **Connect:** add one backend through CompanionApp or environment variables.
3. **Verify:** check readiness, then send a model request and confirm its response and `BackendHost`.

<a id="1-run"></a>

## Which run path fits?

**Choose a hosted Azure deployment or a local deployment.** The local deployment guide covers all three local options: .NET source, a source-built Docker image, and a prebuilt Docker image.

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

## How do I start the proxy?

<details>
<summary><strong>Deploy to Azure</strong></summary>

<a id="deploy-to-azure"></a>

We'll deploy the proxy and CompanionApp to Azure Container Apps and end up with a URL for each service. **Use this path to run published images without building source.**

1. Follow [Deploy to Azure Container Apps](container-apps.md), including its prerequisites, and select CompanionApp for deployment.
2. Keep the proxy URL from the deployment output for verification and client requests.
3. Open the CompanionApp URL to configure the proxy.

> [!WARNING]
> The deployment starts with proxy and CompanionApp authentication disabled. While the endpoints are accessible, unauthorized users can send requests or change configuration. Follow CompanionApp's authentication instructions and [secure the proxy](../how-to/configure-security.md) before sharing access; restrict access or stop the apps until those controls are in place.

> [!TIP]
> If deployment fails or your terminal disconnects, [check deployment status](../../deployment/README.md#check-deployment-status) before rerunning it. Azure can continue provisioning after the terminal closes.

**Next:** [connect a backend](#2-connect), then [verify the request path](#3-verify) using your deployed proxy URL.

</details>

<details>
<summary><strong>Local deployment</strong></summary>

<a id="run-locally"></a>

We'll start a proxy on your computer and confirm that its listener responds. **All three local run options are covered in the [local deployment guide](../getting-started-developer/README.md#which-local-run-option-should-i-choose): run source with .NET, build and run with Docker, or run the prebuilt Docker image.** Choose your option there and follow its prerequisites, run commands, and stop/rebuild instructions.

> [!TIP]
> If a source build reports `CS0246` for `IncomingAuthValidator` in `server.cs`, it cannot start the proxy. Use the prebuilt-image option while that source issue is unresolved; building the same checkout in Docker encounters the same compilation error.

After the local guide's liveness check succeeds, return here. Without a backend, readiness can still return HTTP 503; connecting one is the next step.

**Next:** [connect a backend](#2-connect), then [verify the request path](#3-verify) using your local host port.

</details>

<a id="2-connect"></a>

## How do I connect a backend?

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
