# The demo

The real app and plugins in a browser, watching a made-up shop on the day its payments broke. It's for the website's pictures, trying
out a change, and showing the app without showing your own systems. It isn't part of what's shipped.

```sh
dotnet run --project tools/OpsDashboard.Demo                                    # http://127.0.0.1:5199
dotnet run --project tools/OpsDashboard.Demo -- --off azure/messaging,redis     # with parts or plugins switched off
dotnet run --project tools/OpsDashboard.Demo -- --port 5300
```

- It doesn't sign in to Azure, use your kubeconfig, or open the app's own database. Settings and history are kept in memory, so a
  restart puts everything back. That's why switching off a plugin on its Plugins page does nothing: use `--off`.
- Only Azure's data is made up. The AWS, Google Cloud and Cloudflare status pages read the real public status when you open them.
- Investigate, Slowdowns, Queries, Search, Files and Azure alerts have no made-up data yet.
- It answers only on this machine. Like the app, it has no sign-in, so don't expose it.

## Taking the website's pictures

Needs Node.js 20.11 or later and Google Chrome.

```sh
cd tools/OpsDashboard.Demo/pictures
npm install
npm run pictures                       # all of them, about a minute
npm run pictures -- services cost      # only these
```

It builds the demo, starts a copy of its own on port 5198, and writes light and dark WebP files to `docs/img` (set `OUT` to put
them elsewhere). The times and dates in the pictures are those of the run. Look at them before committing, and check that the
descriptions (`alt`) in `docs/index.html` still fit. A new page goes in the list at the top of `take.mjs`.

## The made-up data

`DemoAzure` in `DemoPlugins.cs` replaces the Azure plugin's providers with the ones in the other `Demo*.cs` files. When a
provider interface changes, its demo version has to change too, or the solution won't build.
