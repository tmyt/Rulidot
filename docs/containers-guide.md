# Containers, Aspire & Testcontainers

Rulidot pulls OCI (Docker) images and runs each container inside its own lightweight Linux micro-VM — in pure .NET, with no Docker Desktop, no external daemon, and no hypervisor required.

- **Image format:** `linux/arm64` variants from Docker Hub, `ghcr.io`, `mcr.microsoft.com`, and other OCI registries (using credentials from `docker login`).
- **Storage:** Layers are converted once into read-only `erofs` images and shared across containers under an overlay root (stored in `RULIDOT_CONTAINERS_DIR`, default `~/.local/share/rulidot/containers`).
- **Features:** Named volumes, bind mounts, tmpfs, `cp` in/out, published TCP and UDP ports, user-defined container networks with DNS resolution by name/alias/IP (TCP & UDP), `host.docker.internal` to reach host loopback, interactive TTYs (`-it`, detach/attach), health checks, restart policies, and a Docker Engine API 1.48 server.

For architectural details, see [Containers: Research & Design](containers.md).

---

## Aspire Without Docker (`Rulidot.Aspire.Hosting`)

Run an Aspire AppHost's containers directly inside the AppHost process — no Docker installation and no separate daemon needed.

1. Add the package to your AppHost project:

```bash
dotnet add package Rulidot.Aspire.Hosting
```

2. Call `UseRulidotContainers()` in `AppHost.cs`:

```csharp
var builder = DistributedApplication.CreateBuilder(args);
builder.UseRulidotContainers();

var cache = builder.AddRedis("cache");
builder.AddContainer("web", "nginx", "alpine")
    .WithHttpEndpoint(targetPort: 80)
    .WithReference(cache)
    .WaitFor(cache);

builder.Build().Run();
```

How it works:
- Starts Rulidot's `ContainerEngine` and Docker Engine API inside the AppHost process (in run mode only; publishing is untouched).
- Places Rulidot's Native AOT `docker` CLI shim (`rulidot/bin/docker`) beside the AppHost for Aspire's orchestrator (DCP).
- Disables Aspire's container tunnel automatically; containers reach host services via `host.docker.internal`.
- Shares the same local image store as `rulic` by default, so pulled images are reused.

### Switching Back to Docker or Configuring Options

Disable Rulidot for a run (for example, on a CI agent with Docker) via configuration or environment variable:

```bash
dotnet run -- --Rulidot:Containers:Enabled=false
# or:
Rulidot__Containers__Enabled=false aspire run
```

Configuration section `Rulidot:Containers` (or `UseRulidotContainers(options => ...)`):
- `Enabled` (`bool`, default `true`)
- `StoreDirectory` (`string?`) — overrides `ContainerEngineOptions.StoreDirectory`
- `KernelPath` (`string?`) — overrides `ContainerEngineOptions.KernelPath`
- `DockerCliDirectory` (`string?`) — custom directory for the `docker` shim
- `StopTimeout` (`TimeSpan`, default `10s`) — grace period when stopping persistent containers on AppHost exit

MSBuild property `RulidotDockerCli` controls which shim is copied beside the AppHost: `auto` (default, Native AOT where available), `native`, `framework`, or `false`.

See the complete sample in [`samples/Rulidot.Aspire.Sample`](../samples/Rulidot.Aspire.Sample).

---

## Testcontainers Without Docker (`Rulidot.Testcontainers`)

Run existing [Testcontainers for .NET](https://dotnet.testcontainers.org) tests on Rulidot in-process without changing test code or installing Docker.

1. Add the package to your test project (requires Testcontainers 4.14.0+):

```bash
dotnet add package Rulidot.Testcontainers
```

2. Run your tests as usual:

```csharp
await using var postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
await postgres.StartAsync(); // runs on Rulidot
```

How it works:
- The package compiles a `[ModuleInitializer]` into the test project that starts Rulidot's `ContainerEngine` and Docker Engine API before any test runs, and sets `DOCKER_HOST`.
- Testcontainers' Ryuk resource reaper is emulated directly by Rulidot's Engine API server.
- Resources created by a test run are cleaned up on process exit (and orphaned resources from killed processes are cleaned up on the next run).

### Controlling Auto-Start

- **Switch back to Docker at runtime:** set `RULIDOT_TESTCONTAINERS=false` (or `0`).
- **Start manually with custom options:** set `<RulidotTestcontainersAutoStart>false</RulidotTestcontainersAutoStart>` in the `.csproj` and call `RulidotTestcontainers.Start(new RulidotTestcontainersOptions { ... })` before Testcontainers is first touched.

> **Note:** If `~/.testcontainers.properties` sets `tc.host` or `docker.tls`, it takes precedence over `DOCKER_HOST` and `RulidotTestcontainers.Start` will throw an explanatory error.

---

## The `rulic` CLI

`rulic` provides a familiar Docker-like CLI. Containers run in isolated helper processes (so detached containers outlive the CLI command) and resume from a saved template micro-VM created by the first container of that shape (~3× faster than booting from scratch; set `RULIDOT_CONTAINERS_TEMPLATES=0` to boot every machine fresh).

Global options before the subcommand:
- `--hypervisor off|auto|required` (or `RULIDOT_HYPERVISOR`) — run container micro-VMs using the host hypervisor (default: `off`).
- `--hypervisor-mode latency|efficiency` (or `RULIDOT_HYPERVISOR_MODE`) — hypervisor mode (default: `latency`).

Example: `rulic --hypervisor auto run --rm alpine uname -a`.

### Installation

Run directly without installing using .NET 10's `dnx`:

```bash
dnx rulic -- run --rm -it alpine
dnx rulic -- daemon
```

Or install as a global .NET tool:

```bash
dotnet tool install -g rulic
```

Or download a standalone single-file binary from [GitHub Releases](https://github.com/mayuki/Rulidot/releases), or run from source:

```bash
alias rulic='dotnet run --project src/Rulidot.Containers.Cli -c Release --'
```

### Common Commands

```bash
# Images
rulic pull redis:7-alpine
rulic images
rulic load -i image.tar                # docker save's archive, or an OCI layout (plain, gzip or zstd)
docker save myapp:1 | rulic load       # from stdin; also docker load against rulic daemon

# Run & interactive shells (Ctrl+P Ctrl+Q detaches; rulic attach re-attaches)
rulic run --rm alpine sh -c 'cat /etc/os-release; id'
rulic run --rm -it alpine

# Foreground services (Ctrl+C stops the container)
rulic run --rm -e POSTGRES_PASSWORD=pw -p 5432:5432 postgres:17-alpine

# Detached containers with restart policies and health checks
rulic run -d --name cache -p 6379:6379 --restart unless-stopped --health-cmd 'redis-cli ping' redis:7-alpine
rulic exec cache redis-cli ping
rulic exec -it cache redis-cli
rulic ps            # shows "Up 10 seconds (healthy)"
rulic logs cache
rulic stop cache && rulic rm cache

# Volumes, bind mounts, and copying files
rulic run -d --name db -e POSTGRES_PASSWORD=pw -v pgdata:/var/lib/postgresql/data postgres:17-alpine
rulic run --rm -v "$PWD":/src:ro alpine ls /src
rulic cp ./init.sql db:/tmp/
rulic cp db:/var/lib/postgresql/data/postgresql.conf .
rulic volume ls

# User-defined networks & host loopback access
rulic network create app
rulic run -d --name api --network app --network-alias backend nginx:alpine
rulic run --rm --network app alpine wget -qO- http://backend/ | head -4
rulic run --rm alpine wget -qO- http://host.docker.internal:8000/
```

---

## Bundles: an Image as One Executable (`rulic bundle`)

`rulic bundle` writes Rulidot and an image into one executable. Running it is `rulic run --rm` of the image: its arguments go to the container, and its stdin/stdout, terminal and exit code are the container's. Nothing is installed or extracted.

```bash
rulic bundle busybox -o busybox.exe
./busybox.exe ls -la                 # the arguments replace the image's CMD
echo hi | ./busybox.exe wc -c

rulic bundle nginx:alpine -p 8080:80 -o nginx.exe
./nginx.exe                          # Ctrl+C stops it

rulic bundle python:alpine --entrypoint python3 -v .:/work -w /work -o python.exe
./python.exe script.py               # runs in the current directory
```

### Making one

`rulic bundle IMAGE [OPTIONS] -o FILE [-- COMMAND...]` takes `rulic run`'s options (`-e`, `-p`, `-v`, `-w`, `--entrypoint`, `-m`, `--cpus`, ...) as the bundle's defaults, and:

| Option | |
|---|---|
| `--name NAME` | Its name, for messages and its data directory (default: the file's) |
| `--templates` | Resume its machine from a template in the cache: about 0.1 s faster, ~35 MB of cache |
| `--runtime-options all\|env\|none` | What a run may change (default `all`) |
| `--data-dir user\|exe\|PATH` | Where its volumes are kept (default `user`) |
| `--stub FILE` | Another platform's `rulic` to make it for (Linux or Windows) |

It needs the Native AOT `rulic` (a release binary, the .NET tool where it is Native AOT, or `dotnet publish -p:PublishAot=true src/Rulidot.Containers.Cli`). macOS bundles are not made yet.

### Running one

| | |
|---|---|
| Arguments | All go to the container, except a first `--rulidot`: `nginx.exe --rulidot -m 2g -p 9090:80 -- nginx -t` |
| Environment | `RULIDOT_BUNDLE_OPTIONS="-m 2g -p 9090:80"` |
| About it | `--rulidot --info`, `--help`, `--version`, `--licenses`, `--verify` |
| Ports | `-p 8080:80` as in Docker; `-P` the image's ports on 127.0.0.1; `-p auto` whatever it listens on |
| Data | Its own disk is thrown away at exit; named volumes stay in `~/.local/share/rulidot/bundles/NAME/` (`%LOCALAPPDATA%\Rulidot\bundles\NAME`) |
| Host access | Host paths (`-v ..:/data`) and variables (`-e TOKEN`) the bundle uses are asked for first: `[y]es`, `[a]lways`, `[N]o`. Without a terminal: `--rulidot --allow-host-access` or `RULIDOT_BUNDLE_ALLOW_HOST_ACCESS=1` |

Relative paths in `-v` are resolved where the bundle runs. See [Bundles: Research & Design](bundles.md) for the file format and the design.

---

## Docker Engine API Daemon (`rulic daemon`)

`rulic daemon` exposes a Docker Engine API 1.48 server (over a Unix socket, Windows named pipe, or TCP) compatible with the standard `docker` CLI, Testcontainers, and Aspire:

```bash
rulic daemon &   # prints DOCKER_HOST and keeps a warm helper process ready
export DOCKER_HOST=unix://$HOME/.local/share/rulidot/containers/run/docker.sock

docker run --rm -p 8080:80 -d --name web nginx:alpine
curl -s localhost:8080 | head -4
docker exec web nginx -v
docker logs web
docker rm -f web
```

Running Aspire against `rulic daemon` using the standard `docker` CLI (see [`samples/Rulidot.Containers.AspireCheck`](../samples/Rulidot.Containers.AspireCheck)):

```bash
export ASPIRE_CONTAINER_RUNTIME=docker ASPIRE_ENABLE_CONTAINER_TUNNEL=false
cd samples/Rulidot.Containers.AspireCheck && aspire run
```

---

## Using `Rulidot.Containers` from .NET

```csharp
using Rulidot.Containers;

await using var engine = await ContainerEngine.OpenAsync();
await engine.Images.PullAsync("redis:7-alpine");

await using var redis = await engine.Containers.CreateAsync(new ContainerSpec
{
    Image = "redis:7-alpine",
    Ports = [new PortBinding(6379)], // binds to a free host port
});

await redis.StartAsync();
int hostPort = redis.GetHostPort(6379);
var ping = await redis.ExecAsync(["redis-cli", "ping"]);
```

Key `ContainerEngineOptions`:
- `StoreDirectory` — defaults to `RULIDOT_CONTAINERS_DIR` or `~/.local/share/rulidot/containers`
- `Precompile` — `true` by default (precompiles the kernel once for fast micro-VM boot)
- `ShareImageLayers` — `true` by default (disable with `RULIDOT_CONTAINERS_SHARED_LAYERS=0`)
- `Credentials` — defaults to `DockerConfigCredentials` (`~/.docker/config.json`)
- `InsecureRegistries` — defaults to comma-separated `RULIDOT_INSECURE_REGISTRIES` (loopback registries are allowed automatically)

---

## Limitations

- **`linux/arm64` images only:** Images without an ARM64 variant (such as `mcr.microsoft.com/mssql/server` or the classic Cosmos DB emulator) cannot run.
- **No `docker build`:** Pulling and running pre-built OCI images is supported; building images from Dockerfiles is not yet implemented.
- **No IPv6** inside container networks.
- **Bind mounts** go over 9P2000.L (files appear as UID 1000 and `chown` is ignored).
- **`rulic top`** is not yet implemented.
