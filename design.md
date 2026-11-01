# Cloud Ops Dashboard: build spec

> **For Claude:** this is a product spec for a personal, multi-cloud operations dashboard. Build it from scratch,
> in phases (see "Build plan"), and stop to ask me at each **DECIDE** marker if I haven't filled it in. Anything in
> "My changes" at the end overrides the rest of this document.

## 1. What it is

A desktop-first dashboard for one engineer who looks after services running in the cloud. It answers, quickly and in
plain English:

- What's wrong right now, and what's the likely cause?
- What changed recently (deployments, config, infrastructure) that could explain it?
- Is it me, or is the cloud provider having a bad day?
- What will break soon (certificates expiring, quotas filling, queues backing up)?

It is a **monitoring** tool. It never changes the systems it watches (see principle 1).

Should be able to run on Windows, Macos and Linux, thinking Blazor/WASM using FluentUI.

## 2. Principles (apply to every feature)

Important that this is based upon a plugin design, so we can plugin Azure (primary development), AWS and/GCP. Also required theme, dark/light changes etc. 

Information on how to reproduce the data or show help in the UI should come in a flyout from the right. Also app on Windows should be able to minimize to the tray.

1. **Read-only by default.** Request only read permissions/roles. No create, update, delete, restart, purge,
   resend or re-run against watched systems. If a feature seems to need a write, stop and ask me first. The app's own
   local data (settings, saved queries, notes) is fine to write.
2. **Use my own identity.** Sign in with my normal cloud logins (Azure CLI / Entra, AWS SSO profiles, gcloud ADC).
   No long-lived keys stored by the app; never fetch secrets or access keys on my behalf.
3. **Every error explains itself.** Wherever an error or problem appears, show a short "Why?" with the likely cause
   from rules (pattern → explanation → what to check), plus the CLI command I'd run to see it myself
   (`kubectl`, `az`, `aws`, `gcloud`, query text). Rules first; AI explanations can come later as an optional extra.
4. **Pages keep their last result.** Going back to a page shows what it had at once with "Updated n min ago". Refresh
   (manual, or an auto-refresh interval chosen per page) updates in place: rows added/removed, nothing blanks. If a
   refresh fails, keep the old data and show a warning with its age.
5. **Plain English, helpful text.** Every page has a help panel: what it shows, how it's worked out, and how to see
   the same yourself. No unexplained jargon or bare error codes.
6. **Plugins.** Each cloud and each capability is a plugin behind a small set of interfaces, so adding a provider
   or a page doesn't touch the core.
7. **Degrade gracefully.** No permission for one thing → show the rest and list what couldn't be checked ("blind
   spots"), never fail the whole page.
8. **Tested rules.** Anything that turns raw data into a judgement (health, likely cause, "is this a problem?") is
   pure code with unit tests.

## 3. Architecture

- **DECIDE: stack.** Suggested: .NET + Blazor (hosted in a desktop shell such as WPF/WebView2, or MAUI, or simply a
  local web server in a browser) with Fluent UI components and SQLite for local data. Alternatives: TypeScript +
  React + Electron/Tauri. Pick one and keep to it.
- **Core** (shell, navigation, settings, local store, scheduler for background checks, notifications, findings,
  help components, page cache) knows nothing about any cloud.
- **Plugin contract.** Plugins are loaded at start-up and can contribute: pages + nav items, background monitor
  tasks, "signals" (numbers tracked over time), digest sections, timeline/change events, investigation evidence,
  and root-cause rules.
- **Environments.** I define environments (e.g. dev, test, prod). Each maps to one or more cloud scopes:
  Azure subscriptions/resource groups, AWS accounts+regions, GCP projects. Pages have an environment picker that
  allows several at once.
- **Provider abstraction** (the main improvement over a single-cloud tool). Define capability interfaces, each
  implemented per cloud; a page uses whichever providers an environment has:

| Capability | Azure | AWS | GCP |
|---|---|---|---|
| Sign-in | Azure.Identity (CLI / Entra) | AWS SDK default chain / SSO profile | Application Default Credentials |
| Resource inventory + search | Resource Graph | Resource Explorer / AWS Config | Cloud Asset Inventory |
| Metrics | Azure Monitor metrics | CloudWatch metrics | Cloud Monitoring |
| Logs / queries | Log Analytics (KQL) | CloudWatch Logs Insights | Cloud Logging (Log Analytics SQL) |
| App telemetry (requests, failures, traces) | Application Insights | CloudWatch Application Signals / X-Ray | Cloud Trace + Error Reporting |
| Alerts already firing | Azure Monitor alerts | CloudWatch alarms | Cloud Monitoring incidents |
| Change / audit history | Activity Log, Resource Graph changes | CloudTrail, AWS Config history | Cloud Audit Logs |
| Provider status + maintenance | Service Health / Resource Health | AWS Health | Personalized Service Health |
| Kubernetes | AKS | EKS | GKE |
| Cache | Azure Cache for Redis / Managed Redis | ElastiCache / MemoryDB | Memorystore |
| Messaging | Service Bus, Event Hubs | SQS, SNS, EventBridge, Kinesis | Pub/Sub |
| Secrets/certs expiry | Key Vault, App Service certs | Secrets Manager, ACM | Secret Manager, Certificate Manager |
| Cost | Cost Management | Cost Explorer | Billing export (BigQuery) |
| Quotas | Usage + quotas APIs | Service Quotas | Cloud Quotas |
| Pipelines / jobs | Data Factory, Logic Apps | Step Functions, Glue | Workflows, Cloud Composer |

  Normalise into shared records (Resource, MetricSeries, LogLine, Alert, ChangeEvent, HealthEvent, Problem) so
  pages and rules are cloud-neutral. Show which provider/source each item came from.
- **Improvement: OpenTelemetry.** Where my apps emit OpenTelemetry, allow reading traces/metrics from an
  OTel-compatible backend as an alternative to each cloud's own APM.

## 4. Features

Build these as pages/plugins. Each is cloud-neutral, backed by the provider capabilities above.

### 4.1 Home / "what's wrong now"
Open findings by severity, failing background checks, blind spots, and upcoming planned maintenance.

### 4.2 Findings
Problems raised by background checks, de-duplicated, with severity, first/last seen, the likely cause, and links to
the evidence. I can mute or resolve them (local only).

### 4.3 Services map
From app telemetry: each service, what it calls, request rate, failure rate, p95 latency, compared with the
previous window. Mark each healthy / degraded / failing / silent (had traffic, now none). Click a service for its
top failing operations and links to its issues, deployments and Kubernetes workloads.

### 4.4 Issues
Exceptions and failed requests grouped into issues (by type + message shape + operation), with counts, first seen,
"new" and "regressed since last deploy", and a link to a sample trace. Local resolve/ignore.

### 4.5 Investigate
Paste an operation/trace id, user, or time range: show the end-to-end transaction, the failing step, the pods/hosts
that served it, and what changed just before.

### 4.6 Query workbench
Run the provider's query language (KQL / Logs Insights / Logging SQL) with a saved-query library, charts, and
deployment markers on time charts.

### 4.7 Kubernetes (AKS / EKS / GKE)
- Read via the provider's monitoring (Container Insights / Container Insights for EKS / GKE Cloud Monitoring) or
  directly from the Kubernetes API using my cloud login (no kubectl/plugins needed), scoped to namespaces I choose.
- What's wrong now: crash loops, OOM kills, pending pods (with the scheduler's reason), image pull failures, nodes
  not ready, failed mounts, evictions, probe failures, stuck rollouts, autoscalers at max, pods of one workload on
  different image versions, failed or overdue CronJobs.
- Every workload with ready pods, restarts, image, Helm release, last rollout; a workload page with pods, a
  `kubectl describe`-style view (env var names and sources only, never values), events, and a per-pod "what
  happened" story (created → probe failures → kills/restarts with exit codes explained → last log lines).
- Routes into the cluster (Ingress, Gateway API) traced to Services and pods; red when nothing serves them.
- Helm releases from release-record metadata only (never their contents, which hold values).
- Events are short-lived in Kubernetes, so keep a local archive (e.g. 7 days).
- **Live logs:** follow every pod whose name contains some text, across clusters and environments, as one stream
  (like `kubectl logs -f` for many pods): colour per pod, line filter, pause, "only new from now", new pods from
  rollouts join automatically, suggestions of running workload names, and a clear "nothing matches" message.

### 4.8 Cloud health and alerts
Provider status and planned maintenance affecting my resources; alerts/alarms already firing; resource health.

### 4.9 Cache (Redis) and messaging
Per instance: configuration, connectivity facts (ports, TLS, private endpoints), metrics (memory, load, evictions,
connections, latency), who uses it, and problems with likely causes. Messaging: queue/subscription depth,
dead letters and backlog growth with likely causes. **DECIDE:** a read-only key browser for Redis (SCAN/TYPE/TTL
and value preview, using a read-only ACL or identity-based read access) — discuss before building.

### 4.10 Expiry
Certificates, secrets, keys, app registrations/credentials and domains expiring soon, plus TLS checks of hosts I list.

### 4.11 Background jobs and pipelines
Recent runs of data/workflow pipelines with failures explained.

### 4.12 Signals
Numbers tracked over time (queue sizes, dead letters, quotas, node pool usage, DB CPU/storage, cache memory, 5xx
rates…) with rules like "went up", "over 80% of limit", "will hit limit within 7 days at current rate".

### 4.13 Timeline and "what changed?"
Everything in a time range, in order: deployments, Kubernetes rollouts, Helm upgrades, infrastructure changes,
provider incidents, findings. Mark the first sign of trouble and list changes in the 2 hours before it as likely
causes. Copy as Markdown for a post-mortem.

### 4.14 Daily digest
What happened since yesterday (since Friday on Monday): deployments and verdicts, new/regressed issues, unhealthy
services, Kubernetes problems, infra changes, cost changes, new findings. Optional scheduled post to a chat webhook
I configure (the only outbound write, and opt-in).

### 4.15 Releases
Deployments from my CI/CD (**DECIDE:** GitHub Actions, Azure DevOps, GitLab…) with a before/after verdict from
telemetry (failure rate, latency, new issues).

### 4.16 Settings
Environments and their cloud scopes per provider, plugins on/off, export/import settings (no secrets).

## 5. Build plan

1. Shell: navigation, settings, environments, local store, help components, page cache + refresh bar, findings.
2. Provider abstraction + Azure **or** AWS **or** GCP sign-in and inventory (**DECIDE** which first).
3. Kubernetes plugin (API-direct first, monitoring-backed second), including live logs.
4. App telemetry: services map, issues, investigate, query workbench.
5. Health/alerts, expiry, messaging, cache.
6. Signals, timeline, digest, releases.
7. Second and third cloud providers, filling in the same capability interfaces.

At each phase: unit tests for rules, a short README section, and help text on every new page.

## 6. Non-goals

- No writes to cloud resources (no restart, scale, delete, purge, redeploy).
- No storing cloud credentials or secret values.
- Not a multi-user server (single user on their own machine), unless I change that below.

## 7. My changes

> Edit this section before handing the document to Claude. It overrides everything above.

- Clouds I use, in priority order: Azure (primary, built first), then AWS / GCP.
- Stack choice: .NET 10 + Blazor, Fluent UI Blazor v4, SQLite for local data. One shared Blazor app (OpsDashboard.App), two hosts:
  OpsDashboard.Desktop.Windows (WPF + BlazorWebView, minimize/close to the tray) and OpsDashboard.Desktop.CrossPlatform
  (Photino, macOS and Linux). Not Blazor WASM alone: the browser sandbox can't use the Azure CLI login, a local SQLite file or
  the Kubernetes API.
- Features to drop: …
- Features to add or do differently: …
- AI explanations (opt-in, which model, what data may be sent): …
