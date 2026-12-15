# Run SimpleL7Proxy

Start SimpleL7Proxy, connect one backend, and confirm that a request reaches it.

## TL;DR

1. **Choose:** deploy to Azure for a hosted environment, or run locally to try a release or develop changes.
2. **Connect:** add one backend through CompanionApp, App Configuration, or environment variables.
3. **Verify:** send a model request and confirm its response and `BackendHost`.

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

## Connect a backend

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
<tr>
<td><a href="companionapp-add-host.md">Add a host in CompanionApp</a></td>
<td><a href="../how-to/configure-app-configuration.md">Update App Configuration</a></td>
<td><a href="../reference/backend-hosts.md">Configure host environment variables</a></td>
</tr>
</tbody>
</table>

<a id="3-verify"></a>

## Test the backend connection

Choose CompanionApp or curl to send a request through the proxy and test the backend connection.

<table width="100%">
<thead>
<tr>
<th width="50%">CompanionApp</th>
<th width="50%">curl</th>
</tr>
</thead>
<tbody>
<tr>
<td>Use Investigator to select a model and API, send a prompt, and review the response status and duration.</td>
<td>Use the terminal to send a model request and inspect the response and headers.</td>
</tr>
<tr>
<td><a href="companionapp-investigator.md">Test with Investigator</a></td>
<td><a href="verify.md">Test with curl</a></td>
</tr>
</tbody>
</table>

Follow your selected testing guide. If you enabled inbound proxy authentication, include its required credentials.

## What next?

You now have a proxy that forwards requests to a backend. Before sharing access, [configure security](../how-to/configure-security.md).

Explore next:

- [Check backend health](check-backend-health.md) for probes and diagnostic reports.
- [Inspect request details](companionapp-request-details.md) to follow request processing.
- [Use CompanionApp](companionapp-visual-guide.md) for routing, pricing, and reports.
- [Configuration reference](../reference/configuration.md) for advanced settings.
