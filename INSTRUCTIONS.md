# Repository rules

These rules apply to people and coding agents alike. `AGENTS.md` only points here.

## Scope

- AmHitz is an independent open source project. Code, tests, samples and package metadata must not mention or depend on any application that uses it.
- Platforms are Windows and macOS. Do not build anything for Linux or ChromeOS yet, but keep the contracts free of Windows and macOS specifics.
- Cameras, fingerprint readers and scanners are not built until the maintainer has approved them.

## Language

- Code, API, JSON, commit messages, README and documentation are in English.
- User-visible text comes from resources and ships in English and German. Do not hard-code it.

## Things that must not break

- **No unnoticed duplicate print.** The order is: store the print run id, have the server confirm the start, record the handover, print, store the result, acknowledge. After a crash the outcome is unknown; the job is never printed again on its own.
- Never claim "printed". The furthest state is "handed over to the printer".
- The client polls. The server never connects to a client.
- Pairing codes work once and expire.
- Device tokens exist only as hashes on the server and only protected on the client. They never appear in the bridge, in addresses or in logs.
- The bridge answers only the main document of the configured origin. Frames, foreign pages and secondary windows cannot reach it.
- The user confirms a pairing in a dialog outside the web page.
- Limits on size, count and time stay in place, and so do the HTTPS rules.

A change that touches one of these points needs a test that fails without it.

## Dependencies

- Allowed licenses are MIT, BSD and Apache-2.0. Ask the maintainer before adding anything else.
- No commercial or dual-licensed components.
- Record every third-party component that is shipped in `THIRD-PARTY-NOTICES`, in the same change that adds it.

## Code

- Prefer the smallest change that solves the problem. Reuse what exists.
- Migrations belong to the host application. The packages contain none.
- Tests never print on paper. On Windows they use "Microsoft Print to PDF" with an output file.

## Tests

```powershell
dotnet test tests/AmHitz.Tests
dotnet test tests/AmHitz.Client.Windows.Tests
dotnet test tests/AmHitz.Client.Mac.Tests
dotnet test tests/AmHitz.Shell.Windows.Tests
dotnet test tests/AmHitz.Shell.Mac.Tests
```

- The Windows tests need the printer "Microsoft Print to PDF" with A4 as its paper. Do not run them twice at the same time: both runs would share one printer queue.
- The shell tests open real windows for a moment, so they need a signed-in session. On Windows they also need the WebView2 runtime. The test for a missing runtime needs a console without administrator rights, so CI leaves it out.
- With `AMHITZ_TEST_PICTURES`, the Mac shell tests write pictures of the windows into that folder.
- The Mac tests are skipped on other systems. The keychain tests need a signed-in session and are skipped over SSH.
- `AMHITZ_TEST_SQLSERVER` holds a connection string without a database. The test creates its own database and deletes it. Without the variable it is skipped.
- `AMHITZ_TEST_QUEUE` names a print queue on the Mac. The test stops the queue, checks what has arrived and cancels it, so nothing is printed.
- `scripts/smoke/Test-Packages.ps1` packs everything and uses the packages in new projects outside of the repository.
- `scripts/smoke/Test-Publishing.ps1` tests the rules for publishing with made-up packages. Nothing leaves the computer.
- CI runs all of this on Windows and macOS. There a skipped test counts as a failure, so that no gap goes unnoticed. Text-only changes do not start it.

## Documentation

- `docs/README.md` is the index. Folders: `plans`, `explanation` (with `decisions`), `tutorials`, `how-to`, `reference`, `history`. Create a folder when its first document exists.
- Scripts live in `scripts/build`, `deploy`, `dev`, `db`, `smoke` or `tools`.
- Markdown and source files are UTF-8 with BOM. After changing text, search for broken characters: `rg "\x{FFFD}|\x{00C3}|\x{00E2}|\x{251C}"`.

## Git

- [Conventional Commits](https://www.conventionalcommits.org), imperative, no trailing period. Bug fixes always use `fix:`.
- No tags, releases, package publications or change of repository visibility without an explicit order from the maintainer.
- Never commit secrets, customer names or internal addresses.
- State openly what could not be tested, especially on macOS.
