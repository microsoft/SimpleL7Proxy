# Run the Proxy Locally

Start SimpleL7Proxy locally and verify that its HTTP listener responds before connecting a backend.

## TL;DR

- Build your checkout with .NET, build it into a Docker image, or run the prebuilt Docker image.
- **Confirm that `/liveness` returns `200 OK` on port `8000`.**
- Next, connect a backend, check readiness, and send a request through the proxy.

## Which local run option should I choose?

**Choose an option below to jump to its steps.** All three use Bash, curl, and port `8000` in these examples.

<table width="100%">
  <thead>
    <tr>
      <th width="33.33%">Build with .NET</th>
      <th width="33.33%">Build with Docker</th>
      <th width="33.33%">Run the prebuilt Docker image</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td><strong>Benefit:</strong> Build and run source changes directly on your machine.</td>
      <td><strong>Benefit:</strong> Build and test source changes in a container.</td>
      <td><strong>Benefit:</strong> Try a published release without cloning or building.</td>
    </tr>
    <tr>
      <td><strong>Tradeoff:</strong> Install the .NET SDK on your machine.</td>
      <td><strong>Tradeoff:</strong> Rebuild the image to try source changes.</td>
      <td><strong>Tradeoff:</strong> To try source changes, switch to a build option.</td>
    </tr>
    <tr>
      <td><strong>Install:</strong> <a href="https://dotnet.microsoft.com/download/dotnet/10.0">.NET 10 SDK</a> and Git.</td>
      <td><strong>Install:</strong> <a href="https://docs.docker.com/get-docker/">Docker</a> and Git. Start the Docker daemon; the build uses the .NET SDK inside Docker.</td>
      <td><strong>Install:</strong> <a href="https://docs.docker.com/get-docker/">Docker</a> and start its daemon.</td>
    </tr>
    <tr>
      <td><a href="#build-and-run-with-net">Show .NET steps</a></td>
      <td><a href="#build-and-run-with-docker">Show Docker build steps</a></td>
      <td><a href="#run-the-prebuilt-docker-image">Show prebuilt image steps</a></td>
    </tr>
  </tbody>
</table>

<details>
<summary><strong>Build and run with .NET</strong></summary>

<a id="build-and-run-with-net"></a>

**We'll compile and run the code using .NET and end up with a proxy listening on port `8000`.**

If you already have a checkout, open its root and start at `export Port=8000`. Keep this terminal open while you verify the proxy from another terminal.

```bash
# Download the source and enter the repository.
git clone https://github.com/microsoft/SimpleL7Proxy.git
cd SimpleL7Proxy

# Select the port the proxy will listen on.
export Port=8000

# Restore dependencies, compile the project, and start the proxy.
dotnet run --project src/SimpleL7Proxy/SimpleL7Proxy.csproj
```

Press `Ctrl+C` in this terminal when you want to stop the proxy.

> [!NOTE]
> If `dotnet` is not found, install the .NET 10 SDK. If startup reports an address-in-use error, choose an unused `Port` and run the command again. Use that same port for verification.

[Next: How do I know it worked?](#how-do-i-know-it-worked)

</details>

<details>
<summary><strong>Build and run with Docker</strong></summary>

<a id="build-and-run-with-docker"></a>

**We'll build a Docker image from the code and run it, with the proxy available on host port `8000`.**

If you already have a checkout, open its root and start at `docker build`. Docker runs the .NET build inside the SDK image.

```bash
# Download the source and enter the repository.
git clone https://github.com/microsoft/SimpleL7Proxy.git
cd SimpleL7Proxy

# Build a local image using src, including the proxy and its shared projects.
docker build --file src/SimpleL7Proxy/Dockerfile --tag simplel7proxy:local src

# Select the listener port inside the container and the port on your host.
export Port=8000
export HOST_PORT=8000

# Start the local image and publish the listener on your host's loopback address.
docker run --rm --env Port="${Port}" --publish "127.0.0.1:${HOST_PORT}:${Port}" simplel7proxy:local
```

Rebuild the image after editing the source, then rerun the container to try your changes. Press `Ctrl+C` to stop it; `--rm` removes the container after it exits.

> [!TIP]
> For Docker daemon connection errors, start Docker and confirm that `docker info` succeeds. If Docker reports a missing build input, confirm that you are in the repository root and that the build command ends with `src`.

[Next: How do I know it worked?](#how-do-i-know-it-worked)

</details>

<details>
<summary><strong>Run the prebuilt Docker image</strong></summary>

<a id="run-the-prebuilt-docker-image"></a>

**We'll download and run the prebuilt Docker image, with the proxy available on host port `8000`.**

Keep this terminal open while you verify the proxy from another terminal.

```bash
# Download the published release from the public container registry.
docker pull publicnvmacr.azurecr.io/simplel7proxy:v2.3.0

# Select the listener port inside the container and the port on your host.
export Port=8000
export HOST_PORT=8000

# Start the published image and publish the listener on your host's loopback address.
docker run --rm --env Port="${Port}" \
  --publish "127.0.0.1:${HOST_PORT}:${Port}" \
  publicnvmacr.azurecr.io/simplel7proxy:v2.3.0
```

`Port` sets the listener inside the container; `HOST_PORT` selects the port you call from your host. The mapping binds to `127.0.0.1` for local access. To use host port `8080`, set `HOST_PORT=8080` before running the command.

Press `Ctrl+C` in this terminal to stop the proxy. The `--rm` option removes the container after it exits.

> [!TIP]
> For Docker daemon connection errors, start Docker and confirm that `docker info` succeeds. If Docker reports that the host port is already allocated, choose an unused `HOST_PORT` and rerun the container command.

[Next: How do I know it worked?](#how-do-i-know-it-worked)

</details>

<details>
<summary><strong>How do I know it worked?</strong></summary>

<a id="how-do-i-know-it-worked"></a>

The proxy should now be running. Although it doesn't know about any backends yet, it will respond to the health probes. **Let's test the probes.**

In the second terminal, set `HOST_PORT` to the port curl will call. For the .NET path, use your selected `Port`; for either Docker path, use the published host port.

```bash
export HOST_PORT=8000
curl -i "http://127.0.0.1:${HOST_PORT}/liveness"
curl -i "http://127.0.0.1:${HOST_PORT}/startup"
curl -i "http://127.0.0.1:${HOST_PORT}/readiness"
```

- [ ] `/liveness` returns `200 OK`: the proxy listener responds.
- [ ] Before backend setup, expect `/readiness` to return `503`: connect a backend as the next step.
- [ ] After backend setup, `/startup` and `/readiness` return `200 OK`: continue with a backend request to verify forwarding.

For example, if you selected Docker host port `8080`:

| Step | Action | Expected result |
|---|---|---|
| 1 | Set `HOST_PORT=8080` in the second terminal | curl uses the published host port |
| 2 | Call `http://127.0.0.1:8080/liveness` | `200 OK` confirms that the proxy responds |
| 3 | Call `http://127.0.0.1:8080/readiness` before connecting a backend | `503` identifies backend setup as the next step |

```mermaid
flowchart LR
    A["curl or health monitor"] -->|GET /liveness| L["Is the proxy responding?<br/>200 OK: listener responds"]
    A -->|GET /startup| S["Has the proxy reached a ready state?<br/>200 OK: ready<br/>503: waiting or unhealthy"]
    A -->|GET /readiness| R["Is the proxy ready for traffic now?<br/>200 OK: ready<br/>503: waiting or unhealthy"]
```

> [!NOTE]
> For connection refused, check the first terminal for startup errors and confirm that curl uses the selected host port. For readiness `503`, configure a backend if none is active; otherwise, inspect the readiness response and proxy logs to identify the startup or health check that needs attention.

</details>

## Next steps

**Your proxy is running locally. Next, connect a backend and configure it for your scenario.**

SimpleL7Proxy offers configuration options for backend routing, authentication, request handling, logging, and more. The easiest way to manage these is through the **Companion App**, which saves settings to an **Azure App Configuration** resource that the proxy reads. You can also configure the proxy using environment variables.

This guide covers local startup. Use these guides to continue:

- [Connect a backend](../getting-started/README.md#2-connect), or start with the [local LLM Simulator](../getting-started/connect-llm-simulator.md).
- [Set up the Companion App](../../src/CompanionApp/readme.md#set-up-companionapp) and [connect it to your App Configuration resource](../../src/CompanionApp/configuration.md#configuration-prerequisites).
- Explore the [configuration reference](../reference/configuration.md) and [environment variables](../reference/environment-variables.md).

[Back to Contributing](../contributing/README.md)
