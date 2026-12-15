# Get a Model Endpoint

Choose a model endpoint and collect the connection details SimpleL7Proxy needs to send requests to it.

## TL;DR

1. **Choose:** use the included LLM Simulator for testing, Foundry for a real model, or APIM for access through a gateway.
2. **Prepare:** start or obtain the endpoint, then collect its URL, model/API details, and authentication requirements.
3. **Recognize success:** send a model request to the endpoint and receive its expected response before connecting it to the proxy.

## What do I need?

**Every endpoint needs a provider and a way to authenticate to it.** The provider serves the model API; authentication determines whether requests are allowed. The included simulator uses anonymous access for local testing, so it needs no provider account or model credentials.

Collect the endpoint URL, a model or deployment name, the request path and API version when required, and the credentials or identity the endpoint accepts. Use an address reachable from the proxy: a local address on your computer is not reachable as `localhost` from an Azure-hosted proxy.

> [!NOTE]
> Backend authentication lets the proxy call the endpoint. It is separate from authentication that controls who can call the proxy.

## Which endpoint fits my scenario?

<table width="100%">
<thead>
<tr>
<th width="33%">LLM Simulator</th>
<th width="34%">Foundry</th>
<th width="33%">API Management (APIM)</th>
</tr>
</thead>
<tbody>
<tr>
<td><strong>Use for:</strong> testing forwarding without a model account.</td>
<td><strong>Use for:</strong> calling a real deployed model directly.</td>
<td><strong>Use for:</strong> calling model backends through a gateway and its policies.</td>
</tr>
<tr>
<td><strong>Need:</strong> the simulator included in this repository; local execution requires .NET 9 SDK and Azure Functions Core Tools v4.</td>
<td><strong>Need:</strong> access to an Azure subscription and permission to use or create a model deployment.</td>
<td><strong>Need:</strong> access to an APIM API connected to a working model backend, or an owner who can provide that access.</td>
</tr>
<tr>
<td><strong>Authentication:</strong> local simulator routes allow anonymous requests.</td>
<td><strong>Authentication:</strong> the endpoint's API key or an authorized identity, as supported by that endpoint.</td>
<td><strong>Authentication:</strong> the gateway's required subscription key or accepted identity; APIM also needs access to its backend.</td>
</tr>
<tr>
<td><strong>Tradeoff:</strong> returns canned responses, not generated model output.</td>
<td><strong>Tradeoff:</strong> requires model access and incurs charges for billable usage.</td>
<td><strong>Tradeoff:</strong> adds a gateway to configure and operate; model access is still required behind it.</td>
</tr>
<tr>
<td><a href="#how-do-i-use-the-included-simulator">Use the simulator</a></td>
<td><a href="#how-do-i-get-a-foundry-endpoint">Get a Foundry endpoint</a></td>
<td><a href="#how-do-i-use-an-apim-endpoint">Use an APIM endpoint</a></td>
</tr>
</tbody>
</table>

## How do I use the included simulator?

**Start the simulator to get a local endpoint that returns canned model responses without credentials.** It is included under `test/LLMSimulator`; running the proxy does not start it.

From the repository root, with .NET 9 SDK and Azure Functions Core Tools v4 installed:

```bash
# Start the simulator in its own terminal.
cd test/LLMSimulator
func start
```

Keep that terminal open. The local base URL is `http://localhost:7071`; model routes include `/api`, and the health route is `/api/health`. Press **Ctrl+C** to stop it; run `func start` from the same directory to restart it.

Use the [simulator guide](../../test/LLMSimulator/Readme.md) to choose a model route and copy its request example. It also covers deployment to Azure when the proxy cannot reach your local machine.

> [!TIP]
> If `func` is unavailable or startup reports a missing runtime, check the simulator guide's local prerequisites before continuing.

Next, [verify the endpoint](#how-do-i-know-the-endpoint-is-ready).

## How do I get a Foundry endpoint?

**Use a deployed model in Foundry and obtain the endpoint's connection details.** This gives you a real model service rather than simulated output.

1. Open Foundry with access to the Azure subscription and resource you intend to use.
2. Select an existing model deployment, or deploy an available model.
3. From that deployment's connection details and sample request, collect the endpoint URL, model or deployment name, request path, and API version when required.
4. Choose authentication supported by that endpoint: obtain its API key, or authorize the identity the proxy will use.

For an Azure OpenAI endpoint using managed identity, the proxy's identity needs the **Cognitive Services OpenAI User** role on the model resource. Other endpoint types can have different authentication requirements; use the requirements shown for your selected deployment.

> [!TIP]
> If no model deployment is available, obtain access from the resource owner or use the simulator while model access is arranged.

Next, [verify the endpoint](#how-do-i-know-the-endpoint-is-ready). Then use [Connect an endpoint](connect-endpoint.md) for the proxy's API-key or managed-identity setup.

## How do I use an APIM endpoint?

**Obtain an APIM API that already routes to a model backend, or configure one before connecting the proxy.** APIM is the gateway, not the model provider.

1. Ask the API owner for the gateway URL, API path, supported model names, and a working sample request.
2. Obtain the authentication required by that API, such as an APIM subscription key or an accepted identity.
3. Confirm that APIM can authenticate to its model backend. A gateway key grants access to the gateway, not automatically to the model provider.
4. Obtain a probe operation that accepts `GET` and returns a successful response for the proxy's health checks.

If you are configuring the gateway yourself, follow [Connect APIM](connect-apim.md) for the bundled policy and host setup.

> [!TIP]
> If the gateway accepts your credentials but cannot serve a model request, have the API owner check its backend URL, model routing, and backend authentication.

Next, [verify the endpoint](#how-do-i-know-the-endpoint-is-ready).

## How do I know the endpoint is ready?

**Send a model request directly to the chosen endpoint before adding it to the proxy.** Use the simulator's request example, Foundry's deployment sample, or the APIM owner's working request, with the authentication required by that endpoint.

For readers preparing their first backend, this flow shows where each check belongs:

```mermaid
flowchart LR
    A[Choose simulator, Foundry, or APIM] --> B[Collect URL, model/API, and authentication]
    B --> C[Call endpoint directly]
    C --> D[Receive expected model response]
    D --> E[Add backend to proxy]
    E --> F[Call proxy: check response and BackendHost]
```

Worked example for a local simulator:

| Step | Action | Observable result |
|---|---|---|
| 1 | Start the simulator on local port `7071`. | The Functions host lists its routes. |
| 2 | Call `http://localhost:7071/api/health`. | HTTP `200` confirms the simulator responds. |
| 3 | Send the simulator guide's `gpt-4o-mini` request directly to port `7071`. | A canned model response confirms the model route works. |
| 4 | Add the simulator as a backend, then send the request through the proxy. | The canned response and `BackendHost` identify successful forwarding. |

- [ ] The endpoint is reachable from the environment where the proxy will run.
- [ ] A model request succeeds with the selected credentials or identity; for the local simulator, no credentials are needed.
- [ ] The response contains the expected model payload: canned output for the simulator, or output from the selected real backend.

> [!TIP]
> **Connection failure:** check the address and network access. **HTTP 401 or 403:** check credentials, identity permissions, and the endpoint's authentication requirements. **HTTP 404:** compare the model name, request path, and API version with the endpoint's sample.

## What next?

You now have an endpoint and the details needed to call it. [Add it to the proxy](README.md#2-connect) using CompanionApp, App Configuration, or environment variables, then [verify forwarding](README.md#3-verify). Use the [backend host reference](../reference/backend-hosts.md) for advanced connection settings.
