# Notes for AI coding agents

## Status

FireUpdater is at the planning stage: there is no code yet. The plan is [docs/roadmap.md](docs/roadmap.md).
Do not describe anything as built that is not. `docs/architecture.md`, `docs/project-layout.md` and
`docs/adding-a-feature.md` are written in Phase 0, together with the first code. Until they exist, the
roadmap's "Technical decisions" and "Safety rules" are the source of truth.

## Start here

1. **Use the code graph first.** When `graphify-out/graph.json` exists, answer "where is X / what is in
   this file / what is around this idea" from the graph before searching or reading raw files:
   - `graphify def NAME`: where a type, method or function is defined.
   - `graphify outline FILE`: a file's symbols with line numbers.
   - `graphify explain NAME`: a node and its connections.
   - `graphify query "<question>" --seed NAME --depth 1`: a focused view around a known symbol.

   Use the full graph as a symbol index. It includes calls and references, including inferred links.
   Confirm callers, call sites, and test coverage with `rg` and the source. Check the commit recorded
   in `graphify-out/GRAPH_REPORT.md` against `HEAD` when freshness matters.

   Missing the full graph? Build it with `/graphify .`.
   After substantial changes, refresh it with `/graphify . --update`. Never commit `graphify-out/`.
   Details: [docs/README.md](docs/README.md#the-code-graph).
2. **Find the right doc in [docs/README.md](docs/README.md).** It is the index of every project
   document, with a table that maps common questions to sections. Every doc lives in `docs/`.
3. Before implementing, read and follow [docs/roadmap.md](docs/roadmap.md) and, once they exist,
   `docs/adding-a-feature.md`, `docs/architecture.md` and `docs/project-layout.md`.
   These docs and the relevant feature specifications are the source of truth. Do not invent
   architecture, APIs, conventions or workflows.

## Working style: ponytail

- At the start of a session, activate the `ponytail` skill at its default `full` level and keep it on
  until the user says "stop ponytail" or "normal mode".
- Make the smallest complete change: reuse existing code, finish every caller, test and fixture the
  change touches, and name what was skipped or not checked at the end of the reply.

## Git and collaboration

- USE A BRANCH FOR YOUR IMPLEMENTATION DO NOT COMMIT/PUSH TO MAIN
- Check `git status` and the current branch before modifying anything.
- Always work on a dedicated branch when implementing changes.
- Never commit, push, merge or rewrite Git history without explicit approval.
- Never discard, reset, clean, revert or delete existing work without explicit approval.
- Never add an AI as co-author: no `Co-Authored-By: Claude …` (or any other AI) trailer in commit
  messages, and no AI attribution line in pull request descriptions.

## Understanding the project

Before implementing a feature:

- Read the relevant documentation and design specifications.
- Inspect the existing implementation and tests. Read complete relevant classes and interfaces, not
  just isolated snippets.
- Search for existing methods, properties, commands and types before introducing new ones
  (`graphify def` first).
- Understand the boundary between the main process and the per-engine worker processes (roadmap,
  "Technical decisions").
- Reuse established project patterns instead of creating parallel implementations.

## Planning

For substantial features or changes affecting multiple components:

1. Inspect the roadmap and the relevant design specification.
2. Identify affected projects, classes, interfaces, Firebird kits, fixtures and tests.
3. Identify dependencies, architectural constraints, risks and edge cases.
4. Divide the implementation into small, independently verifiable phases.
5. Define concrete acceptance criteria for every phase.

Save the plan as `docs/plans/<feature>.md` (create the folder if needed), never in the repository root.
Delete it once the feature is merged and its outcome is in architecture.md, project-layout.md and the
roadmap, so finished plans don't pile up.

Do not begin substantial implementation before the plan has been reviewed and approved. Small,
isolated bug fixes do not need a formal plan.

**Only if you are Claude Opus:** in plan mode, make plans more detailed than strictly necessary.
Simpler implementation tasks are often delegated to Sonnet, which benefits from explicit steps,
affected files, dependencies and acceptance criteria.

## Implementation

- Implement one phase at a time, in small, coherent changes instead of rewriting entire subsystems.
- Preserve existing APIs and architecture unless the specification explicitly requires changes.
- Reuse existing infrastructure, commands, interfaces and utilities. No duplicated logic, and no
  duplicate classes, members, properties or commands.
- No placeholder implementations, empty methods or fabricated functionality.
- Do not silently ignore method arguments or configuration options.
- Implement complete functionality, including the command line, the interactive screen, exit codes,
  error handling and cleanup where applicable.
- Do not modify unrelated functionality to make a feature appear complete.

## Build and verification

After each coherent implementation phase: build the affected project, run the relevant tests, fix
errors before the next phase, and check for regressions.

Before declaring a feature complete: build the complete applicable solution, run the relevant test
suites, verify every acceptance criterion, and inspect the final Git diff.

Pay particular attention to:

- The source database: it is never opened for writing, renamed or deleted, on any code path.
- Cancellation (Ctrl+C) and crashes: no half-written output may be left looking like a finished one.
- One Firebird engine per process: never load two `fbclient` or `fbembed` versions into the same process.
- Character sets: compare raw bytes, and never let a connection charset convert data silently.
- Very large databases: stream rows and blobs, never load a table whole, check free disk space first.
- Passwords: never on a child process's command line, in a log or in a report.
- Correct reporting: "verified" may only be printed when the comparison ran and matched.

Build and test commands go in the [README](README.md) when Phase 0 creates the solution.

Never claim that something compiled or passed tests unless you actually ran the relevant command. If a
required compiler, dependency or environment is missing, report the limitation explicitly.

## Testing

- Add or update tests for new functionality: normal operation, error conditions and edge cases.
- Use temporary databases for tests. Never run destructive operations against production or real
  user databases.
- Every migration bug gets a fixture database that reproduces it before it is fixed.
- Do not weaken, remove or bypass existing tests merely to obtain a passing result.
- Report tests that could not be executed.

## Documentation

- Every project document lives in `docs/` and is listed in [docs/README.md](docs/README.md). Do not
  add Markdown files to the repository root; add a new doc to `docs/` and to that index.
- After implementing a feature (from Phase 0 on), review `docs/architecture.md` and `docs/project-layout.md` and update
  both whenever responsibilities or structure changed.
- Update the roadmap only when the corresponding acceptance criteria have actually been met.
- Keep documentation consistent with the code. Never document planned or incomplete functionality as
  implemented.

## Final report

At the end of an implementation, report:

1. What was implemented.
2. Which files and projects were changed.
3. Build results, including the commands executed.
4. Test results.
5. Acceptance criteria that were met or not met.
6. Remaining limitations and anything requiring manual verification.

Be precise. Never exaggerate completion.
