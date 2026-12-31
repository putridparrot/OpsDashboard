# Ops Dashboard

A read-only, multi-cloud operations dashboard for one engineer, running as a desktop app on Windows, macOS and
Linux. See [design.md](design.md) for the full spec.

## Run it

Needs the .NET 10 SDK, and the Azure CLI signed in (`az login`).

```sh
dotnet run --project src/OpsDashboard.Desktop.Windows          # Windows: WPF window with tray support
dotnet run --project src/OpsDashboard.Desktop.CrossPlatform    # macOS / Linux (also runs on Windows, without a tray)
dotnet test
```

Local data (settings, findings, check history, environment snapshots, the Kubernetes event archive) is kept in `OpsDashboard/opsdashboard.db`
under the local app-data folder (`%LOCALAPPDATA%` on Windows, `~/Library/Application Support` on macOS,
`~/.local/share` on Linux). Deleting it resets the app.

## Layout

| Project | What it is |
|---|---|
| `src/OpsDashboard.Core` | Cloud-neutral core: shared records, plugin contract, provider capability interfaces, explanation rules, findings, background-check scheduler, page cache, settings, SQLite store. Knows nothing about any cloud. |
| `src/OpsDashboard.Ui` | Shared Blazor components: page header with help flyout, flyout, refresh bar, "Why?" panel, blind spots, environment picker, code editor. |
| `src/OpsDashboard.App` | The app itself: navigation, top bar, theme, Overview, Timeline, Findings, Blind spots, Checks, Plugins, Settings, start-up (`AppStartup`) and the `IDesktopHost` contract the native hosts implement. |
| `src/OpsDashboard.Desktop.Windows` | Windows host: WPF + BlazorWebView, tray icon (coloured by the worst open finding), notifications, dark title bar. |
| `src/OpsDashboard.Desktop.CrossPlatform` | macOS / Linux host: Photino window (also runs on Windows, without a tray). |
| `src/Plugins/OpsDashboard.Plugins.Azure` | Azure: sign-in (Azure CLI / azd / Azure PowerShell login), subscriptions and resource groups, Resource Graph inventory, AKS clusters (and what Container Insights recorded about them), Service Health and Resource Health (the **Azure status** page), Azure Monitor alerts (the **Azure alerts** page), KQL against Resource Graph and Log Analytics, Azure "Why?" rules. |
| `src/Plugins/OpsDashboard.Plugins.Aws` | AWS's public status and error codes (no sign-in). Accounts and resources to come. |
| `src/Plugins/OpsDashboard.Plugins.Gcp` | Google Cloud's public status and error codes (no sign-in). Projects and resources to come. |
| `src/Plugins/OpsDashboard.Plugins.Cloudflare` | Cloudflare's public status (no sign-in): incidents, maintenance, services and data centres; and its error codes. |
| `src/Plugins/OpsDashboard.Plugins.Inventory` | The cloud-neutral Resources page. |
| `src/Plugins/OpsDashboard.Plugins.Kubernetes` | Kubernetes: problems, workloads, routes, Helm releases, events archive, workload pages with pod stories, live logs. |
| `src/Plugins/OpsDashboard.Plugins.Queries` | The query library: save, run and pin queries (in any language a provider offers) to the Overview. |
| `src/Plugins/OpsDashboard.Plugins.Services` | The services map: services, the calls between them and their health, from every cloud's application telemetry. |
| `src/Plugins/OpsDashboard.Plugins.Telemetry` | App telemetry: issues, investigate a ticket, transactions, support lookup, slowdowns, service targets, stray telemetry. |
| `src/Plugins/OpsDashboard.Plugins.Timeline` | Planned work and the daily digest. (The Timeline itself is in the app and the core.) |
| `src/Plugins/OpsDashboard.Plugins.Health` | Quiet failures: expiring secrets and certificates, message queues, background jobs. |
| `src/Plugins/OpsDashboard.Plugins.Signals` | Signals: numbers tracked over time, forecasts and your rules about them. |
| `src/Plugins/OpsDashboard.Plugins.Releases` | Releases: what runs where, whether a new version made things worse, what went into it, deployment history. |
| `src/Plugins/OpsDashboard.Plugins.Environments` | Changes and cost: snapshots of each environment, what changed between two of them, daily cost and cost jumps. |
| `src/Plugins/OpsDashboard.Plugins.Data` | Search (search indexes, indexers and saved searches with alerts) and Files (browse storage, watch folders). |
| [`tools/OpsDashboard.Demo`](tools/OpsDashboard.Demo/README.md) | The app in a browser with a made-up shop's data, and the script that takes the website's pictures from it. Not shipped. |
| `tests/*` | Unit tests for every rule and judgement (principle 8). |

## Choosing what you see

The **Plugins** page lists every plugin, grouped by what it's for, and has two tabs:

- **Plugins**: switch a plugin off, or open *Choose parts* and switch off only some of it. Azure has 17 parts (status, alerts,
  Application Insights, AKS, message queues, cost…), so you can keep Azure and drop its message queues. Quiet failures and
  Telemetry have parts too. What's off isn't read or checked, and its open findings are cleared. Takes effect on restart.
- **Arrange the menu**: move pages up, down or to another group, add and rename groups, and untick pages you don't use. Click a
  group's heading in the menu to fold it. Takes effect at once. An unticked page only leaves the menu: its checks still run.

Both are saved with your settings, so they're exported and imported with them.

![Arranging the menu, with a group of your own at the top](docs/img/menu-light.webp)

## Phase 1: the app

- **Environments** (Settings): name an environment and add the scopes it covers: Azure subscriptions or resource
  groups, kubeconfig contexts, or a mix. The header picker on each page selects one or more environments.
- **Findings**: background checks report problems on each run. `FindingReconciler` merges repeats into one finding,
  marks it *Cleared* when the check stops reporting it, and reopens it (*came back*) if it returns. Mute and resolve
  are local only.
- **Background checks** run while the app is open, including when it's hidden in the tray: *Cloud sign-in*
  (5 min), *Environment scopes* (30 min), *Kubernetes* (2 min). A failed run leaves findings alone and shows its own
  "Why?" on the Overview.
- **Page cache + refresh bar**: each page's last result is kept for the session, so going back shows it at once with
  "Updated n min ago". Refresh is manual or on a per-page interval; a failed refresh keeps the old data and shows a
  warning with its age.
- **"Why?" everywhere**: errors go through `ExplanationEngine`. Rules are `pattern → explanation → what to check
  → CLI command`; provider rules run before the generic core ones, and anything unrecognised quotes the message. The
  summary shows inline; what to check and the command to see it yourself open in a **flyout from the right**, as
  does each page's Help.
- **Blind spots**: a missing plugin, permission or scope degrades to a "couldn't check" entry instead of failing the
  page.
- **Top bar**: the app name, the open-findings summary (links to Findings) and the theme button, which cycles
  System → Light → Dark.
- **Menu**: type in *Filter menu* to find a page by its name or its group's; Enter opens the first match and Esc clears.
  Drag the bar on the menu's right edge to resize it (or focus it and use the arrow keys); double-click for the usual
  width. The width is remembered on this machine, not exported with the settings.
- **Back and forward**: before every page's title, or Alt+← / Alt+→ (outside text boxes), or the mouse's back and
  forward buttons. The app keeps its own list (`NavigationHistory`), and going back reopens the page at that address.
- **Tray (Windows)**: Settings → *Window and tray*. Minimizing hides to the tray (on by default); closing can also
  keep the app running there, in which case you exit from the tray menu. A notification pops up when a new Error or
  Critical finding opens while the window isn't in front.

## Phase 2: provider abstraction + Azure

Capabilities are interfaces in `Core/Providers`: `ISignInProvider`, `IScopeDiscovery`,
`IResourceInventoryProvider` and `IKubernetesClusterProvider`. More (metrics, logs, alerts…) are added as their phases
need them. A page asks a core service, which fans out to whichever providers each environment's scopes need, and
tags each record with its source.

Azure uses only your developer login: no stored keys, no service principals, no environment-variable secrets. It
needs only **Reader** on the subscriptions or resource groups you add.

## Phase 3: Kubernetes

Read directly from each cluster's API with your own identity; no kubectl needed. Clusters come from:

- **AKS**: every cluster in an environment's Azure subscriptions/resource groups. Only clusters with **Entra ID
  integration** are used: the app reads the cluster's address and CA certificate (the "user" kubeconfig, which holds
  no secret) and authenticates with a short-lived Entra token. Clusters with only local accounts are read through
  Container Insights if they have it (below), and otherwise listed with a "Why?", because their credentials are keys. Needs *Azure Kubernetes Service Cluster User Role* plus a
  read role inside the cluster (e.g. *Azure Kubernetes Service RBAC Reader*).
- **kubeconfig contexts** you add to an environment (local clusters, and EKS/GKE until their plugins exist). The
  file is only read. Contexts that use credential plugins (kubelogin, aws, gke-gcloud-auth-plugin) run them, just as
  kubectl would. "Why?" for a refused sign-in or request gives EKS or GKE advice when the context still has the name `aws eks
  update-kubeconfig`, eksctl or `gcloud` gave it (`ClusterClouds`).

What it shows:

- **Problems** (`KubeAnalyzer`, all tested): crash loops (exit codes explained), OOM kills, unschedulable pods with
  the scheduler's reason, stuck-starting pods, image pull and container-config errors, unready nodes and node
  pressure, failed mounts, evictions, failing probes, stuck rollouts, under-replicated workloads, autoscalers at
  max, mixed image versions, and failed or overdue cron jobs. They also become findings.
- **Workloads** with ready/desired, restarts, images, Helm release and last rollout; a **workload page** with pods,
  each pod's story (created → scheduled → probe failures → kills/restarts → now), last log lines (including the
  previous run after a crash), a `kubectl describe`-style view (environment variables show names and sources only,
  never values) and events.
- **Routes**: Ingresses and Gateway API HTTPRoutes traced to Services and ready pods; red when nothing serves them.
- **Helm releases** from release records listed as *metadata only*: the records' contents (which hold values) are
  never transferred.
- **Events** archived locally for 7 days, because Kubernetes forgets them after about an hour.
- **Live logs**: follow every running pod whose name contains some text, across clusters, as one stream, coloured
  per pod, with a line filter, pause, "only new from now", name suggestions and a clear "nothing matches". New pods
  from rollouts join automatically.

Watched namespaces are chosen per cluster (Kubernetes → Clusters → *Change…*); by default everything except system
namespaces.

### When the API can't be used: Container Insights

If an AKS cluster has **Container Insights** (the monitoring add-on) and its API can't be used (a private network, no role
inside the cluster, local accounts only), the same problems, workloads, events and logs are read from what the add-on
recorded. The recorded rows are turned into the same objects the API returns (`MonitoringMapper`), so `KubeAnalyzer`
judges both alike.

- **Read from** (Kubernetes → Clusters) is chosen per cluster: *Automatic* (the API, and monitoring when that fails), or
  always one of them. Automatic never stands in for a stopped cluster, whose last data would look healthy.
- **Role**: read access to the cluster's logs through the cluster itself, e.g. *Monitoring Reader* or *Log Analytics
  Reader* on the cluster or its resource group. The workspace must allow resource-context access (the default).
- **Findings**: while monitoring stands in for an API that failed, that's a blind spot, and the environment's Kubernetes
  findings stay open rather than clearing, because some can only be seen through the API. If you choose monitoring, or the
  cluster can't be used any other way, it counts as the normal source and findings clear as usual.
- **A few minutes behind**: the page says how old the data is. Data older than 45 minutes is an error, not a healthy
  cluster.
- **Not recorded**: exit codes, readiness (a running container is shown as ready), resource limits, cron schedules, stuck
  rollouts, routes and Helm releases. Desired counts for deployments, and autoscalers, need the add-on's `InsightsMetrics`
  table. Only warning events are collected unless the add-on is set to collect normal ones, so rollouts may be missing
  from the Timeline.
- **Logs** need container log collection (`ContainerLogV2`, or the older `ContainerLog`), and a table plan other than
  Basic. New lines are fetched every 30 seconds.
- Container environment variables, which the add-on also records, are never queried.

Other clouds plug in through `IClusterMonitoringProvider`.

## Writing a plugin

1. Create a class library (a Razor class library if it has pages) named `OpsDashboard.Plugins.<Name>`, and reference
   it from the host projects so it's copied next to the executable. It's discovered at start-up.
2. Implement `IOpsPlugin`. In `ConfigureServices`, register any of `ISignInProvider`, `IScopeDiscovery`,
   `IResourceInventoryProvider`, `IKubernetesClusterProvider`, `IClusterMonitoringProvider`, `IMonitorTask` and
   `IExplanationRule`. Keep the plugin's own settings with `SettingsService.Plugin<T>(id)` / `UpdatePlugin`.
3. Routable pages (`@page`) in the assembly are picked up automatically; add them to `NavItems` to show them in
   the menu.
4. Set `Group` to one of `PluginGroups`, which places the plugin on the Plugins page and its pages in the menu. A `NavItem` can
   name a `Group` of its own, as each cloud's pages do. Without one, they go under *Other*.
5. If people may want only some of the plugin, list `Parts`. A `PluginPart` names what it `Registers` (service or implementation
   types) and its `Pages`; when it's off, the core removes those registrations and menu entries. Don't resolve a part's services
   directly from another part, as they may not be there.
6. The **Plugins** page lists every plugin found, its version and file, and what it contributes (worked out from the
   services it registered). Plugins are switched on and off there; the change takes effect on restart.

## Overview, Azure status and queries

- **Overview** is the page the app opens on: today's date and time, findings by severity (each box bordered in its
  severity colour, solid when anything is open), anything **pinned** by plugins, open findings, background checks,
  blind spots and upcoming planned maintenance. Plugins attach cards by registering an `IOverviewContributor`; a
  card can carry a severity, which colours its border.
- **Azure status** (Azure plugin): active service issues, planned maintenance, health and security advisories,
  what was resolved in the last 30 days, and Resource Health for resources that aren't available. Read from Resource
  Graph (`ServiceHealthResources`, `HealthResources`); Reader is enough. The *Provider health* background check
  raises active issues, advisories and maintenance starting within 3 days as findings. Other clouds plug in through
  `IServiceHealthProvider`.
- **Cloudflare status** (`/cloudflare/status`, Cloudflare plugin): open incidents with Cloudflare's updates, maintenance, and the
  state of each service and data centre, from its public status page (`cloudflarestatus.com/api/v2`). It needs no account or
  sign-in, and says nothing about your own Cloudflare account. *What I follow* picks the services and data centres that matter
  (at first every service and no data centres, as some data centre is nearly always in maintenance); those raise findings through
  *Provider health* and show on the Overview and the Timeline, at Cloudflare's own severity. Public status belongs to no
  environment, so its provider sets `IServiceHealthProvider.NeedsScopes` to false and is asked once.
- **AWS status** (`/aws/status`) and **Google Cloud status** (`/gcp/status`), one plugin each: open and past events from each
  cloud's public status page, with the regions and services affected and how bad the provider says they are. No account or sign-in, and
  nothing about your own account. *What I follow* picks regions and services; to begin with no region is followed, so only events
  that name no region raise findings. Both share `PublicStatusSource` (`Core/Health`) and `PublicStatusView` (`Ui`): another cloud
  needs only a source that reads its status into a `PublicStatus`. AWS's past events and its list of regions come from files its own
  dashboard uses but doesn't document, so if they move, that's a blind spot and open events still show.
- **Queries**: a library of saved queries. Azure offers KQL against **Resource Graph** (your resources across the
  environment's subscriptions) and against a **Log Analytics workspace or Application Insights** resource (with a
  time range). Run a query and see the results with the matching CLI command. **Pin** it to show it on the Overview
  and run it in the background every 5 minutes to once a day; set an **alert limit** and a severity to raise a finding
  (and colour the card) when it returns more rows than the limit, or a larger number for one-number results such as
  `| count`. *Add examples* gives a few starters. The library is saved with your settings and included in exports.

### Query editor

The query box is a small built-in code editor (`OpsDashboard.Ui/CodeEditor`, no external library, works offline):
line numbers, KQL highlighting in both themes, Tab / Shift+Tab to indent, Enter keeps the indentation, Ctrl+Enter
runs the query.

### Example queries

*Examples…* on the Queries page opens a catalogue to copy from, by category: **Inventory**, **Security posture**
(Defender for Cloud alerts and recommendations, admin ports open to the internet, risky storage, key vault, SQL and
web app settings), **Suspicious calls** (exploit-path probing, injection attempts, 401/403 bursts, request floods,
scanner user agents, unusual HTTP methods), **Who changed what** (role and policy changes, deletions, Key Vault secret
use and denials, failed sign-ins), **Exceptions and failures** (by problem, new since last week, by release, failing
requests and dependencies, tracing one operation end to end, error logs), **Performance** (including failure spikes,
slow dependencies and services that went silent), **Service Bus** (dead letters, throttling, server errors, backlogs)
and **Search** (query latency, throttled queries, index sizes). Each says which target
it needs: Resource Graph ones use your subscriptions; Application Insights ones need an Application Insights resource
as the target; the others need the named logs sent to the chosen Log Analytics workspace. If those logs aren't there,
the "Why?" says so.

## Learning from the commands

Every command the app shows ("see it yourself" in help flyouts, "Why?" panels, query pages, Kubernetes tabs, live
logs) has **Explain** next to **Copy**. It breaks the command down: what the command does, each flag and value
(`--previous`, `-o tsv`, `--timespan PT24H`…), any command inside `$( … )` or after `&&`, prerequisites (CLI
extensions, roles), links to the official docs, and the KQL it runs, step by step: each `|` stage in plain English
with the functions and operators it uses (`ago()`, `=~`, `make_set()`, `join kind=leftanti`…). On the Queries page,
**Explain query** does the same for the query in the editor and gives the command to run it yourself.

The explanations come from rules in `OpsDashboard.Core/Learning` (`CommandExplainer`, `KqlExplainer`), unit tested
and offline, like the "Why?" rules. Unknown commands and operators are described generically rather than guessed at.
Covered: `az`, `aws`, `gcloud`, `kubectl`, `kubelogin`, `helm` and `redis-cli`.

## Services map

**Services** draws every service that reports telemetry, the calls between them, and what they depend on (databases,
storage, queues, caches, external APIs), left to right by call depth. Each service and call is **healthy**,
**degraded**, **failing** or **silent**, judged by comparing the chosen window (15 minutes to 24 hours) with the one
before it (`ServiceRules`, unit tested). Line colour shows health and thickness shows volume; failing or slow calls are
labelled. Click a service for now-vs-before stats, the calls it makes and receives, its top operations and exceptions,
a command to trace a failure end to end, and (for Kubernetes services) its workloads. Click a line for the same about
the call, its failure codes and what to look at. The *Services* background check raises failing and silent services
and failing or degraded calls as findings.

It's one cloud-neutral map: each cloud plugin provides an `IServiceMapProvider` and the results are merged by service
name, so a system spread across clouds shows as one. **Azure** reads `requests` and `dependencies` from every
Application Insights resource in the environments. A call is matched to the service it reached through Application
Insights' correlation ids, or else by host name (also across Application Insights resources). App Service and Function
apps are recognised from Resource Graph, Kubernetes services from their pod names. **AWS** (X-Ray service graph) and
**GCP** (Cloud Trace) plug into the same interface.

*Telemetry read* lists each source and how much it had, and *Run it yourself* gives the exact queries, which helps
when a map is empty or partial. *Show sample data* draws a made-up shop to show how it works; it's always labelled.

## Resources: where to go next

On the Resources page, click a resource's name for its details, tags, an Explain-able command to show it from the CLI,
and links: to the cloud's own portal (opened in your browser; the small icon by the name goes there directly) and to
app pages that show it, e.g. AKS clusters → Kubernetes, App Services → the services map, Log Analytics workspaces and
Application Insights → a new query against them. The portal link is built in (`PortalLinks`) and works for any cloud from the resource's id: Azure resource ids open in the
Azure portal, AWS ARNs through the AWS console's ARN deep link (including China and GovCloud), and GCP full resource
names on the matching Google Cloud console page (VMs, GKE, Cloud Run, Functions, buckets, Cloud SQL, Pub/Sub; otherwise
the project dashboard). The same link appears wherever a resource shows up: findings, Azure status, Kubernetes
clusters, and the services map (the app and its Application Insights). Other links come from plugins through
`IResourceLinkProvider`.

## Likely cause and the service catalogue

- **Likely cause from error text** (`Core/Explanations/ErrorInsights`, `ErrorWording`, all unit tested): reads an exception,
  stack trace, log lines or a finding's detail for the exception and the line of the app's own code it came from, what it was
  trying to reach, recognised error codes (HTTP, SQL Server, Kubernetes, the app's own wording…) in plain words, and the kind
  of failure (timeout, DNS, auth, TLS, throttling…) with where to look next. Errors no specific rule recognises get their
  "Why?" this way, and findings of Warning or worse show a **Likely cause** box. Each cloud plugin adds what it knows through
  `IErrorKnowledge` (Azure: its service host names and Azure, Entra, Log Analytics and Service Bus codes;
  AWS, Google Cloud and Cloudflare: their service host names and common codes, including whether a Cloudflare 52x means your own server) and looks the hosts up
  through `IDependencyLookup` (Azure: Resource Graph, with network access and Resource Health). Rules only; no AI.
- **Open incidents that may be related** (`Core/Health/RelatedIncidents`): when an error was reaching a service its provider
  reports as broken right now, the Likely cause box shows the incident. It matches strictly: same provider, same service, and
  same region where the error's host name (or the resource found behind it) gives one; otherwise only incidents you follow count,
  with a note to check the region. Access, not-found and configuration errors never match, nor do incidents that began after the
  error. It uses the status the app has already read, so it makes no extra calls. Services come from host names, and for AWS
  also from the .NET and Java SDKs' exception types (`Amazon.S3.AmazonS3Exception`). Those come with every kind of failure, so
  they only match when the error also shows the service failed or didn't answer (a 5xx, an internal error, a timeout).
- **Service catalogue** (Services → click a service → *Who owns this*): owner, team, on-call, repository, runbook, links and
  notes per service, kept with your settings (so exported and imported with them). **Hide** marks known noise, such as a
  developer's machine reporting to a shared environment: it, and the other names the catalogue gives it, are left off the map,
  checks, issues, releases and targets.
- **Shared contracts**: `IChangeFeed` (Timeline and "What changed?"), `IDigestContributor`, `IInvestigationContributor` and
  `ISignalSource`. The Plugins page lists which plugin contributes each.

## App telemetry

The **Telemetry** plugin (`OpsDashboard.Plugins.Telemetry`) works from application telemetry through the cloud-neutral
`ITelemetryProvider` (`Core/Telemetry`). **Azure** reads it from every Application Insights resource in the environment's
scopes; other clouds plug into the same interface. Everything is read-only, and what you mark (resolved, ignored, notes,
saved investigations) is kept locally.

- **Issues** (`/issues`): exceptions grouped by problem across the environments, with counts, users, a 7-day trend and
  the versions they were seen in. Each is **new**, **regressed** (back after you resolved it, or in a version newer than
  the fix), **trending up**, **open**, **resolved** or **ignored** (`IssueRules`). Resolve and Ignore are local, with
  a note. The *Issues* check raises new and regressed issues as findings.
- **Investigate** (`/investigate`): paste a ticket's text, an operation id, a user or a URL, with an "around" time. It
  finds the matching operations and, for the one you pick, lays out every call as a waterfall, then lists the clues:
  the failure that started it, calls much slower than their 7-day normal, how many other operations and users hit the
  same failure around then, changes in the 6 hours before, and evidence from other plugins (Kubernetes: restarts, OOM
  kills, evictions, failed probes and scheduling around that time, via `IInvestigationContributor`). Add notes, save it,
  or **Copy as Markdown** for the ticket.
- **Transaction** (`/transaction/{id}`) shows one operation's calls; the **lookup box** in the top bar goes straight to
  an operation id, user or text across the selected environments. Operation ids anywhere in the app have Copy, Calls
  and Investigate.
- **Slowdowns** (`/performance`): requests and dependency calls slower than their 7-day normal (by ratio and by
  milliseconds, with enough calls on both sides; `PerformanceRules`), or every group. Click one for its stats, a hint
  about where the time goes, the slowest calls and a query for its trend. The *Slowdowns* check raises them hourly.
- **Service targets**: on the Services map's service panel, set an availability and latency target (e.g. 99.9 % and P95
  under 500 ms over 30 days). The panel shows each environment's status and how much error budget is left; the
  *Service targets* check raises fast and slow burn-rate alerts (`SloRules`).
- **Stray telemetry**: the *Stray telemetry* check spots services that start reporting to an environment from a
  developer's machine or without a name (`unknown_service`), most strictly in production-like environments. Requests on
  localhost give a developer's machine away, except from Kubernetes pods and Container Apps replicas (health probes).
- **Why?** for failed calls: SQL error numbers, HTTP status codes and task results in plain words (`CallErrors`), and
  Log Analytics query errors (syntax, missing tables, access, throttling, limits) in the Azure plugin.

*Check settings* on the Issues and Slowdowns pages sets the thresholds: how many times a day makes an issue new, the
slowdown ratio and minimums, the stray-telemetry window and which environments count as production. They're saved with
your settings, so they're exported and imported with them.

## Timeline, planned work and the digest

The **Timeline** page is in the app (`Core/Timeline`); the **Planned work and digest** plugin (`OpsDashboard.Plugins.Timeline`)
adds the rest, on `Core/Changes`, `Core/Planning` and `Core/Digest`. Together they answer "what changed?" and "what happened
since yesterday?".

- **Change feeds** (`IChangeFeed`, all read-only): alerts that fired, provider outages and maintenance, and planned work (core);
  **Azure resource changes** (Resource Graph `resourcechanges`: who created, changed or deleted what, kept by Azure for 14
  days); **Azure configuration changes** (App Configuration settings and feature flags, Key Vault secrets and certificates added
  or updated; setting values are never requested, feature flags only say on or off, and Key Vault is read from metadata; needs
  App Configuration Data Reader / Key Vault Reader); **Kubernetes rollouts**, including Helm; releases, deployment history and
  environment snapshots. A feed that can't be read becomes a blind spot that says why.
- **Timeline** (`/timeline`): what the feeds report and findings as they were first raised, for the selected environments and
  range, with the **first sign of trouble** and the changes in the 2 hours before it as likely causes (`TimelineRules`). Filter
  with words (`orders -nightly`), and copy it as Markdown for a ticket or post-mortem.
- **What changed?** on every Warning-or-worse finding: the changes in the 6 hours before it first appeared.
- **Planned work** (`/planned-work`): a title, environments and a time. New findings raised during it are *held*: recorded and
  shown (tagged "held") but no notification or tray alert until 10 minutes after it ends; critical ones still notify unless you
  say otherwise (`PlannedWorkRules`). It shows on the Overview and the Timeline, and is kept on this machine.
- **Findings tidy themselves**, more carefully: a finding is cleared only once it hasn't been reported for 30 minutes (Settings →
  Findings; or turn clearing off), and never while the check had a blind spot covering it: a blind spot naming an environment
  protects that environment's findings, one naming none protects them all (`ReconcileOptions`).
- **Blind spots that last** (`BlindSpotHistory`, `LongBlindSpotCheck`): each check's blind spots and failures are remembered with
  when they started; one lasting a day becomes a finding, so a check that silently can't see isn't mistaken for "all fine".
- **Digest** (`/digest`): since yesterday (since Friday on Mondays) or a period you pick: findings that opened or came back,
  changes by kind, and new, regressed and climbing issues (`IDigestContributor`; Telemetry adds Issues), attention first. Copy as
  Markdown, or turn on **Every morning** to post it to a Teams channel at the hour you pick (weekends optional; if the app wasn't
  running, it posts when it next runs that day, covering everything since the last one). Posting to Teams is the app's only write
  to anything outside your machine, it's off until you turn it on, and it goes only to the Workflows webhook you give. The webhook
  address works like a password, so it's kept on this machine only (never in exported settings) and shown masked. If posting
  fails, a finding says why.

## Quiet failures: expiry, message queues, background jobs, alerts, health checks

Things that break without an exception in anyone's telemetry. The core defines what's read (`IExpiryProvider`,
`IMessagingProvider`, `IPipelineProvider` in `Core/Expiry`, `Core/Messaging`, `Core/Pipelines`) and
judges it (`ExpiryRules`, `MessagingRules`, `BackgroundJobRules`, all unit tested); the Azure plugin reads it; the
**Quiet failures** plugin (`OpsDashboard.Plugins.Health`) shows it, checks it in the background and adds it to the digest. All of
it is read-only, and each provider that can't be read becomes a blind spot that says which role or network is missing.

- **Expiring soon** (`/expiry`): Key Vault secrets and certificates (name, enabled and expiry date only: values are never read),
  the client secrets and certificates of app registrations you own (Microsoft Graph; turn off in the settings if your tenant
  doesn't allow it), and the TLS certificate of each host you list and of each https health check (handshake only). Warning 30
  days ahead, error 7 days ahead, critical once expired (days in the settings); an untrusted or wrong-name certificate is an error
  whatever its date. Checked every 6 hours.
- **Message queues** (`/messaging`): every Service Bus queue and topic subscription with waiting, dead-lettered and scheduled
  counts, how full it is and when it was last used. Messages are never read or peeked. Flags dead letters, a backlog that keeps
  growing for several checks in a row, a queue over 80% full and an entity that isn't Active; the likely causes come from the
  entity's settings (max delivery count, lock duration, sessions, expiry) and its history. Counts are kept on this machine every 15
  minutes to spot growth.
- **Background jobs** (`/jobs`): Data Factory pipeline and Logic App workflow runs over the last 72 hours, grouped into jobs. A job
  whose latest run failed is an error; one that failed three times in a day, or stopped running (nothing for three times its usual
  interval), a warning. Open one for the failed activities or actions, innermost cause first, with what Data Factory and Logic Apps
  error codes mean (`AzureHealthKnowledge`), and what usually stops a job that stopped. Inputs and outputs are never read.
- **Azure alerts** (`/azure/alerts`, in the Azure plugin; `IAlertProvider` and `AlertRules` in the core): Azure Monitor alerts (log search, metric, activity log, smart detection, Prometheus, Service Health,
  Site Recovery) from Resource Graph, repeat firings of a rule on a target grouped together, with what kind of alert it is and what
  its condition measured. Each rule still firing is a finding at the alert's own severity. Alerts are never acknowledged or closed.
- **Health checks** (core, `HttpHealthCheckService`): add health endpoints per environment on a service's panel on the services
  map. They're called every 5 minutes with GET and no credentials, cookies or redirects; a failure twice in a row is a finding
  (degraded is a warning). If nothing at all can be reached, that's this machine's network (VPN?), so it's a blind spot and no
  service's failure count moves.
  For a site behind Cloudflare, a failing check also says who answered (`IEdgeDetector`, in the Cloudflare plugin): Cloudflare, because it blocked
  the request or couldn't reach your server, or your server itself, with the Ray ID to look it up. A healthy answer from Cloudflare's cache is
  pointed out too, as it doesn't show the server is up. It's read from the same response, so nothing extra is called.
- **Digest**: what expires soon, jobs that failed in the period (including ones that recovered), and alerts that fired.


## Signals

**Signals** (`/signals`) tracks numbers over time and flags when they move. Plugins measure them through `ISignalSource`; the core
keeps the history and judges it (`SignalRules`, unit tested); the **Signals** plugin (`OpsDashboard.Plugins.Signals`) adds the page
and the background check.

- **What's measured**, all read-only:
  - *Message queues*: waiting and dead-lettered messages, and queue size against its maximum.
  - *Azure Monitor metrics* (Reader is enough): SQL, PostgreSQL and MySQL CPU and storage, Cosmos DB RU and throttling, Redis memory
    and load, App Service plan CPU and memory, 5xx responses, Event Hubs and Service Bus throttling, storage availability, Key Vault
    capacity and unhealthy Application Gateway backends (`AzureMetricCatalog`).
  - *Azure limits*: compute and network quotas per region, and AKS node pools against their autoscaler's maximum.
  - *Kubernetes limits*, on any cluster: namespace quotas, CPU and memory requested per node pool, and pods per node.
  - *Health endpoints*: how long each took to answer.
- **Rules**: is above or below, goes up or down (by an amount or a percentage), uses more of its limit than, will reach its limit
  within some days, stops changing, or changes at all; for everything or for names matching a pattern (`*/orders/*`), in the
  environments you pick. Each measure comes with sample rules, and the editor shows what a rule would flag now. A rule raises one
  finding per value it fires for. Without rules, nothing here raises findings.
- **Full in**: when a value reaches its limit if it keeps rising as it did over the last 3 days (a straight line through the points).
- **History**: one point per value every 15 minutes (5 minutes to 4 hours; sources can be turned off) while the app is open, kept
  for 30 days on this machine (the `signals` and `signal_points` tables). Values missing from the latest collection, such as a
  deleted queue's, are shown greyed and never judged. Rules are part of the settings export; the history isn't.

## Releases

**Releases** (`/releases`, `OpsDashboard.Plugins.Releases`) spots new versions, says whether they made things worse and shows what
went into them. The judging is in `Core/Releases` and unit tested.

- **What runs where**: each service's version in each environment, with the ones that differ from most of the row marked.
- **Spotting releases** (`VersionTracker`): from the version each service sends with its telemetry (`application_Version` in
  Application Insights). A new one is a release; an older one taking over again is a rollback. Services that don't send a version
  are named, and can't be compared.
- **Did it make things worse?** (`ReleaseAnalyzer`): the old version in the hour before against the new one in the hour after, on
  failures, P95, exceptions and outgoing calls. The page's help lists the limits. The background check (every 10 minutes) raises a
  finding, which clears when another version takes over or after a day.
- **A release's page**: before and after, what got worse, new exceptions and failing calls each with a "Why?", and a likely cause
  from what the failures share (`ReleaseErrorRules`): all 401s to one host, all 404s, a missing migration…
- **What's in it** (`ICiProvider`): commits, pull requests and work items from **Azure DevOps**, for services with an Azure Repos URL
  in the service catalogue. It uses your Azure sign-in, not a personal access token, and that sign-in is only ever sent to
  `dev.azure.com` and `*.visualstudio.com`. The version has to be the build number or contain the commit SHA.
- **Deployment history** (`IDeploymentHistoryProvider`): what App Service recorded for Function Apps and Web Apps in the last 7 days,
  including slot swaps, redeploys of the same commit and what started them. Failed ones have a "Why did it fail?" with the log.
- **Elsewhere**: releases and deployments are in the Timeline, "What changed?" and the daily digest.
- **Charts on the Queries page**: a result with one time column and numbers is also drawn as a line chart, with the deployments and
  rollouts in that time marked on it (`TimeChartData`, `TimeChart`). Numbers of very different sizes get their own scale.

Reader (or Monitoring Reader) covers telemetry and deployment history; Azure DevOps needs Basic access and Read on the repository,
builds and work items. Releases are kept on this machine for 90 days.

## Changes and cost

**Changes and cost** (`/environments`, `OpsDashboard.Plugins.Environments`) keeps snapshots of each environment and compares them. The
comparing and judging are in `Core/Snapshots` and unit tested.

- **Snapshots**: every resource with its size, tags and configuration (Resource Graph on Azure, through `IResourceInventoryProvider`),
  and its cost per day (`ICostProvider`, Cost Management on Azure). One is taken every 12 hours while the app is open, or on demand.
  The last 60 per environment are kept on this machine (the `snapshots` table).
- **What changed** (`SnapshotDiff`): resources added, removed or changed between any two snapshots, with the settings that differ.
  Values that change by themselves, such as timestamps, are left out. If a snapshot couldn't read everything, or the environment's scopes
  changed, resources that only look added or removed aren't listed, and the page says so.
- **Secrets** (`ResourceProperties`): anything that could be one (keys, passwords, connection strings, SAS URLs, the values of
  environment variables) is replaced by `(hidden)` before it's compared or stored. So a change from one secret to another isn't shown.
- **Cost jumps** (`CostAnalyzer`): a resource group whose latest full day is at least 25% and 20 (in your bill's currency) above the
  average of the 7 days before, both of which you can change, and a service that starts costing money. More than double is an error.
- **Findings**: resources removed or resized since the day before, and cost jumps. Added resources and smaller edits only show on the
  page, in the Timeline and in the digest.

Reader is enough for both, though some billing agreements hide cost from it. Cost that can't be read is a blind spot of its own.

## Search and files

The **Search and files** pages (`OpsDashboard.Plugins.Data`) read what's inside search services and storage accounts, through
`ISearchProvider` and `IBlobProvider` (Azure AI Search and Blob storage on Azure). The judging is in `Core/Data` and unit tested.

- **Search** (`/search`): each index's documents and size, and how each indexer's last run went, with the items that failed and the
  likely cause. A failing indexer is a finding.
- **Your searches**: run a search from a form or as JSON, and save it. With an alert, it runs every 30 minutes and raises a finding when
  too many or too few documents match, or when the newest one is too old.
- **Search keys**: your own sign-in is used first. If a service refuses it, the app can use the service's query keys or admin keys, but
  only if you choose so on the page. It's off by default, kept on this machine and not exported. The keys themselves are never stored.
- **Files** (`/blobs`): browse containers and folders, preview text files, and download to your Downloads folder, never over an
  existing file.
- **Watched folders**: a finding when the newest file is older than you expect, which usually means whatever writes them has stopped.
- **Signals**: documents per index, search storage against its limit, and the age of the newest file in watched folders.

Roles: Reader on the search service for indexes and indexers, **Search Index Data Reader** to search documents, and **Storage Blob Data
Reader** for files. Owner and Contributor don't include reading files. A firewall or private endpoint can still refuse you.

## Licence

[MIT](LICENSE)
