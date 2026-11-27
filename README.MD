# Zoe — AI Personal Mentor

[![CI](https://github.com/Vanndavid/zoe/actions/workflows/ci.yml/badge.svg)](https://github.com/Vanndavid/zoe/actions/workflows/ci.yml)

Zoe is a Windows desktop AI mentor that observes your digital behavior, compares it against your goals, and intervenes at the right moment with evidence-based coaching.

## Architecture

```
Sensors → Event Bus → Event Store (SQLite) → Context Engine → Rule Engine → Decision Engine → AI Engine → UI
```

Built with Clean Architecture + Event-Driven design on .NET 8.

## Solution Structure

```
Zoe.sln
src/
  Zoe.Domain/           Entities, enums, value objects
  Zoe.Application/      Service interfaces and business logic
  Zoe.Infrastructure/   SQLite, EF Core, event bus, DI
  Zoe.Windows/          WindowMonitor, IdleMonitor (Windows)
  Zoe.AI/               Prompt builder, coach service, LLM client
  Zoe.UI/               WPF dashboard (Windows only — build on Windows)
  Zoe.Host/             Console harness for dev testing
tests/
  Zoe.Tests/            Unit and integration tests (30 tests)
```

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Windows 10 (1809+) or 11 for the WPF UI, toast notifications, and live activity monitoring

## Build and Test (Linux or Windows)

```bash
dotnet restore
dotnet build
dotnet test
```

## Run the Console Harness

Publishes sample events and runs context, memory, coaching, and export pipelines. It uses its own `zoe-host.db` so sample data never touches the WPF app's database:

```bash
dotnet run --project src/Zoe.Host/Zoe.Host.csproj
```

## Run the WPF App (Windows only)

```bash
dotnet run --project src/Zoe.UI/Zoe.UI.csproj
```

Pass `--minimized` (e.g. `Zoe.exe --minimized`) to start directly in the system tray without opening the window. Closing the window hides Zoe to the tray so monitoring and toasts keep running; use the tray menu to open the window, pause or resume monitoring, or quit. Only one instance runs per user session — launching a second copy brings the existing window to the front.

The WPF app provides a timeline view, goal management, settings (including life profile), and monitoring controls.

Data, logs, and backups live under `%LOCALAPPDATA%\Zoe` (overrideable with `ZOE_DATA_DIR`):
- `zoe.db` — SQLite database (any legacy `zoe.db` in the working or app folder is copied across on first run and renamed to `zoe.db.moved`)
- `logs/zoe-yyyyMMdd.log` — daily rotating logs (14 days retained)
- `backups/zoe-yyyyMMdd-HHmm.db.dpapi` — daily online SQLite backups, encrypted with Windows DPAPI so only your Windows account can read them (7 newest retained). Restore one from **Settings → Data**.

Raw window and idle events older than 180 days (change it with **Keep raw activity** in Settings; 0 keeps them forever) are folded into the daily activity spans and deleted, so the database stays small while stats for those days stay the same. **Settings → Data** also exports everything to one file, optionally encrypted with a password (AES-GCM), and imports such a file into a fresh install.

While monitoring is running, Zoe checks every minute whether to intervene and shows a Windows toast when it does. It stays quiet while you are idle, outside work hours (default 09:00–17:00), during deep work, and for 15 minutes after each intervention (max 3 per hour). The check interval is `Coaching:EvaluationIntervalSeconds` in `src/Zoe.UI/appsettings.json`.

## Daily check-in

On each check-in day (weekdays by default; change the days and times under **Settings → Daily Check-ins**), Zoe asks in the morning for the one thing that matters today, with a line about how the previous check-in day went. Your answer becomes a commitment due at the evening check-in, when Zoe asks whether you did it: **Yes**, **Partly**, **No**, or **Move it** to the next check-in day, with an optional note on what got in the way. If the day had no commitment, the evening check-in offers to set one for tomorrow instead. The **Today** strip at the top of the window shows today's commitments and how they went, and lets you set the day's one thing yourself if you missed the morning toast.

## Activity rules

One classifier decides what each activity is (Work, Learning, Admin, Communication, Leisure, Distraction or Unclassified) and, optionally, which goal it serves. It reads the rules under **Settings → Activity rules**: each matches an app's process name, a window-title substring (or a regular expression after `re:`), or both. They're tried from the top and the first match wins. Zoe starts with rules for common developer tools, games and chat apps, and treats a browser as Work only on GitHub, Stack Overflow or docs pages, and as a Distraction on Reddit or YouTube. Anything else stays Unclassified instead of counting against you. Focus time, goal alignment, nudges and memories all use these categories, and editing a rule relabels the last 30 days.

## Claude

Zoe writes its coaching text with Claude (`claude-opus-5-5` by default; change it with `Claude:Model` in `src/Zoe.UI/appsettings.json`). Paste an Anthropic API key under **Settings → Claude** and use **Test connection** to check it. The key is kept in Windows Credential Manager as `Zoe/anthropic-api-key`, never in the database. For development on any OS, the `ANTHROPIC_API_KEY` environment variable overrides the saved key.

With no key, no network, an API error or a refusal, Zoe falls back to fixed offline text and keeps working. Every request is redacted first, and **Settings → Sent to Claude** shows exactly what was sent, which model answered, and whether the offline text was used instead.

## Implemented Phases

| Phase | Status | Components |
|-------|--------|------------|
| 1. Foundation | Done | Event bus, SQLite store, domain model, tests |
| 2. Sensors | Done | WindowMonitor, IdleMonitor, MonitoringService |
| 3. UI Shell | Done | WPF app with timeline, goals, settings (Windows) |
| 4. Context | Done | ContextService, TimelineService, StatisticsService |
| 5. Rules + Decisions | Done | RuleEngine, DecisionEngine with evidence |
| 6. AI Coaching | Done | CoachService, PromptBuilder, offline LLM fallback |
| 7. Memory | Done | MemoryService with pattern extraction (SQLite-backed) |
| 8. MVP Polish | Done | Weekly summaries, data export, notifications stub |
| 9. Personal state | Done | Goals, settings, and memories persisted in SQLite |
| 10. Coaching delivery | Done | Background coaching loop, Windows toasts, persisted cooldown |

## Event Schema

Every activity event follows a unified schema: `EventId`, `Timestamp`, `Source`, `Type`, `Payload`, `Confidence`, `SessionId`, `CorrelationId`, `Metadata`.

## Privacy

All data is stored locally in SQLite — activity events, goals, settings, and memories. Export, import and delete capabilities included, and backups are encrypted at rest. No cloud sync.

## Next Steps

See [ROADMAP.md](ROADMAP.md) for the long-range plan: seven stages that turn Zoe into a personal mentor, with Claude writing the coaching.

Next up is Stage 1, "Live with it": a fixed home for the database and logs, EF Core migrations, a tray icon and auto-start, local-day stats, and CI on Windows.

The work is tracked as [GitHub issues](https://github.com/Vanndavid/zoe/issues), one milestone per stage. Each issue lists what it depends on at the top and is self-contained. To pick one up, read [CONTRIBUTING.md](CONTRIBUTING.md) first.

## License

Private project — for personal use.
