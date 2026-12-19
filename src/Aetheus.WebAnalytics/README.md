# Aetheus.WebAnalytics

`Aetheus.WebAnalytics` provides optional audience measurement without analytical cookies, `localStorage`,
cross-site tracking, or browser fingerprinting. Anonymous unique counts are estimates. Authenticated users
are represented by an application-scoped HMAC and are never sent with their source account identifier.

The `.nupkg` is distributed exclusively through the internal Aetheus NuGet registry. Configure the
private source and its runtime credential as documented in
[`docs/runbooks/package-registry.md`](../../docs/runbooks/package-registry.md); it is never published to
nuget.org (ADR-037). The embedded browser package follows the same internal-only decision for the Aetheus
npm registry.

```csharp
builder.Services.AddAetheusWebAnalytics(builder.Configuration);
// after UseRouting:
app.MapAetheusWebAnalytics();
```

The feature is off by default. `AETHEUS_WEB_ANALYTICS_ENABLED` has final say. When enabled, configure an
HTTPS ingestion endpoint, ingestion key, 32-character pseudonymization key, application/site identifiers,
and, if the application shows the information page `/privacy/audience-measurement`, the three values
described under "Values the information page needs" below.

A host that does not authenticate its visitors (a static server in front of a single-page application)
sets `AcceptDeclaredUserId=true`: the browser event may then carry the contract's `authenticatedUserId`, an
opaque identifier (`^[A-Za-z0-9_-]+$`, never an account name or an e-mail address) that only feeds the
pseudonym derivation. Off by default, and the host's own authentication wins when it has one. Behind a
reverse proxy the host must also call `UseForwardedHeaders`, or every anonymous visitor shares the
proxy's address.

The Razor information page is embedded but remains off until `EnablePrivacyPage=true` is explicitly set by
the application (code or its own `appsettings.json`; there is no environment variable for it). The page is
never served incomplete: when it is enabled but the controller, the contact or the hosting provider resolves
to an empty text, the page answers 404, `AudienceMeasurementLink` renders nothing, `IsPrivacyPageServed` is
false, and one warning logged at startup names the missing variables. Startup is not refused.

The page covers exactly the 24 official languages of the European Union (`bg`, `hr`, `cs`, `da`, `nl`, `en`,
`et`, `fi`, `fr`, `de`, `el`, `hu`, `ga`, `it`, `lv`, `lt`, `mt`, `pl`, `pt`, `ro`, `sk`, `sl`, `es`, `sv`),
selected from the UI culture with English as the fallback. Norwegian (`nb`) is not an EU language and was
removed; Norwegian visitors get English.

An optional "Technical telemetry" section (errors and performance data sent by the application, no content
typed by users) is shown only when the application sets `DeclareTechnicalTelemetry=true` (code or its own
`appsettings.json`, no environment variable). Its hosting is the hosting provider of the page and its retention
is fixed by the package (`AetheusWebAnalyticsDefaults.TelemetryRetentionMonths`, "up to 13 months": the
longest retention Aetheus applies to the telemetry it ingests). The text is translated in all 24 languages.

The Maltese (`mt`) texts were machine-written and still need a review by a native speaker.

### Values the information page needs

Each value has a default held in one place, `AetheusWebAnalyticsDefaults` (empty today: the real
defaults are still to be provided), and one environment variable overrides it. An empty or blank variable
means "use the package default"; for the log retention, a value that is not a positive whole number counts
as absent.

| Variable | Option | Needed by | Meaning |
|---|---|---|---|
| `AETHEUS_WEB_ANALYTICS_CONTROLLER_NAME` | `ControllerName` | both pages | Legal name of the data controller (responsable). |
| `AETHEUS_WEB_ANALYTICS_CONTACT` | `Contact` | both pages | Address where people exercise their rights. |
| `AETHEUS_WEB_ANALYTICS_HOSTING_DESCRIPTION` | `HostingDescription` | audience page | Hosting provider (hébergeur) as free text, also shown for the technical telemetry. Optional from 1.5.0 when `HostingProviderName` is set. |
| `AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_NAME` | `HostingProviderName` | notice | Legal name of the hosting provider, the recipient of the data. |
| `AETHEUS_WEB_ANALYTICS_HOSTING_PROVIDER_COUNTRY` | `HostingProviderCountry` | notice | ISO 3166-1 alpha-2 code of its country (`FR`, `DE`, `US`...): decides between "the data stays in the EEA" and the transfer sentence. Any other value counts as missing. |
| `AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS` | `ServerLogRetentionDays` | notice | How many days the web server access logs are kept. Aetheus enforces 30 days on the Apache logs of every server whose Apache it manages (access and error logs of the vhosts included: logrotate policy of `/var/log/apache2` installed by `install-agent-linux.sh --enable-apache-manage`), and its generic production deployments hand the enforced value over in this variable (30, or 0 on a host that enforces none): map it in the Compose file as `AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS=${AETHEUS_WEB_ANALYTICS_SERVER_LOG_RETENTION_DAYS:-}`. Outside Aetheus the owner states the real value; 0, the default, means "not provided". |

**`HostingDescription` and the two new values (decision 1.5.0).** The audience-measurement page keeps
`HostingDescription` exactly as before: a host on 1.3.1/1.4.0 that sets only the description sees no change
and needs no new configuration. When the description is empty, that page shows
`HostingProviderName (COUNTRY)` instead, so a new host may set only the two structured values. The notice
never uses the free-text description: it needs the name and the country code to decide whether a transfer
outside the EEA must be stated.

Resolution order: the variable, then the configuration key `Aetheus:WebAnalytics:<Option>` (environment form
`Aetheus__WebAnalytics__<Option>`), then the package default; the `configure` callback of
`AddAetheusWebAnalytics` runs last. When the page is enabled and one resolved value is empty, the page is
not served (404, no link) and a single startup warning names the missing variables.

Fixed by the package, not configurable, translated in the 24 languages: the purpose ("audience statistics of
this site only"), the legal basis (legitimate interest, GDPR Article 6(1)(f)) and the retention of the
technical telemetry. `EnablePrivacyPage` and `DeclareTechnicalTelemetry` stay options of the application's
code or own `appsettings.json`; no environment variable switches them. `PrivacyNoticeVersion` is optional
and defaults to the package date.

The telemetry section only states what is collected; the site's general privacy policy must still name the
purpose, the legal basis and the retention of the telemetry. The package's own privacy notice (below) does.

In Aetheus itself the three variables are wired in `deploy/compose/remote-bluegreen.compose.yml`, listed in
`BG_COMPOSE_ENV` of `aetheus-deploy-prod` and exported by `aetheus-release-fast`, and kept in the `aetheus.prod`
library. The static server turns the page and the telemetry section on in `deploy/docker/appsettings.json`.
`deploy/docker/appsettings.Development.json` carries clearly marked placeholders so the page can be seen
locally; it is never published by a non-Debug build. The Aetheus front shows an "Audience measurement" link
in the application menu only when the static host reports the page as served
(`/aetheus-analytics/v1/configuration` returns `privacyPage: true`, i.e. `IsPrivacyPageServed`).

## Privacy notice page

From 1.5.0 the package also serves a general privacy notice, `/privacy`, written for GDPR Article 13 so
that every site shows the same complete text filled with its real values. The route is free inside the
package; a host that already has its own `/privacy` page must not switch the notice on (two pages would
claim the same route).

- **Off by default.** The application sets `EnablePrivacyNoticePage=true` (code or its own
  `appsettings.json`; no environment variable). Unlike the audience-measurement page it does not need
  `Enabled`: a site keeps its notice when the measurement is off, and the notice then leaves the
  measurement out (also outside production while `ProductionOnly` holds the events back).
- **Never served incomplete.** While a value below is missing the page answers 404, `PrivacyNoticeLink`
  renders nothing, `IsPrivacyNoticeServed` is false, and one warning logged at startup names every missing
  variable (and each incomplete `HostCookies[i]` entry). Startup is not refused.
- **Same languages** as the audience-measurement page: the 24 official EU languages, selected from the UI
  culture, English fallback, Maltese machine-written and still to be reviewed by a native speaker.
- **Values are HTML-encoded** by the Razor component renderer, including the host's cookie names and
  purposes.
- `/aetheus-analytics/v1/configuration` of the Aetheus static server returns `privacyNotice`
  (`IsPrivacyNoticeServed`) next to `privacyPage`.

What the notice states, and where each statement comes from:

| Section | Content | Source |
|---|---|---|
| Controller | `ControllerName`, `Contact` (also the address for the rights) | options |
| Server access logs | IP address, date and time, requested address, status and size, referring page, user agent (Apache `combined` format); operation and security; legitimate interest, Art. 6(1)(f); `ServerLogRetentionDays` | `deploy/config-templates/apache/*.conf` (`CustomLog ... combined`), option |
| Audience measurement (when it runs) | HMAC pseudonym of the network prefix of the IP (last IPv4 byte, IPv6 beyond 56 bits removed) or of an opaque account id; route without query; time; browser error type and load time when the site captures them; the user agent is read only to drop robots. Anonymous identifiers change every day, week and calendar month; a signed-in visitor's identifier lasts until the key is renewed: Aetheus renews it automatically every 12 months (`MaintainKeysAsync`, hourly sweep) and still accepts the previous key for 31 days (`HasAcceptedKey`), hence "up to 12 months and 31 days". Retention: `DetailedRetentionDays`, `SessionRetentionDays`, `AggregateRetentionMonths`. GPC always honoured, DNT when `HonorDoNotTrack` | `AnalyticsPseudonymizer`, `AnalyticsPrivacyPolicy`, `AppWebAnalyticsConfigurationService`, `AppWebAnalyticsService`, options |
| Technical telemetry (when `DeclareTechnicalTelemetry`) | errors and performance data; monitoring; legitimate interest; up to `TelemetryRetentionMonths` (13) | package constant |
| Recipients | `HostingProviderName`, `HostingProviderCountry`; inside the EEA the data stays there, outside it the transfer sentence (adequacy decision or safeguards, Art. 45/46, copy from the contact) | options |
| Cookies | `aetheus_analytics_optout` (365 days, only after a refusal) when the measurement is on; on a host with an `AuthenticatedOptOutWriter` only, the antiforgery cookie under its real name when the audience-measurement page (and its token-protected refusal form) is served; then `HostCookies` (a name already listed is not repeated). No analytics cookie | package code, options |
| Rights | access, rectification, erasure, restriction, objection, portability; complaint to a supervisory authority of residence, work or place of the infringement (Art. 77), none named | fixed text |
| Other | no sale, no decision based solely on automated processing | fixed text |
| Last updated | `PrivacyNoticeLastUpdated` (package date by default) | option |

The retention numbers shown are the package options. Aetheus enforces its own copy of them
(`AppMonitoring:Analytics:*RetentionDays/Months`, same defaults 30/90/25): a site that changes one side
must change the other.

Host cookies are declared in configuration or in the `configure` callback (`LifetimeDays` absent means a
session cookie; the purpose is shown as written, in every language):

```json
"Aetheus": { "WebAnalytics": { "HostCookies": [
  { "Name": ".AspNetCore.Culture", "Purpose": "Remembers the language you chose.", "LifetimeDays": 365 },
  { "Name": ".AspNetCore.Antiforgery.xyz", "Purpose": "Protects the contact form against forged requests." }
] } }
```

`PrivacyNoticeLink` is the matching footer link. The notice links to the audience-measurement page when that
page is served, and the audience-measurement page links back to the notice.

`AudienceMeasurementLink` is the optional footer link. A host may disable the embedded page and serve its
own `/privacy/audience-measurement` page. For signed-in accounts, provide
`AuthenticatedOptOutResolver` and `AuthenticatedOptOutWriter` callbacks to persist refusal in the account;
anonymous refusal falls back to the single essential `aetheus_analytics_optout` cookie.

### How the two pages are served

Both pages are Razor components (`AudienceMeasurementDocument.razor`, `PrivacyNoticeDocument.razor`)
rendered with the plain `HtmlRenderer`, so the markup exists once. What serves them depends on
`AuthenticatedOptOutWriter`, read after the `configure` callback of `AddAetheusWebAnalytics` ran:

- **No writer (an anonymous host, such as a static server in front of a single-page application).** The
  package registers no Razor Pages, so no MVC, no antiforgery and no DataProtection: the host starts without
  creating a key ring and logs no DataProtection warning. `MapAetheusWebAnalytics` maps minimal endpoints on
  the same routes (`GET`/`HEAD` for both pages, `POST /privacy/audience-measurement` for the refusal form).
  The form carries no token: it only stores the anonymous visitor's own `aetheus_analytics_optout` cookie,
  like `POST /aetheus-analytics/v1/opt-out`, and a signed-in visitor gets 501 since there is no writer to
  call. These endpoints have the order -1, so a host that registers and maps Razor Pages itself still gets
  them rather than an ambiguous match with the embedded page models.
- **With a writer.** A signed-in refusal is a cookie-authenticated state change, so the pages stay Razor
  Pages and the refusal form carries an antiforgery token that Razor Pages validates (a post without it
  answers 400). Antiforgery needs DataProtection: such a host configures its own key ring persistence.

The guards are the same on both paths: 404 while a page is not served, the same URLs and status codes.

Include the immutable, package-versioned asset
`/_content/Aetheus.WebAnalytics/<package version>/aetheus-web-analytics.js` in the host (for example
`/_content/Aetheus.WebAnalytics/1.2.1/aetheus-web-analytics.js` with package 1.2.1). The script tracks initial and
SPA route page views without persistent browser state. Browser errors and navigation durations remain
disabled unless `captureErrors` and `capturePerformance` are explicitly `true`; error messages, stacks,
resource URLs and user input are never collected. Global Privacy Control and Do Not Track are honored.
Anonymous refusal uses only the essential `aetheus_analytics_optout` preference cookie.

For routes containing application slugs or other dynamic string identifiers, configure the JavaScript
`routeResolver` to return the framework route template (for example `/users/{id}`), or provide the
optional `routeTemplates` allow-list. The browser library emits nothing only when neither mechanism
resolves the current pathname, because a raw path can contain a slug, account name, or reset token that
cannot be distinguished from static navigation text.

Generate the SRI value from the exact deployed file and pin it in the host markup:

```bash
openssl dgst -sha384 -binary aetheus-web-analytics.js | openssl base64 -A
```

Use a CSP such as `script-src 'self'` when the asset is served by the host. For a separate asset origin,
add only that exact HTTPS origin and configure the Aetheus public ingest origin allow-list accordingly.

## Relay heartbeat

From 1.4.0 the relay posts a heartbeat every five minutes (shifted by up to 30 seconds) to
`.../web-analytics/v1/heartbeat`, next to the configured `.../v1/events` endpoint, with the same ingest
key over HTTPS. It carries only the application id. Aetheus then shows a site nobody visits as online
with 0 visitors; when the heartbeats stop for 15 minutes it falls back to "no data received" or
"waiting for data", the signals of a broken chain. No heartbeat is sent where the relay does not
collect (`ProductionOnly` outside production). A refused key suspends the heartbeats like the exports.

## Refused ingest key

When Aetheus answers a batch with 401 or 403, the ingest key is no longer valid for the application
(rotated, expired, or from another environment). That answer is permanent: the exporter stops sending with
that key (batches are dropped and counted as `key_refused`), logs one warning naming the endpoint (never
the key), and tries once more after one hour. A different key resumes sending at once; 429 and 5xx answers
are transient and suspend nothing. Every request carries a `User-Agent` token naming the package, the site
and the application id, so a stale emitter can be found in Aetheus' refusal log.
