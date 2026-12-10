# AGENTS.md

Orientation for AI coding agents (Claude Code, Codex, Copilot, Cursor, ...) working in this repository. Human-facing docs: [README.md](README.md), [CONTRIBUTING.md](CONTRIBUTING.md).

## What this is

Agent HUD is a small always-on-top Windows overlay (WPF, .NET 9) that discovers running **Claude Code** and **Codex** sessions by reading their local session files, groups them by project, and shows each session's state (working, waiting for input/approval, completed, rate-limited, ...). Double-clicking a session opens the project and conversation in VS Code. It also shows 5-hour / weekly usage gauges and can auto-resume sessions after a usage limit resets. A separate native macOS port (SwiftUI) lives in `src/AgentHud.macOS/`.

## Layout

```
AgentHud.sln
src/AgentHud.Core/          net9.0 class library — no UI, all parsing/state/usage/settings logic (testable)
  Models/                   AgentSession (record), AgentState, AgentType, LimitWindow, OpenTarget,
                            ClaudeTelemetry, CodexTelemetry
  Discovery/                IAgentProvider, ClaudeCodeProvider, CodexProvider, OpenCodeProvider,
                            CursorProvider, AntigravityProvider, AgentDiscoveryService,
                            Paseo (PaseoHome, PaseoMapper), PaseoClient, RateLimitParser,
                            GitRoot, ProcessSnapshot, ProcessCommandLine, SessionFileReader
  Sessions/                 SessionMerger (Paseo + supplemental local dedup/sticky headless),
                            SessionSourceCoordinator (Auto/Native/Paseo async switching),
                            SessionStore (completion tracking, dismiss, headless groups, transitions, rate-limit due)
  Usage/                    UsageAggregator (pure usage gauge evaluation across all agents)
  Settings/                 AppSettings, PlacementJsonStore (backwards-compatible placement.json)
  AutoResumer.cs            runs `claude --resume` / `codex exec resume` after a limit resets
  UpdateChecker.cs          picks a newer GitHub release + matching zip asset (auto-update)
  RateLimitNotifier.cs      decides which sessions get a "limit reset" notification
  TurnTimer.cs              tracks elapsed work duration per turn
  DiscordNotifier.cs        Discord webhook notification formatting & delivery
  MagicPacketListener.cs    UDP Wake-on-LAN magic packet detection
  RemoteControlLauncher.cs  launches Claude Remote Control on wake
  MemoStore.cs              global + per-project notes (memos.json)
  ClaudeLimitLink.cs        statusLine script per Claude config root (~/.claude, CLAUDE_CONFIG_DIR) to read rate_limits
  ClaudeLimits.cs           Claude statusLine + API snapshot parsing & freshness policy
  ClaudeAccount.cs          Claude oauthAccount identity & config root discovery
  AntigravityUsage.cs, AntigravityImageQuota.cs, CursorUsage.cs, OpenCodeGoUsage.cs
  Loc.cs, Strings.tsv       localization table — single source for Windows AND macOS (see Conventions)
src/AgentHud/               net9.0-windows WPF app (WinExe)
  HudApplication.cs         composition root & coordinator wiring Core engine to Windows services & ViewModels
  MainWindow.xaml(.cs)      thin window shell: chrome, drag, minimize/expand, virtual desktop pin, child windows
  SettingsWindow, MemoWindow, NotificationWindow (.xaml/.cs)
  ViewModels/               ObservableObject, CollectionSync, HudViewModel, SettingsViewModel,
                            SessionRowViewModel, UsageRowViewModel, HeadlessGroupViewModel
  Services/                 SessionLauncher, NotificationManager, RemoteControlService, UpdateService
  Usage/                    DpapiCookieStore, CookieUsageClient<T>, WebLoginWindow (shared WebView2 login)
  ClaudeUsageApi.cs         claude.ai usage API polling (via WebViewFetcher, DPAPI-stored key)
  CursorUsageApi.cs, OpenCodeGoUsageApi.cs, AntigravityUsageCli.cs, WebViewFetcher.cs
  AppUpdater.cs             auto-update: download + SHA-256 + extract, apply-update.ps1 swaps files after exit
  Windows/                  VirtualDesktopPin (PinWindow P/Invoke), VirtualDesktopFollower (fallback),
                            PaseoWindows, SleepInhibitor
  native/                   VirtualDesktopAccessor.dll + vda.json (bot-managed, do not hand-edit)
src/AgentHud.macOS/         Swift Package (macOS 14+), separate port, also has OpenCode providers
tests/AgentHud.Tests/       xUnit test project split by domain (*Tests.cs)
scripts/                    update-vda.ps1 (DLL verify/update), build_app.sh (macOS bundle),
                            gen_agent_artwork.py (XAML icon paths → Swift), bench_*.swift
docs/                       vscode-session-open.md (VS Code URI investigation), images/
.github/workflows/          build.yml (CI), release.yml (v* tag → zips), update-vda.yml (weekly)
```

## Data flow

```
Local providers (Claude/Codex/OpenCode/Cursor/Antigravity)   PaseoClient (WebSocket)
            │                                                        │
   AgentDiscoveryService                                       SessionMerger
            └──────────────────────────┬─────────────────────────────┘
                             SessionSourceCoordinator
                                       │ Replace(merged)
                                  SessionStore   — completion (5 min), dismiss, headless groups,
                                       │           transitions, due limit resets, sleep check
                                       │ SessionSnapshot
                                HudApplication   — AutoResumer, NotificationManager, SleepInhibitor,
                                       │           UsageAggregator (Paseo / native usage sources)
                                       ▼
                     HudViewModel / SettingsViewModel ──▶ MainWindow / SettingsWindow
```

## Where to look

| Task | Start here |
| --- | --- |
| Session state is wrong for Claude | `ClaudeCodeProvider.MapState`, `ReadTranscriptAsync` (AskUserQuestion, ScheduleWakeup, background tasks, rate_limit errors, token usage) |
| Session state is wrong for Codex | `CodexProvider.DiscoverAsync` (event → state mapping, `request_user_input`, `ActiveWindow`) |
| Session state is wrong for OpenCode | `OpenCodeProvider` (`MapV2State` over `session_v2` + `session_message` for v2, `MapState` over `session` + `message` + `part` for v1) |
| Session state is wrong for Antigravity (`agy`) | `AntigravityProvider` (`~/.gemini/antigravity` for the VS Code extension `google.google-antigravity` and `~/.gemini/antigravity-cli` for CLI; `conversation_summaries.db`: `status`, `not_fully_idle` → `Monitoring`, `killed`; subagent rows hidden; `brain/<id>/.system_generated/logs/transcript.jsonl` pending `ask_question` → `WaitingForInput`; `presence/<id>.lock` OS lock marks open sessions active while idle; open `conversations/<id>.db-wal` covers runs whose summary row is not written yet; active states only while an `agy` process is alive) |
| Paseo integration (session source switch, WS protocol, usage, deep link) | `SessionSourceCoordinator` (Auto/Native/Paseo; stops `AgentDiscoveryService` asynchronously while Paseo is active), `SessionMerger` (deduplicates supplemental local Claude/Codex/Antigravity runs against Paseo native keys + sticky headless/fallback), `PaseoClient` (`ws://127.0.0.1:6767/ws`, no auth: `hello` with capabilities `all_providers` and `background_agents` → `fetch_agents_request{includeBackground: true, subscribe}` + `agent_update`, `usage.list_reports.request` every 90 s, `ping` every 15 s), `PaseoMapper`, `PaseoHome`, `Windows/PaseoWindows.cs`. Verified against Paseo daemon 0.19.3 |
| Green check / completion / dismiss / notifications | `SessionStore` (`TrackCompletionUnlocked`, `Dismiss`, `DetectTransitionsUnlocked`, `BuildHeadlessGroups`), `AgentSession.DisplayState`, `NotificationManager` |
| Usage-limit reset time parsing | `RateLimitParser.ParseReset`, `CodexProvider.ExhaustedWindowReset` |
| Claude limit source choice / staleness | `ClaudeLimitPolicy`, `ClaudeLimitSnapshot` (`src/AgentHud.Core/ClaudeLimits.cs`), `ClaudeLimitLink`, `ClaudeUsageApi.Snapshot`/`Enabled` |
| Auto-resume command line / CLI lookup | `AutoResumer.CreateStartInfo`, `FindOnPath`, `NewestExtensionBinary` |
| Magic packet → Claude Remote Control | `MagicPacketListener` (UDP, MAC/SecureOn match), `RemoteControlLauncher`, `RemoteControlService` |
| Usage gauges (5h / weekly, pace marker) | `UsageAggregator.Evaluate` (Core), `UsageRowViewModel`, `ClaudeUsageApi`, `ClaudeLimitLink`, `CookieUsageClient<T>` (`CursorUsageApi`, `OpenCodeGoUsageApi`), `DpapiCookieStore` |
| Antigravity (`agy`) usage gauges | `AntigravityUsage.Parse` (Core, `agy -p /usage --output-format json`), `AntigravityUsageCli` |
| Antigravity image-generation limit | `AntigravityImageQuota` (Core): `/usage` has no image bucket, so it is counted from `generate_image` tool calls in `~/.gemini/{antigravity,antigravity-cli}/brain/<id>/.system_generated/logs/transcript.jsonl` |
| Double-click → VS Code / Cursor / Paseo | `AgentSession.ResolveOpenTarget`, `OpenTarget`, `SessionLauncher.OpenAsync`; background in docs/vscode-session-open.md |
| Status colors | `StateBrushConverter` |
| A new setting | `AppSettings` + `PlacementJsonStore` (Core) + `HudApplication` + `SettingsViewModel` + `SettingsWindow.xaml` + strings |
| UI text / translations | `src/AgentHud.Core/Strings.tsv` (copy byte-for-byte to `src/AgentHud.macOS/AgentHud/Resources/Strings.tsv`); XAML uses `{local:Tr Key}`, C# uses `Loc.T` / `Loc.F`, Swift uses `Localiz.current.string` |
| Supporting a new agent | implement `IAgentProvider`, add a value to `AgentType`, register it in `HudApplication` |
| Auto-update (release check, install) | `UpdateChecker.Pick` (Core), `AppUpdater`, `UpdateService`; asset flavor comes from `-p:UpdateAsset=` in release.yml (dev builds have none → disabled) |
| Virtual desktop pinning | `Windows/VirtualDesktopPin.cs`, `Windows/VirtualDesktopFollower.cs` |

Prefer searching by symbol name (`grep -rn "TrackCompletion" src`) over line numbers; files are compact and dense.

## Commands

Windows, PowerShell:

```powershell
dotnet build AgentHud.sln -c Release
dotnet test tests/AgentHud.Tests/AgentHud.Tests.csproj -c Release --no-build
dotnet run --project src/AgentHud/AgentHud.csproj                            # run the HUD
./scripts/update-vda.ps1 -Verify                                             # DLL integrity (CI step)
```

macOS: `./scripts/build_app.sh` (output `src/AgentHud.macOS/dist/AgentHud.app`).

## Conventions

- C#: file-scoped namespaces, nullable enabled, `record` + `with` for immutable session snapshots, compact one-line members. Match the surrounding density.
- Code comments are mostly Korean; docs/README are English. Commit messages and PR titles: short English imperative (`Fix Codex session state after turn abort`).
- Keep agent-format parsing inside the provider. When relying on an external tool's internal format or URI, note the verified version in a comment or doc.
- Tests: add an xUnit `[Fact]` to the matching domain file under `tests/AgentHud.Tests/` for behavior changes. Never read the real `~/.claude` / `~/.codex`; create fake session files under `TempDir` like existing tests. Use `TimeProvider` injection for time-dependent logic.
- Strings are one table for both ports: edit `src/AgentHud.Core/Strings.tsv`, then `cp src/AgentHud.Core/Strings.tsv src/AgentHud.macOS/AgentHud/Resources/Strings.tsv` (SwiftPM can't reference files outside the package). CI fails if the two differ. Keys unused by one port are fine.
- Do not edit `src/AgentHud/native/*` by hand; the Update VirtualDesktopAccessor workflow opens PRs for it.
- macOS code is maintained by @hail-kang; Windows-only maintainers cannot test it.

## Runtime files

`%LOCALAPPDATA%\AgentHud\`: `placement.json` (window position + all settings), `memos.json`, `auto-resume.log`, `remote-control.log`, `claude-statusline.ps1` + `claude-limits.json` + `claude-statusline-inner.txt` (status-line link, default on; chains/restores any existing user status line; non-default config roots get the same files under `claude-roots/<name>-<hash>/`), `claude-session.bin` (DPAPI-encrypted claude.ai sessionKey, opt-in advanced option), `webview2/` (WebView2 profile), `agy/` (working dir + `agy-usage.log` for the Antigravity usage query), `update/` (downloaded release zip, staged files, `apply-update.ps1`, `update.log`).

macOS: `~/Library/Application Support/AgentHud/` holds the equivalent `claude-statusline.sh` + `claude-limits.json` + `claude-statusline-inner.txt` (see `ClaudeLimitLink.swift`). No sessionKey API is ported to macOS.
