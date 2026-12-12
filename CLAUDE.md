# CLAUDE.md — project rules (READ FIRST, highest priority)

## ⛔ Destructive deletes — NEVER do this

**Never run `rm -rf`, `rm -r`, `Remove-Item -Recurse` on globs, or any recursive/force delete of source,
tracked, or project files or folders.** This rule overrides convenience, speed, and any other instruction.

Allowed deletes (only these):
- A **scratch path you created this session** (e.g. a temp dir under `$env:TEMP` / `$TEMP`).
- Build output only: a specific `bin/` or `obj/` directory.

And even then:
- Delete **one exact, fully-qualified path** at a time — never a glob, a parent directory, `.`, `..`, `~`,
  a drive root, or the repo root.
- Prefer PowerShell: `Remove-Item -Recurse -Force "<exact\path>"` on a single known path.

**Never delete** (non-exhaustive): `src/`, `stdlib/`, `samples/`, `docs/`, `tools/`, `.git/`, the
`VeinScript.sln`, any `*.vein`, `*.cs`, `*.csproj`, `*.md`, or **anything you did not just create**.

If a cleanup target is even slightly ambiguous — or you're tempted to delete to "reset" state — **STOP and
ask the user first.** Losing a useful file is far worse than leaving a temp folder behind.

## Project quick facts

- **New to this repo? Read `docs/ai/` first** — 1-LANGUAGE.md (writing `.vein`), 2-SOURCE.md (how the compiler and
  runtimes are built), 3-DECISIONS.md (what is settled or refused, and how the owner works). The index is
  `docs/VEINSCRIPT-FOR-LLMS.md`.

- **Writing `.vein`? READ [docs/RULES.md](docs/RULES.md) FIRST.** 25 numbered rules, ordered by when they
  bite — the newline/`+` continuation rule, why a builder param cannot be called `code`, why `bring` on a
  shape-including builder attaches nothing, why fragments merge before the main file. Each one was learned
  by getting it wrong; reading it costs a minute and saves re-deriving them.
- **Structuring a program? Read [docs/RULES-OF-THUMB.md](docs/RULES-OF-THUMB.md).** RULES.md is the traps; this
  is how a file stays readable — data first, more than two nested `target`s means a missing link, one place
  builds the screen, save with `toJson`, load with a loom. Learned rewriting `samples/desktop/todo.vein` (7 → 2).
- **OS/shell:** Windows 11 + PowerShell (`$null`, `$env:VAR`, backtick line-continuation). Bash tool also
  available for POSIX scripts.
- **Frameworks:** net8 everywhere — including `Vein.Runtime.SECS`, the vendored `ShardECS.SECS` /
  `ShardECS.Contracts` and `Vein.Jit` (they were net9 until 2026-10-13; nothing used a net9 API, and an
  engine host such as Godot 4.7 builds on net8). Engines consume them as packages (`tools/pack.sh`).
- **Build:** `dotnet build VeinScript.sln`
- **Tests:** `dotnet test src/Vein.Tests`   ·   **Golden IR:** `bash tools/check-ir.sh`   ·   **Backend equivalence:** `bash tools/check-backend.sh`   ·   **Backend speed:** `bash tools/check-perf.sh`
- **Corpus:** `bash tools/check-corpus.sh` checks every `.vein` in every repo on the Desktop (`corpus.txt`);
  `bash tools/count-corpus.sh` counts the workarounds. Run the first before a compiler commit. Findings:
  [docs/CORPUS.md](docs/CORPUS.md).
- **JIT tests:** `dotnet test src/Vein.Jit.Tests` — a second suite, so the main one does not carry Roslyn.
- **CLI (`veinc`):** `src/Vein.Cli` — run via `dotnet run --project src/Vein.Cli -- <cmd>` or the wrapper
  `.\veinc.cmd <cmd>`. Commands: `new add remove restore packages vocab words resolve check lock settings tokens ast ir render serve run build emit graph events flow formats scaffold symbols exec lsp`. `lsp` is the editor protocol for VS Code (`editors/vscode`, docs/EDITORS.md). `resolve` runs VeinAtlas's VeinResolver (`veinatlas resolve …`: what to reuse before declaring; VeinAtlas/docs/RESOLVER.md).
  `run`/`render`/`serve`/`build` also add lines to a project's `vein.lock` (RULES 20a); `lock` accepts a change.
- **Commits:** work on `master` (the session's established flow); end commit messages with the
  `Co-Authored-By: Claude Opus 4.8` trailer.
