# FireUpdater docs

Every project document lives in this folder. Read this page first, then only what the task needs.
Rules for AI agents are in [AGENTS.md](../AGENTS.md).

## The code graph

A local knowledge graph of the repo lives in `graphify-out/` (`graph.json`, `GRAPH_REPORT.md`) once there
is code to index. It is gitignored: build it with `/graphify .` and refresh it with `/graphify . --update`
after substantial changes. Never commit it.

| Need | Command |
| ---- | ------- |
| Where a type or method is defined | `graphify def NAME` |
| The symbols in a file, with line numbers | `graphify outline FILE` |
| A node and what it connects to | `graphify explain NAME` |
| The code around an idea | `graphify query "<question>"` |

The graph is a snapshot. Confirm callers and tests with a text search before editing.

## Which doc answers what

| Doc | Read it when you need |
| --- | --------------------- |
| [roadmap.md](roadmap.md) | What the tool does, the technical decisions, the phases, what was already tested, and the difficulty evaluation |

Written in Phase 0, with the first code: `architecture.md`, `project-layout.md`, `adding-a-feature.md`.
