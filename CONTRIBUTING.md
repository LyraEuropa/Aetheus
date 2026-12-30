# Contributing to Aetheus

Thank you for your interest in contributing! This document explains how to get
started and what standards to follow.

## Getting Started

1. **Read the project documentation** at <https://docs.aetheus.sonytumen.com/>: it holds the
   architecture rules, coding standards and deployment guide.
2. Browse the `src/` and `tests/` folders: each module keeps its pages, services and tests side by side,
   and the architecture guard tests under `tests/Aetheus.Back.Tests/Architecture/` state the structural rules.
3. Set up the dev environment (the [README](README.md) lists the prerequisites and the launch commands):
   - A stable .NET 11 SDK, version 11.0.101 or later (`global.json` is a floor with
     `rollForward: latestFeature`, ADR-048)
   - Docker (for the local PostgreSQL container)
   - Run `launch-windows.ps1 -s` (Windows) or `launch-linux.sh -s` (Linux) to start the
     backend, frontend, and required local dependencies, including PostgreSQL.

## Branch Conventions

| Branch          | Purpose                          |
|-----------------|----------------------------------|
| `main`          | Production-ready releases        |
| `develop`       | Active development               |
| `feature/*`     | Feature branches off `develop`   |
| `fix/*`         | Bug-fix branches                 |

## Before Submitting

Run through this checklist:

- [ ] `dotnet build -c Release --warnaserror` -- zero errors, zero warnings.
- [ ] `.\launch-windows.ps1 -ta` (Windows) or `./launch-linux.sh -ta` (Linux) -- unit,
      PostgreSQL integration, and Playwright E2E tests green with their required dependencies.
- [ ] `.\launch-windows.ps1 -c` (Windows) or `./launch-linux.sh -c` (Linux) -- product
      coverage report passes the 80.1% gate (see the testing guide in the online documentation).
- [ ] Architecture Guard Tests pass (migration drift, file size, controller auth).
- [ ] New `.cs` / `.razor` files have the SPDX header:
      `// SPDX-License-Identifier: EUPL-1.2`
- [ ] User-facing strings use `IStringLocalizer<AppStrings>` (EN + FR resx).
- [ ] No `DateTime.UtcNow` / `DateTime.Now` in backend production code -- inject
      `TimeProvider`.
- [ ] No inline `@code` in `.razor` files -- use code-behind `.razor.cs`.
- [ ] DTO text properties carry `[Required]` + `[StringLength]`.
- [ ] Data controllers have `[Authorize]` at class level.

## Coding Standards (Summary)

- **One class per file** (exception: related DTOs may share a file).
- **Code-behind** for Blazor: `.razor` + `.razor.cs`.
- **Least exposure**: `private` > `internal` > `protected` > `public`.
- **Async**: methods end with `Async`, propagate `CancellationToken`,
  `ConfigureAwait(false)` in services/repos.
- **EF Core**: `AsNoTracking()` on reads, `WHERE` before `Include`, no raw SQL.
- **CSS in rem**, responsive, dark-mode aware. No `.razor.css` / inline styles.

The online documentation holds the complete list.

## Commit Messages

Follow [Conventional Commits](https://www.conventionalcommits.org/):

```
feat(module): short description
fix(module): what was broken and how it's fixed
test(module): what coverage was added
docs(module): what was documented
refactor(module): what changed structurally
chore(module): maintenance task
```

## Git Hooks

This project uses [Husky.NET](https://alirezanet.github.io/Husky.Net/) to run
checks before each commit. After cloning, restore the tooling and install the
hooks:

```bash
dotnet tool restore
dotnet husky install
```

The pre-commit hook (`dotnet husky run --group pre-commit`) runs five tasks, defined in
`.husky/task-runner.json`:

1. **`staged-whitespace`** -- the staged `.cs` files must pass `dotnet format whitespace`.
2. **`build`** -- `dotnet build -c Release --warnaserror` (zero errors, zero warnings), with the
   workstation garbage collector to keep memory low.
3. **`spdx-check`** -- verifies every `.cs` / `.razor` file under `src/` and `tests/` contains the
   `SPDX-License-Identifier: EUPL-1.2` header (ignores `obj/`, `bin/`, and `Migrations/`).
4. **`credential-ban`** -- rejects potential secrets (passwords, secrets, keys, tokens) in
   `appsettings.json` / `appsettings.Development.json` of `src/Aetheus.Back`.
5. **`staged-secrets`** -- scans the staged content with the pinned Gitleaks image. Without Docker it
   prints a warning and lets the commit through.

`build` is skipped only when every staged path is documentation: a Markdown file under `docs/` (except
`docs/cli.md`, packed with the CLI), a file under `.claude/`, or a root-level `*.md` (see
`scripts/pre-commit-build.ps1`).

Limit: git does not tell the hook that a commit is an amend, so a documentation-only
`git commit --amend` of a commit made without the hook (clean merge, cherry-pick, rebase) does not
compile that commit. Build it by hand.

If any task fails, the commit is blocked. Fix the issue and retry.

The pre-push hook (`dotnet husky run --group pre-push`) runs three tasks:

1. **`main-merged-into-develop`** -- on a push from `develop` that lacks commits of `origin/main`, merges
   them into `develop`, pushes the merged tip itself, then stops the outer push of the old one.
2. **`quality-precheck`** -- runs the duplication check (jscpd) on the commit being pushed and ESLint on
   the tracked JavaScript files. It needs `npm ci`.
3. **`test-all`** -- runs the full suite, `launch-windows.ps1 -ta`: unit, integration and end-to-end tests,
   against the published LyraEuropa.Blazor package.

Expect a push to take as long as the full suite.

The hook starts by unsetting every repository-local variable git declares
(`git rev-parse --local-env-vars`, `GIT_DIR` and `GIT_INDEX_FILE` among them). `git` exports those to its
hooks, and without the reset every `git` command the test suites spawn in their own temporary
repositories silently targets *this* repository instead. Do not remove that line.

## Security

If you discover a vulnerability, **do not open a public issue**. Follow the
process in [`SECURITY.md`](SECURITY.md).

## License

By contributing, you agree that your contributions will be licensed under the
[EUPL-1.2](LICENSE).
