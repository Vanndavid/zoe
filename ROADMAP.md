# Zoe Roadmap

Long-range plan, written October 2026 at commit `1639927` and updated in November 2026 with an accountability review that added Stage 1b. A visual version is published as a private claude.ai artifact: https://claude.ai/artifact/3EstbNiniqmXEJQ3iEKyLf

> **Status (December 2026):** All 39 roadmap issues (#4–#42) across Stages 1–7 are implemented and closed on `main`. The **"Done when"** criteria below remain the real-world daily-usage milestones to validate on Windows.

**Tracking:** every piece of work below was tracked as a [GitHub issue](https://github.com/Vanndavid/zoe/issues) (#4–#42), grouped into one milestone per stage. Before contributing new work, read [CONTRIBUTING.md](CONTRIBUTING.md).

**North star:** each day, week and quarter, Zoe answers *"Am I spending my life on what I said matters?"* with evidence, and helps close the gap.

## Decisions

- **Who it's for:** one person on their own Windows PC. No installer, onboarding, multi-user or cross-platform work.
- **Core job:** mentor first. Daily and weekly reflection, goal planning and conversation lead; real-time nudges come second.
- **AI:** Claude through the cloud API (official `Anthropic` NuGet package), behind a privacy boundary around everything that leaves the machine.

## Starting baseline (October 2026)

**Works:** sensors → event bus → SQLite → context → rules → decision → delivery → toast, with tests. The decide/deliver split (`InterventionDeliveryService`), the hosted loop (`CoachingLoopService`) and persisted cooldowns are solid foundations.

**Faked or missing:**
- "Goal alignment" ignores goals. It comes from hard-coded app lists, copied with small differences into `ContextService`, `RuleEngine`, `MemoryService` and `StatisticsService`.
- `RuleBasedLlmClient` returns one of three canned strings.
- Memory is three heuristics in `MemoryService`. `Memory.ReferenceCount` and `LastReferencedAt` are never used.
- `StatisticsService` uses the UTC day and assumes 8 hours minus idle as active time.
- There is no way to answer Zoe, reflect or chat, and nothing models a promise or its outcome. `EventType.UserReflection` and `FocusSession` are unused.
- Goals can be listed in the UI but not created.
- The database path is relative to the launch folder, logs go only to the console (a WinExe has none), the schema uses `EnsureCreated` plus hand-written SQL, and there is no tray icon, working auto-start or CI.

## Target architecture

1. **Activity spans.** Compact `WindowChanged` and `Idle*` events into spans (start, end, app, title, category, goal). Stats, context, memory and Claude's tools all read spans, replacing three separate duration calculations.
2. **One `IActivityClassifier`.** App and title rules (browser title → site) stored in SQLite, editable, linked to goals, and learning from corrections. Replaces the four hard-coded lists.
3. **Mentor layer in `Zoe.AI`.** A `ClaudeLlmClient` behind the existing `ILlmClient` for nudges, daily reflection, weekly review, a chat agent with tools, and a memory distiller. `RuleBasedLlmClient` stays as the offline fallback.
4. **Privacy boundary.** One `OutboundRedactor` in front of every request: exclusion lists for apps and title patterns, email and number scrubbing, an in-app log of what was sent, and the API key in Windows Credential Manager.

**Ground rule:** deterministic rules decide *when* Zoe interrupts. Claude only decides *what to say*.

## Accountability rules

These come from asking what a real accountability buddy does that Zoe didn't:

- **Every promise ends with an outcome:** kept, partly, missed, moved or no answer. That is what makes it accountability rather than journaling.
- **Zoe follows up on its own.** The user never has to remember to open it.
- **Moving a promise is fine; silence is a signal.** Renegotiating before a deadline isn't a miss. When the user goes quiet, Zoe asks again once, then lowers the ask ("just one line?") instead of giving up.
- **The streak rewards honesty.** An honest "no" keeps it alive, and one silent day is forgiven ("never miss twice").
- **Zoe checks against what it saw** for work on the PC, and asks about the rest (gym, sleep, people).
- **Repeated misses question the goal, not willpower.**

## Stages

Each stage leaves Zoe usable every day. Sizes are upper estimates for part-time work.

### Stage 1: Live with it (≈2–3 weeks)
- Database, logs and backups in `%LOCALAPPDATA%\Zoe`, with a Serilog file sink (#4).
- EF Core migrations, starting from a baseline of the current schema (#5).
- Tray icon, single instance and start minimized (#6), and auto-start wired to `AutoStartWithWindows` (#7).
- Local-day stats in `StatisticsService`, with real active time (#8).
- GitHub Actions CI on Windows and Linux (#9).

**Done when:** Zoe runs all day for two weeks across restarts without opening a terminal.

### Stage 1b: Daily check-in (≈2–3 weeks) — added November 2026
A two-way loop with no AI, to test the riskiest assumption early: will the user actually answer Zoe every day?
- A `Commitment` with an outcome: kept, partly, missed, moved (renegotiated) or no answer (#10). A `Reflection` store for what the user writes (#42).
- Interactive toasts: buttons and a text box, routed back to Zoe even when it wasn't running (#11).
- A check-in scheduler that catches up after sleep and never repeats (#12).
- Morning: "What's the one thing today?" (#13). Evening: "Did you do it?" Yes / Partly / No / Move it (#14).
- Silence handling: ask again once, follow up next morning, lower the ask after two silent days, and never mark a miss without asking (#16).
- A streak that rewards honest answers and forgives one silent day, a kept rate, and a Check-ins tab (#15).

**Done when:** both check-ins are answered on most workdays for two weeks.

### Stage 2: A truthful picture of the day (≈3–4 weeks)
- Spans projection, rebuildable from raw events, with sleep and monitoring stops recorded (#17).
- `IActivityClassifier` with editable rules; the four hard-coded lists removed (#18).
- Goal create, edit and delete, and a richer `Goal`: why it matters, life area, horizon, weekly-hours target (#19).
- A Today view: the day as spans, with hours per goal against target (#20).
- Correcting Zoe's reading of a span, just once or always (#21).
- Goal-linked commitments checked against what Zoe saw ("1h 50m on X, target 2h") before asking (#22).

**Done when:** Zoe's version of the day matches memory of it, and "hours on goal X this week" is trustworthy.

### Stage 3: Zoe gets a voice (≈2–3 weeks)
- `OutboundRedactor`, privacy rules and the "sent to Claude" log, in front of every request (#23).
- `ClaudeLlmClient` on the `Anthropic` NuGet package, model `claude-opus-5-5`, effort set per job, prompt caching on the stable prefix, the key in Windows Credential Manager (#24).
- A usage ledger from `response.Usage` with a monthly cap (#25).
- Prompts rewritten around spans, goals and commitments, with a tone setting: gentle, straight or blunt (#26).

**Done when:** the daily reflection reads like it came from someone who watched the day, and the sent log never shows excluded data.

### Stage 4: Mentor rituals (≈4–6 weeks) — the heart of it
- Morning check-in written by Claude: yesterday in three lines, pushback on vague or overloaded plans, an if-then plan, and up to three commitments (#27).
- Evening reflection: Claude drafts from the data and the outcomes, asks one or two questions, saves the answers, and proposes tomorrow's commitments for confirmation (#28).
- Sunday review: goals against time, commitments kept, patterns, wins, and exactly one change for next week (#29).
- When a goal keeps slipping, the review asks whether the goal is wrong: keep, shrink, change horizon or archive (#30).
- A Journal view (#31).

**Done when:** the evening reflection happens on most workdays for a month without forcing it.

### Stage 5: Conversation and long-term memory (≈4–6 weeks)
- Chat tab: Claude with `BetaToolRunner` and read-only tools over goals, time, spans, commitments, reflections and the journal, plus proposals that apply only after confirmation (#32).
- Memory v2: Claude distills structured memories weekly. Each has a statement, evidence and a confidence; all are viewable, editable and deletable, and they decay over time (#33).

**Done when:** "Why do my Tuesdays fall apart?" gets an answer that cites the data and the journal.

### Stage 6: Nudges that serve the mentor (≈2–3 weeks)
- Nudges fire only when drifting from today's commitment, quoting it in the user's words (#34).
- Toast buttons: *Back to it*, *This is work* (reclassifies), *Move it*, *Snooze 1h*, each recorded as feedback (#35).
- Effectiveness metric: return to goal-aligned work within 10 minutes, reported weekly. Low rates make Zoe nudge less, not louder (#36).
- Work hours, cooldown, hourly limit and quiet hours editable in Settings (#37).

**Done when:** nudges are fewer, the return-to-goal rate beats the week-1 baseline, and "This is work" presses keep falling.

### Stage 7: Long horizon (months 6–12, ongoing)
- Monthly and quarterly life reviews: goal progress, life-area balance, trends (#38).
- Calendar context from an `.ics` feed, so meetings explain gaps and count against capacity (#39). A URL-level browser extension only if title-based classification proves too coarse.
- Data lifecycle: compact old raw events into spans, full export and import, encrypted backups (#40).
- A replay and eval harness in `Zoe.Host` that runs a recorded week through the classifier, rules and prompts (#41).

## Why this order

- **A check-in loop first:** the riskiest question is whether the user will answer Zoe every day. Stage 1b tests that with no AI, before weeks go into data and prompts.
- **Truthful data before Claude:** a model on top of wrong numbers writes confident nonsense.
- **Rituals before chat:** rituals produce the journal that chat and memory depend on.
- **Nudges last:** they improve once there are daily commitments to refer to.

## Running cost

Rough estimates at Opus 5.5 rates ($4 per million input tokens, $20 per million output), to be replaced by the Stage 3 ledger:

| Job | Per use |
|---|---|
| Nudge | ≈ $0.01 |
| Daily reflection | ≈ $0.05 |
| Weekly review | ≈ $0.20 |
| Chat conversation | ≈ $0.10–0.30 |
| **Monthly total** | **≈ $5–15** |

## Existing code to build on

- `src/Zoe.Infrastructure/Services/CoachingLoopService.cs`: hosted-loop pattern for the ritual scheduler.
- `src/Zoe.Application/Services/InterventionDeliveryService.cs`: decide/deliver split for rituals and nudges.
- `src/Zoe.AI/Interfaces/ILlmClient.cs`: the seam where Claude plugs in.
- `tests/Zoe.Tests/TestDatabase.cs`: SQLite test fixture.
- `src/Zoe.Infrastructure/Services/DataExportService.cs`: extend to export new tables.
