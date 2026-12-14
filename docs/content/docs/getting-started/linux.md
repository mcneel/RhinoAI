---
title: Rhino on Linux
icon: terminal
weight: 8
prev: docs/getting-started
next: docs/try-it-out
toc: true
keywords:
  - Linux
  - headless
  - RhinoCore
  - Rhino.Compute
  - router
---

Rhino on Linux has no window: it runs headless. Your AI assistant still drives it through the same Rhino MCP router as on Windows and Mac, but there's no `MCPConnect` command to run, so you point the assistant at the router yourself.

## How it works on Linux

- **Every slot is its own headless Rhino.** When the assistant asks for a Rhino, the router starts a new Rhino process for it, and stops that process when the slot is closed or the assistant exits. There is nothing to click and nothing to close by hand.
- **Rhino 9 only.** Rhino 8 never shipped on Linux. The version names `9`, `WIP` and `BETA` all mean the installed Rhino 9.
- **Each slot is a full Rhino.** Expect roughly half a gigabyte of memory and a few seconds of startup per slot.

## 1. Install Rhino

Install the `rhino3d` package (deb or rpm). See the [Rhino on Linux getting started guide](https://developer.rhino3d.com/guides/compute/compute-linux-getting-started/) for how to install it. The Rhino MCP router comes with the package, inside the Rhino AI plug-in:

```
/usr/lib/rhino3d/Plug-ins/RhinoAI/router/linux-x64/rhino-mcp-router
```

On an Arm machine the folder is `linux-arm64` instead of `linux-x64`.

## 2. Get a licence token

Headless Rhino is licensed with a Core-Hour Billing token. See [Setting up Core-Hour Billing](https://developer.rhino3d.com/guides/compute/core-hour-billing/#setting-up-core-hour-billing) for how to get one. The router passes its own environment on to every Rhino it starts, so the token goes in the assistant's configuration as the `RHINO_TOKEN` environment variable (next step).

Without a token, Rhino starts but doesn't load the Rhino AI plug-in, and `spawn_slot` fails with a message that ends in `set RHINO_TOKEN`.

## 3. Connect your assistant

### Claude Code

```bash
claude mcp add rhino -e RHINO_TOKEN=<your token> -- \
  /usr/lib/rhino3d/Plug-ins/RhinoAI/router/linux-x64/rhino-mcp-router --default-version 9
```

Start a new Claude Code session; `rhino` should be listed under `/mcp`. The token is saved in Claude Code's configuration file, so keep that file private.

### Other assistants

Any MCP client that can launch a local (stdio) server works. Give it:

| Setting | Value |
| --- | --- |
| Command | `/usr/lib/rhino3d/Plug-ins/RhinoAI/router/linux-x64/rhino-mcp-router` |
| Arguments | `--default-version 9` |
| Environment | `RHINO_TOKEN=<your token>` |

For example, in Codex's `~/.codex/config.toml`:

```toml
[mcp_servers.rhino]
command = "/usr/lib/rhino3d/Plug-ins/RhinoAI/router/linux-x64/rhino-mcp-router"
args = ["--default-version", "9"]
env = { RHINO_TOKEN = "<your token>" }
```

### The Rhino-MCP-Platform package

If you installed the Rhino-MCP-Platform package, its router lives in your Rhino package folder instead and is updated with the package:

```
~/.local/share/mcneel/rhinoceros/packages/9.0/Rhino-MCP-Platform/<version>/router/linux-x64/rhino-mcp-router
```

If `XDG_DATA_HOME` is set, that folder is under `$XDG_DATA_HOME` instead of `~/.local/share`.

## Already running Rhino.Compute?

Rhino.Compute can serve the same Rhino tools over HTTP, without the router: each Compute session gets its own headless document. Add `RHINO_MCP_AUTOSTART_PORT=10500` to Compute's environment (`/etc/rhino-compute/environment` for the packaged service) and restart it, then connect to its `/mcp` endpoint with your Compute API key:

```bash
claude mcp add --transport http rhino-compute http://<compute host>:5000/mcp \
  --header "RhinoComputeKey: <your Compute API key>"
```

Use the router when the assistant should start and stop its own Rhinos; use Compute when Rhino already runs as a shared service.

## What doesn't work yet

- **Viewport images.** Headless documents can't be captured with `get_viewport_image` yet, so prompts that render or screenshot a view fail on Linux.
- **The `MCPConnect` and `MCPStart` commands.** Headless Rhino has no command line to type them into. You don't need them: the router starts the MCP server in each Rhino itself, and step 3 replaces `MCPConnect`.

## Troubleshooting

Each Rhino the router starts writes a log:

```
~/.config/McNeel/Rhinoceros/ai/logs/rhino-mcp-host-<slot>-<process id>.log
```

When a slot fails to start, the error from `spawn_slot` includes the last thing that Rhino printed and the path of its log. Logs older than seven days are deleted automatically.

| Message | What to do |
| --- | --- |
| `... set RHINO_TOKEN` | Add the `RHINO_TOKEN` environment variable to the assistant's configuration for the router (step 2). |
| `Could not locate Rhino executable for version '9'` | The `rhino3d` package isn't installed, or is a version without the Rhino MCP host. Install or update it. |
| `Could not locate Rhino executable for version '8'` | Rhino 8 isn't available on Linux. Use `--default-version 9`, or ask for Rhino 9. |

For anything else, see [Troubleshooting](../../troubleshooting).
