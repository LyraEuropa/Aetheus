# Aetheus.Telemetry

`Aetheus.Telemetry` is an optional convenience layer over the official OpenTelemetry .NET SDK. It emits
standard OTLP/HTTP protobuf, so an application using only official OpenTelemetry packages is equivalent.

The `.nupkg` is distributed exclusively through the internal Aetheus NuGet registry. Configure the
private source and its runtime credential as documented in
[`docs/runbooks/package-registry.md`](../../docs/runbooks/package-registry.md); it is never published to
nuget.org (ADR-037).

```csharp
builder.Services.AddAetheusTelemetry(builder.Configuration);
```

Configuration lives under `Aetheus:Telemetry`. `Enabled` defaults to `false` and the
`AETHEUS_TELEMETRY_ENABLED` environment variable has final say. Required values when enabled are the
application name/id, the metrics/traces HTTPS endpoints, and the ingestion key. Logs have their own
switch, `EnableLogs` (environment variable `AETHEUS_TELEMETRY_LOGS_ENABLED`), and are disabled until
it is set; their endpoint is required only when they are enabled. Export uses bounded batches, a
three-second timeout, sampling, and never blocks a request on network I/O.

| Runtime | OpenTelemetry | Support |
| --- | --- | --- |
| .NET 11 | 1.21.x | required (the package targets `net11.0` only since 2026-11-27) |

## Request performance (measured by LyraEuropa.Diagnostics)

When telemetry is enabled, the package also exports how long each route takes to answer. The
measurement is the collector of the `LyraEuropa.Diagnostics` package (nuget.org, EUPL-1.2), which
listens to the ASP.NET Core `http.server.request.duration` instrument and keeps the requests of its
window in memory (2 MiB at most, grouped by route template in lower case: no concrete path, identifier
or query value). The window is 24 hours unless the host chose another, through
`LyraPerformance:Window` or by registering the collector itself before `AddAetheusTelemetry`. This
package exports five gauges on the meter `Aetheus.Telemetry.Performance`, one series per `http.route`
(without its leading slash) and `http.request.method`:

| Metric | Unit | Value |
| --- | --- | --- |
| `aetheus.http.server.request.count` | `{request}` | requests of the window |
| `aetheus.http.server.request.duration.p50` | `ms` | median (nearest rank) |
| `aetheus.http.server.request.duration.p95` | `ms` | 95th percentile (nearest rank) |
| `aetheus.http.server.request.duration.p99` | `ms` | 99th percentile (nearest rank) |
| `aetheus.http.server.request.duration.max` | `ms` | slowest request |

A sixth gauge, `aetheus.http.server.request.window` (`s`, no attribute), says how many seconds the kept
requests span: the window at most, less after a restart. A percentile is a request that happened (nearest
rank, no interpolation), so below 20 requests the 95th percentile is the maximum, and below 100 the 99th.

A route's five gauges are exported only for a collection in which its figures changed: an idle route
writes nothing, and a reader keeps each route's newest point.

Aetheus shows them in the Performance tab of the application's Supervision. The window restarts with
the process. Health probes and static assets are not measured. A host that wants the figures without
the export uses `LyraEuropa.Diagnostics` directly (`AddLyraPerformance` for its page, or
`AddLyraPerformanceCollector` and `RequestPerformanceRecorder.Summarize()` for a page of its own); with the
export enabled too, both read the same collector.

## What is sent, with response times on or off

The response times have their own switch, `EnablePerformance` (on by default; environment variable
`AETHEUS_TELEMETRY_PERFORMANCE_ENABLED`, which has the final say):

```json
{ "Aetheus": { "Telemetry": { "EnablePerformance": false } } }
```

Off, no duration of a route, a page or an endpoint leaves through metrics, traces or ASP.NET Core's own request
logs; the Performance tab of the application stays empty. Errors, logs, health and runtime metrics keep working.
Off does **not** hide the routes themselves: see below where they still appear.

### Metrics

| Instruments | On | Off |
| --- | --- | --- |
| `aetheus.http.server.request.*` (the six gauges above) | sent | not measured |
| `http.server.request.duration` (by route) | sent | **not sent** |
| `aspnetcore.components.handle_event.duration`, `.update_parameters.duration`, `.render_diff.duration` (by component, pages included) | sent | **not sent** |
| `aspnetcore.rate_limiting.request.time_in_queue`, `.request_lease.duration` (by policy) | sent | **not sent** |
| `http.server.active_requests` | sent | sent |
| `aspnetcore.routing.match_attempts` (a count **by route**), `aspnetcore.components.navigate` (a count **by route**) | sent | sent |
| `aspnetcore.rate_limiting.requests`, `.active_request_leases`, `.queued_requests` | sent | sent |
| `aspnetcore.diagnostics.exceptions`, `aspnetcore.authorization.attempts`, `aspnetcore.memory_pool.*` | sent | sent |
| `aspnetcore.components.render_diff.size`, `aspnetcore.components.circuit.*`, `signalr.server.*` | sent | sent |
| `kestrel.*` (connections and TLS handshakes, their durations included; no route) | sent | sent |
| `http.client.*`, `dns.lookup.duration` (outgoing calls, by host; with `EnableHttpClientTracing`) | sent | sent |
| `dotnet.*` (with `EnableRuntimeMetrics`), `aetheus.db.*` (when enabled), and the meters the host adds | sent | sent |

An instrument appears only once the application records it.

A view of the host that renames a response time does not let it out: the package recognises it by its meter and its
unit (`s`), which a view does not change. So, off, every duration in seconds of the meters
`Microsoft.AspNetCore.Hosting`, `.Components`, `.Components.Lifecycle` and `.RateLimiting` stays home, one added by a
later .NET included.

### Sign-in instruments, whatever the settings

A reader of the metrics must not learn that a right password or code was among refused attempts. Of the
`Microsoft.AspNetCore.Identity` and `Microsoft.AspNetCore.Authentication` meters, only these are sent:
`aspnetcore.identity.user.create.duration`, `aspnetcore.identity.user.delete.duration`,
`aspnetcore.identity.sign_in.sign_outs`, `aspnetcore.identity.sign_in.two_factor_clients_forgotten`,
`aspnetcore.authentication.challenges` and `aspnetcore.authentication.forbids`. Never sent, among others:
`aspnetcore.identity.user.check_password_attempts`, `.verify_token_attempts`, `.generated_tokens`,
`.update.duration` (its `update_type` says whether a failure was counted or cleared),
`aspnetcore.identity.sign_in.authenticate.duration`, `.check_password_attempts`, `.sign_ins`,
`.two_factor_clients_remembered`, and `aspnetcore.authentication.authenticate.duration`, `.sign_ins`, `.sign_outs`
(a right password of a two-factor account reads the "remember this device" cookie, signs in or signs out the
external cookie). An instrument added to these two meters by a later .NET, or renamed by a view of the host, is not sent
until this package lists it.

These instruments are removed from what this package exports; an exporter the host adds still receives them.

What this does not cover: the request metrics and traces still carry the status code of each route, so a sign-in
route that answers differently on success (a redirect) still says so; with logs on, ASP.NET Core and the
application may log a sign-in at `Information`.

### Traces and logs

| | On | Off |
| --- | --- | --- |
| Request, outgoing call and host activity spans | sampled (`TraceSampleRatio`) | **not sent**, except the failed ones |
| Failed spans (error status or `exception` event), which feed the error list | sent with their duration | sent **without duration**: their start, their end and their events are at the same instant |
| Logs (opt-in) | sent | sent, except the four categories below, from `Warning` only |

The categories held back below `Warning` are `Microsoft.AspNetCore.Hosting.Diagnostics` ("Request finished ... ms"),
`Microsoft.AspNetCore.Routing.EndpointMiddleware` ("Executing" then "Executed endpoint"),
`Microsoft.AspNetCore.Mvc` (actions and Razor Pages, with their milliseconds) and
`Microsoft.AspNetCore.HttpLogging`. They are held back by the exporter of this package, whatever the host puts in front
of the OpenTelemetry log provider. No logger filter is added: the levels the host sets are kept (a category set to
`None` or `Error` stays so), and the console, another OpenTelemetry log exporter of the host or a provider that wraps
the one of OpenTelemetry still receive these logs. A wrapper that counts or limits what is sent counts them too; a
host that wants them out of its count sets their level itself, under `Logging:OpenTelemetry:LogLevel`.

The duration of a failed span is removed from the message sent to Aetheus, never from the span: a trace exporter of
the host receives the real times. That message is sent uncompressed, whatever `OTEL_EXPORTER_OTLP_COMPRESSION` says.
Its batches follow `BatchExportActivityProcessorOptions`; `OtlpExporterOptions.BatchExportProcessorOptions` is not read
with response times off. If the package cannot read it, it is not sent, and a warning (category `Aetheus.Telemetry.Traces`, once an hour at
most) says so.

No message carries a duration, but with logs on the duration of a **failed** request can still be deduced: its span
keeps its real start (unless it has events: it is then placed at the last one), and ASP.NET Core's log of the unhandled
exception, whose text depends on `UseExceptionHandler`, leaves with its own time and the same trace id. With traces
alone, failed child spans keep their own start too, which gives a lower bound. For a successful request, only the
application's and its libraries' logs (HttpClient and EF Core log their own milliseconds) can give or hint at a
duration. To avoid the first and the last, turn logs off (`EnableLogs` to `false`); a deployment by Aetheus sets `AETHEUS_TELEMETRY_LOGS_ENABLED=true`, which applies
unless the application's configuration sets `EnableLogs`.

Where routes still appear with response times off: the two route counts above, the name, `http.route` and
`url.path` of a failed request's span, and the `RequestPath` scope of the logs. Other logs are sent as the
application writes them, with their timestamps: a duration the application (or a library such as a request logger)
logs itself is not removed. A host that must not send any of it turns logs off.

## Upgrading from 1.4.0

- With `EnablePerformance` off, 1.4.0 still sent `http.server.request.duration` by route and the request traces.
  1.4.1 sends neither (see "What is sent").
- Whatever the settings, the sign-in instruments that tell the result of a password or code check are no longer sent.

## Upgrading from 1.3.x

Since 1.4.0 the collector is the one of `LyraEuropa.Diagnostics` 1.0.0 or later, formerly `OmniEurope.Diagnostics`.

- A host that registers the collector or a performance page itself moves to `LyraEuropa.Diagnostics` in the same
  change (`AddLyraPerformanceCollector`, `AddLyraPerformance`). Left on `OmniEurope.Diagnostics`, it runs a second
  collector beside the one of this package and keeps the requests twice.
- The window setting is `LyraPerformance:Window`. `OmniPerformance:Window` (and `OmniPerformance__Window`) is still
  read; the new name wins when both are set.
- The metrics, the meter name and the `Aetheus` configuration keys do not change.

## Database size (PostgreSQL)

Off by default. A host turns it on by handing over a connection it already has:

```csharp
builder.Services.AddAetheusTelemetry(builder.Configuration, options =>
    options.DatabaseSize.UsePostgreSql(() => new NpgsqlConnection(connectionString)));
```

Every `IntervalMinutes` (15 by default, 5 to 1440) the package reads, from the PostgreSQL catalog only,
the size of the database and of its `TopTables` largest tables (20 by default, 1 to 100), and exports
three gauges on the meter `Aetheus.Telemetry.Database`:

| Metric | Unit | Attributes | Value |
| --- | --- | --- | --- |
| `aetheus.db.size` | `By` | `db.namespace` | `pg_database_size(current_database())` |
| `aetheus.db.table.size` | `By` | `db.schema.name`, `db.collection.name` | `pg_total_relation_size` (heap, indexes, TOAST) |
| `aetheus.db.table.rows` | `{row}` | `db.schema.name`, `db.collection.name` | `pg_class.reltuples`, absent before the first `ANALYZE` |

No row of a table is ever read. Each measurement is exported once, at the first collection after it was
taken. Both `IntervalMinutes` and `TopTables` live under `Aetheus:Telemetry:DatabaseSize`; the
`AETHEUS_TELEMETRY_DATABASE_SIZE_ENABLED` environment variable has the final say, and turning it on
without a connection fails at startup. A measurement that fails transiently (a connection timeout, a
dropped connection) is logged at `Information`; three transient failures in a row, or any other failure
(authentication, permission), are logged at `Warning`, and the next success after a warning says so at
`Information`. Aetheus shows the figures in the Database tab of the
application's Supervision.

## Metric send interval

The metrics are sent at the interval Aetheus keeps for the application's project (its « Conservation des
données » setting: 15, 5 or 1 minute by profile). At startup, then every 15 minutes, the package reads
`GET {metrics endpoint}/../configuration` with its ingest key and applies `metricExportIntervalSeconds`
(kept between 10 s and 1 h). Until it has an answer, and when the server gives none (an older Aetheus
answers 404, a network failure), it keeps the OpenTelemetry default: 60 s, or `OTEL_METRIC_EXPORT_INTERVAL`
in milliseconds. A version of the package that predates this keeps its own interval; Aetheus accepts both.

## Export on request (1.2.2)

Between two exports, every 30 seconds, the package asks `GET {metrics endpoint}/../configuration/export-request`
with its ingest key whether a user asked, from the Supervision of Aetheus, for the telemetry now. Aetheus answers
200 with a request identifier once, to the first poll after the request, then 204; the package then sends its
metrics at once and keeps its periodic schedule. Any other answer (an older Aetheus answers 404, a network failure)
changes nothing. Aetheus shows the request as received when the metrics export arrives; a package older than
1.2.2 never asks, so the request stays unanswered and Aetheus says so.

## Refused ingest key

When Aetheus answers an export or the configuration read with 401 or 403, the ingest key is no longer
valid for the application (rotated, expired, or from another environment). That answer is permanent: the
package stops sending with that key, logs one warning naming the endpoint (never the key), and tries once
more after one hour. A different key resumes sending at once; 429 and 5xx answers are transient and keep
the usual retry. Every request carries a `User-Agent` token naming the package, the service and the
application id, so a stale emitter can be found in Aetheus' refusal log.

The package composes with additional official instrumentations configured by the host. Both registration
paths use the same `OpenTelemetryBuilder`, so an application may call `AddOpenTelemetry()` before or after
the Aetheus helper without creating a proprietary provider. Calling `AddAetheusTelemetry` more than once
is idempotent.

The equivalent language-neutral resource attributes are `service.name`, `service.version`,
`deployment.environment.name`, and `aetheus.application.id`. See the Aetheus monitoring runbook for the
manual SDK configuration.

An application that does not want the Aetheus package can send the same contract with official packages:

```csharp
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource
        .AddService("portfolio", serviceVersion: "1.2.3")
        .AddAttributes([
            new("deployment.environment.name", "production"),
            new("aetheus.application.id", 42)
        ]))
    .WithTracing(tracing => tracing
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddOtlpExporter())
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddRuntimeInstrumentation()
        .AddOtlpExporter());
```

Set the standard `OTEL_EXPORTER_OTLP_*_ENDPOINT`, `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`, and
`OTEL_EXPORTER_OTLP_HEADERS=x-aetheus-ingest-key=<key>` environment variables. The same OTLP resource
contract works for Node.js, Java, Python, and other official OpenTelemetry SDKs.
