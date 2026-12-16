# Architecture

The overall structure of the project

# art
Any and all media globally relevant to the project

# connectors
Connectors to external vendor's AI agents such as Claude Code/Desktop.

# docs
Any documentation for the RhinoAI project. This is slowly moving to the official McNeel docs.

# rhino
The RhinoAI plugin and related projects.

## panel

All of the html/css/js code related to the AI Panel. This code is 100% agentically generated.

## plugin
The plugin is any code related to the Rhino plugin and any code referencing RhinoCommon.

## router
The Rhino MCP router. An intermediary between the MCP-enabled agent and Rhino to allow it to launch Rhino and capture any crashes.

## sdk
The Rhino.AI sdk, this is WIP and has not been published yet. The sdk intentionally does not reference RhinoCommon at all.

# tests

Any and all tests for the repo, including non-rhino tests.
