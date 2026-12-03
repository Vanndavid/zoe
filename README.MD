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
  Zoe.Infrastructure/   SQLite, EF Core migrations, event bus, hosted loops, DI
  Zoe.Windows/          WindowMonitor, IdleMonitor, PowerEventsMonitor (Windows)
  Zoe.AI/               Claude client, redactor, prompt builder, coach, chat agent
  Zoe.Replay/           Offline replay and evaluation engine for recorded exports
  Zoe.UI/               WPF desktop app (Windows only — build on Windows)
  Zoe.Host/             Console harness and `replay` CLI
tests/
  Zoe.Tests/            xUnit unit and integration tests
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

## Run the Console Harness & Replay CLI

Publishes sample events and runs context, memory, coaching, and export pipelines. It uses its own `zoe-host.db` so sample data never touches the WPF app's database:

```bash
dotnet run --project src/Zoe.Host/Zoe.Host.csproj
```

To replay a recorded export through the classifier, rules, and prompts (optionally comparing against a previous run or calling Claude):

```bash
dotnet run --project src/Zoe.Host -- replay \
  --events <export.json> --from <YYYY-MM-DD> --to <YYYY-MM-DD> --out <dir> \
  [--compare <dir>] [--call-claude] [--tz <timezone-id>] [--password <password>]
```

## Run the WPF App (Windows only)

```bash
dotnet run --project src/Zoe.UI/Zoe.UI.csproj
```

Pass `--minimized` (e.g. `Zoe.exe --minimized`) to start directly in the system tray without opening the window. Closing the window hides Zoe to the tray so monitoring and toasts keep running; use the tray menu to open the window, pause or resume monitoring, or quit. Only one instance runs per user session — launching a second copy brings the existing window to the front.

The WPF app includes eight tabs: **Today** (activity spans, `.ics` calendar meetings, commitments, and weekly goal progress), **Check-ins** (streak, kept rate, and commitment history), **Journal** (searchable commitments and reflections), **Chat** (Claude conversation with read-only data tools and confirmation cards for proposed changes), **Timeline**, **Goals** (with why, life area, horizon, and weekly-hour targets), **Memories** (weekly distilled, evidence-backed memories), and **Settings**.

Data, logs, and backups live under `%LOCALAPPDATA%\Zoe` (overrideable with `ZOE_DATA_DIR`):
- `zoe.db` — SQLite database (any legacy `zoe.db` in the working or app folder is copied across on first run and renamed to `zoe.db.moved`)
- `logs/zoe-yyyyMMdd.log` — daily rotating logs (14 days retained)
- `backups/zoe-yyyyMMdd-HHmm.db.dpapi` — daily online SQLite backups, encrypted with Windows DPAPI so only your Windows account can read them (7 newest retained). Restore one from **Settings → Data**.

Raw window and idle events older than 180 days (change it with **Keep raw activity** in Settings; 0 keeps them forever) are folded into the daily activity spans and deleted, so the database stays small while stats for those days stay the same. **Settings → Data** also exports everything to one file, optionally encrypted with a password (AES-GCM), and imports such a file into a fresh install.

While monitoring is running, Zoe checks every minute whether to nudge and shows a Windows toast only when you drift away from today's open commitment. It stays quiet while you are idle, outside work hours (default 09:00–17:00), during quiet hours or deep work, and within the configured cooldown and hourly cap (all editable under **Settings**). Nudge toasts offer one-click actions (**Back to it**, **This is work**, **Move it**, **Snooze 1h**), and Zoe tracks return-to-goal effectiveness weekly, easing off when nudges stop helping. The check interval is `Coaching:EvaluationIntervalSeconds` in `src/Zoe.UI/appsettings.json`.

## Daily check-in and mentor rituals

- **Morning check-in:** On each check-in day (weekdays by default; change the days and times under **Settings → Daily Check-ins**), Zoe summarizes the previous check-in day, checks capacity against any configured `.ics` calendar feed, and asks for today's commitments (up to three, with optional if-then plans).
- **Evening check-in & reflection:** Zoe checks goal-linked commitments against observed activity, asks for outcomes (**Yes**, **Partly**, **No**, or **Move it**), drafts an evening reflection with one or two follow-up questions, saves your answers to the Journal, and proposes tomorrow's commitments.
- **Silence handling & streaks:** Unanswered check-ins follow up once, step down to a one-line prompt after quiet days, and never silently mark a miss. The streak rewards honest answers and forgives one silent day.
- **Weekly, monthly, and quarterly reviews:** Sunday reviews summarize goal hours, kept rate, patterns, nudge effectiveness, struggling goals (with Keep / Shrink / Change horizon / Archive actions), and one change for next week. Monthly and quarterly reviews track longer-horizon trends and life-area balance.

## Activity rules

One classifier decides what each activity is (Work, Learning, Admin, Communication, Leisure, Distraction or Unclassified) and, optionally, which goal it serves. It reads the rules under **Settings → Activity rules**: each matches an app's process name, a window-title substring (or a regular expression after `re:`), or both. They're tried from the top and the first match wins. Zoe starts with rules for common developer tools, games and chat apps, and treats a browser as Work only on GitHub, Stack Overflow or docs pages, and as a Distraction on Reddit or YouTube. Anything else stays Unclassified instead of counting against you. Focus time, goal alignment, nudges and memories all use these categories, and editing a rule relabels the last 30 days.

## Claude

Zoe writes its coaching text with Claude (`claude-opus-5-5` by default; change it with `Claude:Model` in `src/Zoe.UI/appsettings.json`). Paste an Anthropic API key under **Settings → Claude** and use **Test connection** to check it. The key is kept in Windows Credential Manager as `Zoe/anthropic-api-key`, never in the database. For development on any OS, the `ANTHROPIC_API_KEY` environment variable overrides the saved key.

With no key, no network, an API error, a refusal, or a reached monthly budget cap, Zoe falls back to fixed offline text and keeps working. Every request is redacted first, and **Settings → Sent to Claude** shows exactly what was sent, which model answered, token usage/cost, and whether the offline text was used instead.

## Implemented Stages

All seven roadmap stages (#4–#42 in [ROADMAP.md](ROADMAP.md)) are implemented:

| Stage | Status | Highlights |
|-------|--------|------------|
| 1. Live with it | Implemented | `%LOCALAPPDATA%\Zoe` data/logs/backups, EF Core migrations, tray icon & single instance, Windows auto-start, local-day stats, Windows + Linux CI |
| 1b. Daily check-in | Implemented | Commitments & reflections, interactive toasts, check-in scheduler, morning/evening check-ins, silence escalation, streak & Check-ins tab |
| 2. Truthful picture of the day | Implemented | Activity spans, editable `IActivityClassifier`, rich Goals with weekly targets, Today view, span corrections, activity-checked commitments |
| 3. Zoe gets a voice | Implemented | `OutboundRedactor` & sent log, `ClaudeLlmClient` with Credential Manager & prompt caching, monthly usage/budget ledger, tone-aware prompts |
| 4. Mentor rituals | Implemented | Claude morning check-in & capacity check, evening reflection window, Sunday weekly review, struggling-goal detector & actions, Journal view |
| 5. Conversation & memory | Implemented | Chat tab with `BetaToolRunner` read/proposal tools, weekly distilled evidence-backed memories (Memory v2) |
| 6. Nudges that serve the mentor | Implemented | Commitment-tied nudges, toast feedback buttons, return-to-goal effectiveness & adaptive thresholds, editable schedule/cooldown/quiet hours |
| 7. Long horizon | Implemented | Monthly & quarterly life reviews, `.ics` calendar context, compaction/export/import/encrypted backups, `Zoe.Host replay` eval harness |

## Event Schema

Every activity event follows a unified schema: `EventId`, `Timestamp`, `Source`, `Type`, `Payload`, `Confidence`, `SessionId`, `CorrelationId`, `Metadata`. See [CONTRIBUTING.md](CONTRIBUTING.md#event-catalogue) for the full catalogue.

## Privacy

All data is stored locally in SQLite — activity events, spans, commitments, reflections, chat conversations, goals, settings, and memories. Export, import, and delete capabilities are included, and backups are encrypted at rest. No cloud sync; only redacted prompts sent to Claude leave the machine.

## Next Steps

All planned roadmap issues (#4–#42) are closed. The current focus is running Zoe daily on Windows to validate the real-world stage milestones in [ROADMAP.md](ROADMAP.md) and triaging bugs, prompt refinements, or polish surfaced by daily use.

For architecture conventions and contributor workflow, read [CONTRIBUTING.md](CONTRIBUTING.md).

## License

Private project — for personal use.
