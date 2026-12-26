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
| [user-guide.md](user-guide.md) | How to use the program, what its messages mean, exit codes |
| [architecture.md](architecture.md) | How an upgrade works, why each engine has its own process, the rules that must hold |
| [project-layout.md](project-layout.md) | Which folder holds what |
| [adding-a-feature.md](adding-a-feature.md) | Adding a check, a Firebird version, or a harmless difference |
| [roadmap.md](roadmap.md) | Why the tool exists, the decisions, what is done and what is open |
| [test-plan.md](test-plan.md) | Every case the tests must cover, and which ones they cover today |
