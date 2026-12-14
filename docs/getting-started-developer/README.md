# Run the Proxy Locally

Start SimpleL7Proxy locally and verify that its HTTP listener responds before connecting a backend.

## TL;DR

- **Liveness confirms the listener responds; it does not prove that requests can reach a backend.**
- Choose .NET to run your local source changes, or Docker to run the pinned published image.
- Check the listener from a second terminal, then configure a backend and check readiness.

| Setting or example value | Default or selected value | Meaning | Apply a change |
|---|---|---|---|
| `Port` environment variable | Default: `8000` | Proxy listener port; also the container-side port when using Docker | Restart the proxy (cold setting) |
| `HOST_PORT` shell variable | Example: `8000` | Docker host port used by curl; not a proxy setting | Recreate the container with the new publish mapping |
| Container image | Pinned example: `publicnvmacr.azurecr.io/simplel7proxy:v2.3.0` | Published release, not your local checkout | Recreate the container with the selected image |

Units used in this doc: port values are TCP port numbers.

## Prerequisites

**Use Bash for these commands and install only the runtime for your chosen path.**

- Git if you need to clone the repository, and curl to verify the listener.
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) for running from source.
- **Or** [Docker](https://docs.docker.com/get-docker/) with a running daemon for running the published image.

If you choose the source path and do not have a checkout, clone the repository. Otherwise, open your existing repository root; the Docker path does not require a checkout.

```bash
git --version
git clone https://github.com/microsoft/SimpleL7Proxy.git
cd SimpleL7Proxy
```

> [!TIP]
> If a command is not found, install the corresponding prerequisite before continuing. For Docker daemon connection errors, start Docker and confirm that `docker info` succeeds.

## Run Your Local Source Changes

**Run the project from the repository root to build and launch your checkout.**

Set the listener port before starting the process. Keep this terminal open while you verify it from another terminal.

```bash
export Port=8000
dotnet --version
dotnet run --project src/SimpleL7Proxy/SimpleL7Proxy.csproj
```

> [!NOTE]
> If startup reports an address-in-use error, choose an unused `Port` and run the command again. Use that same port for verification.

## Run the Published Container

**Use the published image to run a release without building the repository.**

This image is pinned to release `v2.3.0`; it does not include edits in your local checkout. Use the source path above when testing those edits.

```bash
export Port=8000
export HOST_PORT=8000
docker run --rm --env Port="${Port}" --publish "127.0.0.1:${HOST_PORT}:${Port}" publicnvmacr.azurecr.io/simplel7proxy:v2.3.0
```

The publish mapping is `HOST_IP:HOST_PORT:CONTAINER_PORT`. Binding to `127.0.0.1` keeps this local example on the host's loopback interface. The container-side port must match `Port`; the host port can differ. Dockerfile `EXPOSE` declarations do not set the proxy's listener port.

For example, to use host port `8080` while keeping the proxy on container port `8000`:

| Step | Action | Result |
|---|---|---|
| 1 | Set `Port=8000` and `HOST_PORT=8080` before running the command | Docker publishes `127.0.0.1:8080:8000` |
| 2 | Call `http://127.0.0.1:8080/liveness` | Docker sends the request to the proxy listener on container port `8000` |
| 3 | Call `http://127.0.0.1:8080/readiness` | The response reports readiness separately from listener availability |

> [!TIP]
> If Docker reports that the host port is already allocated, choose an unused `HOST_PORT` and rerun the container command. Keep `Port` unchanged unless you also want to change the listener inside the container.

## Verify the Listener

**Call the probe endpoints from a second terminal using the port reachable from the host.**

Set `HOST_PORT` again because shell variables from the first terminal are not inherited. For the source path, use your selected `Port`; for Docker, use the published host port.

```bash
export HOST_PORT=8000
curl -i "http://127.0.0.1:${HOST_PORT}/liveness"
curl -i "http://127.0.0.1:${HOST_PORT}/readiness"
```

- [ ] `/liveness` returns `200 OK`: the proxy listener responds.
- [ ] With no active backend, `/readiness` returns `503`: the listener is available, but the proxy is not ready to forward requests.
- [ ] After backend setup, `/readiness` returns `200 OK`: startup gates and the backend, backpressure, event-pipeline, and blob-queue checks pass. This does not prove that a particular backend request will succeed.

```mermaid
flowchart TD
    A["curl in the second terminal"] --> B{"Chosen runtime"}
    B -->|Source: selected Port| C["Proxy HTTP listener"]
    B -->|Docker: published HOST_PORT| D["Loopback mapping to container Port"]
    D --> C
    C --> E["/liveness: 200 confirms listener response"]
    C --> F{"Readiness checks pass?"}
    F -->|No: for example, no active backend| G["/readiness: 503"]
    F -->|Yes| H["/readiness: 200"]
```

> [!NOTE]
> Connection refused means curl did not reach a listener: check the first terminal for startup errors and confirm the selected host port. A readiness `503` is an HTTP response, not a connection failure. Configure a backend if none is active; if one is configured, inspect the readiness response and proxy logs for startup or health failures.

Press `Ctrl+C` in the first terminal to stop the proxy. The Docker command removes the container after it exits.

Next, [connect the local LLM Simulator](../getting-started/connect-llm-simulator.md) or [connect an Azure model endpoint](../getting-started/connect-endpoint.md), then repeat the readiness check.

[Back to Contributing](../contributing/README.md)
