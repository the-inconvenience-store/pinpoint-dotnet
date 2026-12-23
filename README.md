# pinpoint-dotnet

Zero-code-change execution tracer for .NET 10, emitting the flat JSONL trace format consumed by [Pinpoint](https://github.com/multipletwigs/pinpoint) (`usepinpoint` CLI and browser viewer).

Designed for tracing .NET services and xUnit test runs without forking Pinpoint or modifying application source or project files.

## Pinpoint Trace Contract

Pinpoint has no daemon or database — the CLI (`pinpoint list/show/call/find/top/diff`) and browser viewer (`pinpoint view`) read three flat files on disk:

- `traces.jsonl` — one `TraceRecord` JSON object per line:
  - Top-level fields: `wall` (ISO timestamp), `app`, `startup`, `inbound` (`{ method, url }`), `status`, `calls`, `kept`, `ms`, `cut`, `name`, `detail`, and `tree` (`TraceNode`).
  - `TraceNode`: `fn` (`{ file, line, name }`), `t` (ms offset from root), `dur` (ms), `async`, `args`, `ret`, `err`, `full` (`{ args?, out? }`), `late`, `open`, `edges` (outgoing HTTP calls with `kind`, `method`, `url`, `t0`, `tHeaders`, `tEnd`, `status`, `error`, `rpc`, `reqBody`, `resBody`), `children`, `hidden` (collapsed quick calls with first/last samples), `hiddenCalls`, `hiddenInside`.
  - Spine-keep pruning: calls that threw, made I/O, took >= 5 ms, or remain open are written in full; quick calls are counted and sampled on their nearest kept ancestor.
- `traces.jsonl.meta.json` — `{ stats, sites }`: recorder stats and the table of instrumented `Site` entries (`{ file, line, name }`).
- `traces.jsonl.control.json` — `{ rules, paused }`: polled by file mtime for live `pinpoint detail` (full/min-ms/fn/url rules) and `pinpoint pause` / `pinpoint resume`.

## Planned Architecture

Target runtime: **.NET 10** (`net10.0`, ASP.NET Core / Kestrel, xUnit).

1. **`Pinpoint.Runtime`**
   - Fixed-size ring buffer of call slots and `AsyncLocal<ulong>` call-stack propagation across `async/await` and thread-pool hops.
   - Spine-keep pruning, side-effect-free value previewer (backing fields only — never invokes property getters to avoid triggering lazy ORM loads), and thread-safe JSONL + `.meta.json` emission.
   - Live `.control.json` mtime polling for `detail` rules and `pause`/`resume`.
2. **`Pinpoint.StartupHook`**
   - Loaded before `Main()` via `DOTNET_STARTUP_HOOKS` with zero `.csproj` or source edits.
   - Subscribes to `DiagnosticListener` for ASP.NET Core inbound requests (`Microsoft.AspNetCore.Hosting.HttpRequestIn.Start/Stop`) and outgoing `HttpClient` calls (`HttpHandlerDiagnosticListener`), with optional 64 KB request/response body teeing and SQL edge hooks (`Microsoft.Data.SqlClient`).
3. **`Pinpoint.Weaver`**
   - Post-`CoreCompile` Mono.Cecil IL weaver injected via `CustomAfterMicrosoftCommonTargets` (avoids `TreatWarningsAsErrors` and requires no `.csproj` edits).
   - Reads Portable PDBs for exact `file:line`, weaves sync methods and `async` (`[AsyncStateMachine]`) methods cleanly, skips generated assemblies/files (e.g. ORM-generated data assemblies), and safely handles `ref struct`/`Span<T>` parameters.

## Roadmap

- **MVP**: `Pinpoint.Runtime` + `Pinpoint.StartupHook` (ASP.NET Core inbound + `HttpClient` URL/status/timing) + `Pinpoint.Weaver` (sync + `async Task`/`Task<T>`), wired into `dotnet test` and Dockerized ASP.NET Core services writing to a bind-mounted `.pinpoint/traces.jsonl`.
- **Full parity**: `ValueTask`/generics/closures/ref-struct coverage, 64 KB gzip/br HTTP body teeing (including RestSharp), live `.control.json` support, safe multi-container `.jsonl` appends, background/hosted-service traces, and SQL query edges.
