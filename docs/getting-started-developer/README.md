# Run the Proxy Locally

Start SimpleL7Proxy locally and verify that its HTTP listener responds before connecting a backend.

## TL;DR

- Build your checkout with .NET, build it into a Docker image, or run the prebuilt Docker image.
- **Confirm that `/liveness` returns `200 OK` on port `8000`.**
- Next, connect a backend, check readiness, and send a request through the proxy.

## What do I need installed?

**Install the tools for your chosen runtime.**

- For all three paths: Bash to run the examples and curl to verify the listener.
- To build with .NET: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Git to clone the repository.
- To build with Docker: [Docker](https://docs.docker.com/get-docker/) with a running daemon, and Git to clone the repository. The build uses the .NET SDK inside Docker.
- To run the prebuilt image: Docker with a running daemon.

> [!TIP]
> If a command is not found, install the corresponding prerequisite before continuing. For Docker daemon connection errors, start Docker and confirm that `docker info` succeeds.

## How do I run my code changes or try the published image?

**Choose one of three paths; all examples use port `8000`.**

For either build path, open your existing repository root or clone the repository with these commands. To use the prebuilt image, skip to [Run the prebuilt Docker image](#run-the-prebuilt-docker-image).

```bash
git clone https://github.com/microsoft/SimpleL7Proxy.git
cd SimpleL7Proxy
```

### Build and run with .NET

**Use .NET to build and run your checkout directly on your machine.**

Set the listener port before starting the process. Keep this terminal open while you verify it from another terminal.

```bash
export Port=8000
dotnet run --project src/SimpleL7Proxy/SimpleL7Proxy.csproj
```

Press `Ctrl+C` in this terminal when you want to stop the proxy.

> [!NOTE]
> If startup reports an address-in-use error, choose an unused `Port` and run the command again. Use that same port for verification.

### Build and run with Docker

**Use Docker to build your checkout into a local image, then run that image.**

Run these commands from the repository root. The build context is `src`, which includes the proxy and its shared projects.

```bash
docker build --file src/SimpleL7Proxy/Dockerfile --tag simplel7proxy:local src
export Port=8000
export HOST_PORT=8000
docker run --rm --env Port="${Port}" --publish "127.0.0.1:${HOST_PORT}:${Port}" simplel7proxy:local
```

Rebuild the image after editing the source, then rerun the container to try your changes. Press `Ctrl+C` to stop it; `--rm` removes the container after it exits.

> [!TIP]
> If Docker reports a missing build input, confirm that you are in the repository root and that the build command ends with `src`.

### Run the prebuilt Docker image

**Run release `v2.3.0` using the published container image.**

```bash
export Port=8000
export HOST_PORT=8000
docker run --rm --env Port="${Port}" --publish "127.0.0.1:${HOST_PORT}:${Port}" publicnvmacr.azurecr.io/simplel7proxy:v2.3.0
```

`Port` sets the listener inside the container; `HOST_PORT` selects the port you call from your host. The mapping binds to `127.0.0.1` for local access. To use host port `8080`, set `HOST_PORT=8080` before running the command.

Press `Ctrl+C` in this terminal to stop the proxy. The `--rm` option removes the container after it exits.

> [!TIP]
> If Docker reports that the host port is already allocated, choose an unused `HOST_PORT` and rerun the container command. Keep `Port` unchanged unless you also want to change the listener inside the container.

## How do I know it worked?

**A `200 OK` response from `/liveness` confirms that the proxy is responding.**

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

Next, [connect the local LLM Simulator](../getting-started/connect-llm-simulator.md) or [connect an Azure model endpoint](../getting-started/connect-endpoint.md), then repeat the readiness check.

[Back to Contributing](../contributing/README.md)
