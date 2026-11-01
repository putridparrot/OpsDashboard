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

Local data (settings, findings, check history, the Kubernetes event archive) is kept in `OpsDashboard/opsdashboard.db`
under the local app-data folder (`%LOCALAPPDATA%` on Windows, `~/Library/Application Support` on macOS,
`~/.local/share` on Linux). Deleting it resets the app.

## Layout

| Project | What it is |
|---|---|
| `src/OpsDashboard.Core` | Cloud-neutral core: shared records, plugin contract, provider capability interfaces, explanation rules, findings, background-check scheduler, page cache, settings, SQLite store. Knows nothing about any cloud. |
| `src/OpsDashboard.Ui` | Shared Blazor components: page header with help flyout, flyout, refresh bar, "Why?" panel, blind spots, environment picker, code editor. |
| `src/OpsDashboard.App` | The app itself: navigation, top bar, theme, Overview, Findings, Plugins, Settings, start-up (`AppStartup`) and the `IDesktopHost` contract the native hosts implement. |
| `src/OpsDashboard.Desktop.Windows` | Windows host: WPF + BlazorWebView, tray icon (coloured by the worst open finding), notifications, dark title bar. |
| `src/OpsDashboard.Desktop.CrossPlatform` | macOS / Linux host: Photino window (also runs on Windows, without a tray). |
| `src/Plugins/OpsDashboard.Plugins.Azure` | Azure: sign-in (Azure CLI / azd / Azure PowerShell login), subscriptions and resource groups, Resource Graph inventory, AKS clusters, Service Health and Resource Health (the **Azure status** page), KQL against Resource Graph and Log Analytics, Azure "Why?" rules. |
| `src/Plugins/OpsDashboard.Plugins.Inventory` | The cloud-neutral Resources page. |
| `src/Plugins/OpsDashboard.Plugins.Kubernetes` | Kubernetes: problems, workloads, routes, Helm releases, events archive, workload pages with pod stories, live logs. |
| `src/Plugins/OpsDashboard.Plugins.Queries` | The query library: save, run and pin queries (in any language a provider offers) to the Overview. |
| `src/Plugins/OpsDashboard.Plugins.Services` | The services map: services, the calls between them and their health, from every cloud's application telemetry. |
| `tests/*` | Unit tests for every rule and judgement (principle 8). |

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
  no secret) and authenticates with a short-lived Entra token. Clusters with only local accounts are listed with a
  "Why?" instead, because their credentials are keys. Needs *Azure Kubernetes Service Cluster User Role* plus a
  read role inside the cluster (e.g. *Azure Kubernetes Service RBAC Reader*).
- **kubeconfig contexts** you add to an environment (local clusters, and EKS/GKE until their plugins exist). The
  file is only read. Contexts that use credential plugins (kubelogin, aws, gke-gcloud-auth-plugin) run them, just as
  kubectl would.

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
namespaces. Not built yet: the monitoring-backed view (Container Insights / Cloud Monitoring), planned as phase 3's
second half.

## Writing a plugin

1. Create a class library (a Razor class library if it has pages) named `OpsDashboard.Plugins.<Name>`, and reference
   it from the host projects so it's copied next to the executable. It's discovered at start-up.
2. Implement `IOpsPlugin`. In `ConfigureServices`, register any of `ISignInProvider`, `IScopeDiscovery`,
   `IResourceInventoryProvider`, `IKubernetesClusterProvider`, `IMonitorTask` and `IExplanationRule`. Keep the
   plugin's own settings with `SettingsService.Plugin<T>(id)` / `UpdatePlugin`.
3. Routable pages (`@page`) in the assembly are picked up automatically; add them to `NavItems` to show them in
   the menu.
4. The **Plugins** page lists every plugin found, its version and file, and what it contributes (worked out from the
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
requests and dependencies, tracing one operation end to end, error logs) and **Performance**. Each says which target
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
