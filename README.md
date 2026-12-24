# pinpoint-dotnet

Records what a .NET app does, call by call, with no change to its source or project files, in the trace format of [Pinpoint](https://github.com/multipletwigs/pinpoint). The `usepinpoint` CLI and viewer read the result as they read a Node.js or Go trace.

```sh
git clone https://github.com/the-inconvenience-store/pinpoint-dotnet
dotnet pack pinpoint-dotnet/src/Pinpoint.Tool
dotnet tool install --global --add-source pinpoint-dotnet/artifacts pinpoint-dotnet

cd your-app
pinpoint-dotnet dotnet run        # or: pinpoint-dotnet dotnet test
npx usepinpoint list
npx usepinpoint show
```

```
Shop  POST /orders → 409  6/7 calls
  #1–#2 request › #2 MapPost("/orders")→(Order{Customer:"Bob", Lines:Array(1)}, Checkout{catalog:Catalog{…}, pr…)
    #3 Checkout.PlaceAsync samples/Shop/Checkout.cs:15(Order{Customer:"Bob", Lines:Array(1)}, CancellationToken{…}) ✗ OutOfStockException: poster is out of stock
      #4 Select→ :17(OrderLine{Sku:"poster", Quantity:2})
        #5 Checkout.QuoteAsync :8(OrderLine{Sku:"poster", Quantity:2}, CancellationToken{…}) ✗ from #6
          #6 Checkout.ReserveAsync :22(OrderLine{Sku:"poster", Quantity:2}) ✗ OutOfStockException: poster is out of stock
            Catalog.CountAsync samples/Shop/Catalog.cs:12 ×1 ("poster")
```

Needs the .NET 10 SDK to build and Node.js for the CLI. Traces hold what the app handled. Common credentials are [masked](#what-is-masked), but not everything private can be recognised: keep traces out of version control.

## How it works

| Part | What it does |
| --- | --- |
| `Pinpoint.Weaver` | An MSBuild task that runs after the compiler and rewrites the assembly in `obj/` with Mono.Cecil. Each method reports its arguments, its result or exception, and its end. Libraries that report nothing themselves, such as StackExchange.Redis, are recorded where they are called; other libraries that call them are copied and changed the same way. |
| `Pinpoint.StartupHook` | Loaded before `Main` through `DOTNET_STARTUP_HOOKS`. Turns recording on and listens to what the framework and database clients report about requests, queries and messages. |
| `Pinpoint.Runtime` | Keeps the calls of each trace until it is written, follows them across `await` and threads, and writes `traces.jsonl`, `traces.jsonl.meta.json` and reads `traces.jsonl.control.json`. |

A woven app started without the startup hook records nothing and behaves as before.

### Without the launcher

All `pinpoint-dotnet` does is set two variables. Where a command does not fit, set them yourself. `pinpoint-dotnet --path` prints the directory both files are in:

```sh
# when building
export CustomAfterMicrosoftCommonTargets="$(pinpoint-dotnet --path)/Pinpoint.targets"
# when running
export DOTNET_STARTUP_HOOKS="$(pinpoint-dotnet --path)/Pinpoint.StartupHook.dll"
```

### In Docker

The image has to be built with the weaver on, which needs no change to its Dockerfile: BuildKit can put another image in the place of the SDK image it names. Make one that has the weaver:

```sh
docker build -t pinpoint-sdk -f - "$(pinpoint-dotnet --path)" <<'EOF'
FROM mcr.microsoft.com/dotnet/sdk:10.0
COPY . /pinpoint
RUN echo '{"root":"/src"}' > /pinpoint/pinpoint.json
ENV CustomAfterMicrosoftCommonTargets=/pinpoint/Pinpoint.targets PINPOINT_CONFIG=/pinpoint/pinpoint.json
EOF
```

`root` is where the Dockerfile copies the source to. Then build the app, naming the SDK image exactly as its Dockerfile does. With another name nothing is replaced, and the image is built without recording:

```sh
docker build -t your-app --build-context mcr.microsoft.com/dotnet/sdk:10.0=docker-image://pinpoint-sdk .
```

Run it with the startup hook and a directory for the traces, which the container's user must be able to write to:

```sh
docker run -v "$(pinpoint-dotnet --path):/pinpoint:ro" -v "$PWD/.pinpoint:/traces" \
  -e DOTNET_STARTUP_HOOKS=/pinpoint/Pinpoint.StartupHook.dll -e PINPOINT_OUT=/traces/traces.jsonl your-app
npx usepinpoint list --file .pinpoint/traces.jsonl
```

With Compose, all of it goes in an override file:

```yaml
services:
  your-app:
    build:
      additional_contexts:
        mcr.microsoft.com/dotnet/sdk:10.0: docker-image://pinpoint-sdk
    volumes:
      - /what/pinpoint-dotnet/--path/prints:/pinpoint:ro
      - ./.pinpoint:/traces
    environment:
      DOTNET_STARTUP_HOOKS: /pinpoint/Pinpoint.StartupHook.dll
      PINPOINT_OUT: /traces/traces.jsonl
```

A builder with the `docker-container` driver does not see local images: push `pinpoint-sdk` to a registry it can reach, or use the `docker` driver.

Several processes and containers on one kernel can append to the same file.

## Settings

The nearest `pinpoint.json`, at or above the project directory when building and the working directory when running. It is the file the Pinpoint CLI uses (`root`, `out`, `apps`). A process belongs to the app in `apps` that has its assembly's name, else to the one whose project directory it runs in; with `apps` set, any other process is not recorded.

| Variable | Meaning |
| --- | --- |
| `PINPOINT_CONFIG` | A `pinpoint.json` to use instead of the nearest, for a repository that should not hold one. |
| `PINPOINT_OUT` | The trace file. |
| `PINPOINT_APP` | The app name in traces. Default: the assembly name; for a test host, the test project's. |
| `PINPOINT_EXCLUDE` | When building: source files not to record, as patterns separated by `;` (`src/Data/**;*Dto.cs`). |
| `PINPOINT_BODIES` | `0` leaves out the bodies of outgoing requests, and the arguments and replies of Redis commands. |

With no `pinpoint.json`, code anywhere in the repository is recorded, and the launcher writes `traces.jsonl` where it is run. A test host runs in its output directory, so without the launcher or a `pinpoint.json` set `PINPOINT_OUT`.

`pinpoint detail`, `pause` and `resume` work on the running app, without a restart.

## What is recorded

- **Methods**: sync and async (`Task`, `ValueTask`, `async void`, custom builders), generic methods, local functions, lambdas, and constructors and accessors that call something. A method is `Type.Method`, a constructor `new Type`, a property `Type.Name` or, when it is set, `Type.Name=`. A lambda is named after what it is given to, as in `Select→` or `MapGet("/orders")→`.
- **Iterators** (`yield`), async ones too: each pass is one call, from the first item to the last, which returns how many items there were.
- **Requests**: everything done for one ASP.NET Core request is one trace, under a `request` line.
- **Tests**: every xUnit, NUnit, MSTest or TUnit test is a trace of its own.
- **Startup and background work**: calls with no caller while the process starts are one `[startup]` trace. After that each timer tick, queue job or loop round is its own.
- **Messages and hub calls**: each SignalR hub call, and each message RabbitMQ delivers, is one trace. gRPC calls are requests.
- **Outgoing requests**: `HttpClient`, with up to 64 KB of each body (gzip, deflate and brotli decoded).
- **Databases**: SQL Server, PostgreSQL (Npgsql), MySQL (MySqlConnector), ClickHouse, SQLite and MongoDB, through an ORM or not. The trace format only has requests, so a command has the method `SQL` or `MONGO`, the server and database as its URL, and the statement and its parameters as its request body.
- **Redis**: `StackExchange.Redis` commands, sync, async, batched, in transactions and as Lua scripts, whether the app sends them or a library such as `IDistributedCache` or SignalR. The bodies are the arguments and the reply.
- **Message brokers**: what is published with RabbitMQ and Confluent.Kafka.

Values are described by reading fields. Property getters, `ToString` and LINQ queries of the app are never run, so an entity with lazy loading shows what is loaded.

As in Pinpoint, a call is written in full when it or a call under it threw, sent a request, took 5 ms or had not finished. The rest are counted.

## What is masked

Credentials are replaced with `<masked>` before a trace is written, in arguments, results, errors, URLs, bodies, SQL parameters and Redis values:

- passwords and keys in connection strings (`Password=`, `Pwd=`, `AccountKey=`, `SharedAccessKey=`) and in URLs (`user:password@host`)
- JSON Web Tokens, and what follows `Bearer` or `Basic`
- values whose name ends in `password`, `pwd`, `token`, `secret` or `apiKey`, in JSON, forms, query strings and described objects
- the secrets the process was given, wherever they turn up and whatever is around them: environment variables, and settings from the host's configuration, whose names say they are a password, secret, token, credential or key. They need at least eight characters.
- parameters with such a name, as in `SignIn(string user, string password)`, and what methods like `GetAccessToken` return. The weaver leaves these out, so they are not even kept in memory.

Any other secret that nothing names as one is written as it is. So is personal data. `PINPOINT_EXCLUDE` leaves out the files that handle those, and `PINPOINT_BODIES=0` the HTTP bodies and Redis values, though not SQL statements.

## What is not

- Objects created outside any request, test or background work, unless something under that throws, sends a request or takes 5 ms.
- Constructors and accessors that only set or return fields, finalizers and generated code (`obj/`, `*.g.cs`, `*.Designer.cs`, files marked `<auto-generated>`). Calls made inside them are recorded under whatever called them.
- `Main` and `BackgroundService.ExecuteAsync`, which last as long as the process. What they call is recorded.
- The results of Redis scans (`Keys`, `HashScan` and the like), which are read while they are enumerated; the scan itself is recorded. Calls to Redis, SQLite or Kafka through a delegate made from the method (`Func<…> get = db.StringGetAsync`).
- Libraries' own methods, unless they are built from source with the weaver on.
- `Span<T>`, other ref structs and pointers appear by type, not by value. `out` parameters appear as `<out>`.
- C# projects with portable symbols only (the SDK's default). Other projects build unchanged.

Limits worth knowing:

- Listening for requests makes ASP.NET Core and `HttpClient` create an `Activity` for each, so outgoing requests carry a `traceparent` header even where nothing else had turned that on.
- A background trace older than five seconds in which nothing happens for a second (five, if a thread is blocked in it) is written with its unfinished calls marked `[still running]`; what happens later is a new trace. Requests and tests get a minute.
- A trace that reaches three quarters of a million calls is written as it stands. What it goes on to call is not recorded.
- When a million calls are waiting to be written, threads that go on making calls are held up while the writer catches up. Nothing is lost, but the app slows down.
- The full values in one trace stop at about 8 million characters. Calls after that keep the short form.
- A recorded call costs a few hundred nanoseconds. Async calls cost about a microsecond.

### Where it runs

On macOS and Linux, and on Windows as far as could be checked without one: the code that only runs there is tested, but on a Mac.

Single-file and ReadyToRun apps are recorded. Trimmed and Native AOT apps build and run as they would without the weaver, but are not recorded: .NET leaves startup hooks out of them.

The hook and runtime are built for `net8.0`: `DOTNET_STARTUP_HOOKS` reaches every .NET process started from the shell, and a hook built for `net10.0` would stop the older ones from starting. .NET 7 and earlier processes cannot start with it.

## Development

```sh
git config core.hooksPath .githooks  # once in each clone
dotnet build                         # analyzers on, warnings are errors
dotnet test tests/Pinpoint.Tests     # weaves tests/Pinpoint.Fixtures and compares it with the original
dotnet pack src/Pinpoint.Tool        # the tool, in artifacts
```

The hooks check what is staged, in a copy under `.git`: `pre-commit` builds what the staged files affect and stops on any finding, `pre-push` runs the tests. Names that must not be published can be listed in `.git/info/private-names`, one regular expression to a line; a commit that holds one is stopped.

`samples/Shop` is a small web app to try it on:

```sh
ASPNETCORE_URLS=http://127.0.0.1:5080 pinpoint-dotnet dotnet run --project samples/Shop
curl 'http://127.0.0.1:5080/orders/mug/quote?quantity=9'
```

## License

[MIT](LICENSE)
