# Contributing to Zoe

This guide is for anyone, human or agent, picking up a Zoe issue. Read it once before your first issue. Each issue contains its own context; this file holds what they all share.

## What Zoe is

Zoe is a Windows desktop mentor and accountability buddy for one person. It watches activity on the PC (foreground window, idle time), compares it with the goals and commitments the user set, and checks in at agreed times. It also writes reflections and nudges, using Claude for the wording. Everything is stored locally in SQLite. The plan is in [ROADMAP.md](ROADMAP.md); the work is tracked as [GitHub issues](https://github.com/Vanndavid/zoe/issues), with one milestone per stage.

**Ground rule:** deterministic code decides *when* Zoe speaks; Claude only decides *what* it says.

## Picking up an issue

1. **Check the dependency box at the top of the issue.** If any issue it lists is still open, pick something else. GitHub also shows these as "blocked by" links.
2. **Claim it before you write any code**, and pick something else if someone already has (see [Claiming an issue](#claiming-an-issue)).
3. **Read the whole issue.** "Contract" sections are binding: later issues (listed under "Used by") are written against those names and shapes. If you have to change a contract, update the issues that use it in the same change.
4. **Stay in scope.** "Out of scope" lists work that belongs to another issue. If you find something else that needs doing, open an issue or comment rather than widening this one.
5. **Check the "Needs Windows" row.** Issues marked *No* can be built and tested entirely on Linux or macOS. For issues marked *Yes*, build the logic and its tests anywhere, then compile and check the Windows-only part on Windows (or through CI) and list in your PR which manual checks still need a Windows run.

### Claiming an issue

Several agents often work on Zoe at once, so every issue someone is working on carries a claim: the `in-progress` label, an assignee, and a claim comment saying who has it. `scripts/issue-claim.sh` does all three (it needs `gh` signed in):

```bash
export ZOE_AGENT_NAME="claude-code 7aec2ce7"   # unique per agent: tool plus session id, or your name
scripts/issue-claim.sh list            # what's claimed right now
scripts/issue-claim.sh claim 13        # claim #13; exits non-zero if someone else has it
scripts/issue-claim.sh claim 13        # run it again every few hours to renew
scripts/issue-claim.sh release 13      # if you stop without finishing
```

- **Claim before you start.** If `claim` fails, the issue is taken: pick another one, and don't use `--force` because a claim looks quiet.
- **Claims go stale after 4 hours without a renewal.** After that anyone can claim the issue, and the new claim comment names the claim it replaced. If you're still working after a few hours, re-run `claim` to renew.
- **When two agents claim at once,** the earlier claim comment wins and the script withdraws the later one.
- **When you finish,** the `Closes #N` commit or PR closes the issue, and nothing else needs doing. **When you stop without finishing** (out of budget, blocked, handing over), run `release` and add a comment saying what's done and what isn't.
- **An orchestrator that hands issues to sub-agents** claims each issue before handing it over, under the sub-agent's name, so the claim names whoever is actually doing the work.
- Without the script: `gh issue edit N --add-label in-progress --add-assignee @me` and a comment that starts with `<!-- zoe-claim -->` and says ``Claimed by `<name>` ``.

## Setup

- **.NET 8 SDK** (8.0.x). Executables have `RollForward=Major`, but the test project doesn't: with only a newer SDK installed, run tests with `DOTNET_ROLL_FORWARD=Major`.
- On any OS, from the repo root:
  ```bash
  dotnet restore
  dotnet build
  dotnet test
  ```
  `Zoe.sln` deliberately leaves out `src/Zoe.UI` because WPF only builds on Windows. On Windows, build it separately: `dotnet build src/Zoe.UI/Zoe.UI.csproj`.
- Run the WPF app (Windows): `dotnet run --project src/Zoe.UI/Zoe.UI.csproj`.
- Run the console harness (any OS): `dotnet run --project src/Zoe.Host/Zoe.Host.csproj`. It publishes sample events, so it must never point at the real database.

## Project layout

Dependencies point inwards: `Domain ← Application ← Infrastructure / AI / Windows ← UI / Host`.

| Project | Holds | Rules |
|---|---|---|
| `Zoe.Domain` | Entities, enums, value objects | No dependencies. Entities are `sealed class` with `init` properties and `Guid Id = Guid.NewGuid()`. |
| `Zoe.Application` | Service interfaces (`Interfaces/`) and logic (`Services/`): context, rules, decisions, statistics, memory, delivery | No EF Core, no Windows APIs, no UI. Repository *interfaces* live here. |
| `Zoe.Infrastructure` | EF Core + SQLite (`Persistence/`), event bus, hosted loops (`Services/`), DI (`DependencyInjection/ServiceCollectionExtensions.cs`) | Repositories implement Application interfaces. |
| `Zoe.AI` | `ILlmClient`, prompts (`Prompts/PromptBuilder.cs`), `CoachService`, `ChatAgent`, `OutboundRedactor` | The only project that talks to Claude. |
| `Zoe.Replay` | Offline replay and eval engine (`ReplayEngine`, `ReplayCli`, `ReplayComparer`) | Replays recorded exports through classifier, rules, and prompts; invoked by `Zoe.Host replay`. |
| `Zoe.Windows` | Window, idle, and power monitors, `MonitoringService` | Windows APIs only here, marked `[SupportedOSPlatform("windows")]`. Targets `net8.0` so it still builds on Linux. |
| `Zoe.UI` | WPF app: `App.xaml.cs` (host + DI), `MainWindow.xaml`, `ViewModels/`, `Services/` (toasts) | Windows only. Not in `Zoe.sln`. |
| `Zoe.Host` | Console harness and `replay` CLI | Uses its own database file. |
| `tests/Zoe.Tests` | xUnit tests | References Domain, Application, Infrastructure and AI. Add a reference to `Zoe.Windows` if you need to test code there. |

The pipeline: **monitors → `IEventBus` → `EventStoreHandler` (SQLite `ActivityEvents`) → `ContextService` → `RuleEngine` → `DecisionEngine` → `CoachService` (`ILlmClient`) → `InterventionDeliveryService` → `INotificationService`**. `CoachingLoopService` runs the check every minute while monitoring is on.

## Conventions

### Time and local days
- **Never call `DateTimeOffset.UtcNow`, `DateTime.Now` or `DateTime.Today` in new or changed code.** Inject `TimeProvider` instead. If it isn't registered yet, add `services.TryAddSingleton(TimeProvider.System);` to `AddZoeInfrastructure`. In tests, use `FakeTimeProvider` from the `Microsoft.Extensions.TimeProvider.Testing` package (add it to `Zoe.Tests` if it's missing) and set its local time zone.
- Store instants as `DateTimeOffset`. `ZoeDbContext` saves them as UTC ticks; reuse its converters for new columns.
- Anything a person thinks of as "today", "this week" or "9 am" is local time. Use the shared `LocalDay` helper below; don't hand-roll day boundaries.
- Tests involving time zones use a custom zone from `TimeZoneInfo.CreateCustomTimeZone` with a DST rule, so they behave the same on Windows and Linux.

### Persistence
- Repositories take `IDbContextFactory<ZoeDbContext>`, create a context per call, read with `AsNoTracking()`, and are registered as singletons (so WPF view models can use them).
- **Every schema change is an EF Core migration.** Add one with:
  ```bash
  dotnet tool restore
  dotnet ef migrations add <PascalCaseName> --project src/Zoe.Infrastructure
  ```
  Never edit a migration that is already on `main`.
- **New setting?** Add a property with a default to `UserSettings`, map it in `ZoeDbContext`, add a migration, and add it to the Settings tab. `SettingsViewModel.SaveAsync` builds a new `UserSettings` and copies each field across; a field you don't copy there is silently reset on every save.

### Events
- Facts about what happened are `ActivityEvent`s published through `IEventBus` and stored by `EventStoreHandler`. Zoe's own actions are events too (`InterventionTriggered` is the existing example). Cooldowns and "has this already happened today?" checks read events, so they survive restarts.
- Add new `EventType` values **at the end** of the enum. They are stored as strings.
- Payload keys are camelCase strings. Ids are `Guid.ToString()`, dates are `yyyy-MM-dd`, and instants are ISO 8601 (`"O"` format).
- List every new event in the [event catalogue](#event-catalogue) in the same change.

### Background loops
Build them like `src/Zoe.Infrastructure/Services/CoachingLoopService.cs`: a `BackgroundService` that runs its loop through `Task.Run` (off the UI thread), creates a DI scope per tick, catches and logs exceptions so one failure doesn't stop the loop, and exposes a public `RunOnceAsync` that tests call directly. Use `new PeriodicTimer(interval, timeProvider)` so tests can drive it with `FakeTimeProvider`.

### Claude and privacy
- Only `Zoe.AI` calls Claude, and only through `ILlmClient`. Every request passes `OutboundRedactor`, and nothing else may send user data off the machine.
- Window titles, commitments, reflections and chat are personal. Don't log their text above `Debug`, and don't put real examples in tests, issues or commits.
- Rules decide when to interrupt (`RuleEngine`, `DecisionEngine`, schedulers). Claude only words the message. Every Claude call has an offline fallback (`RuleBasedLlmClient` or fixed text), so Zoe keeps working with no key, no network or a spent budget.

### UI (WPF)
- MVVM with `CommunityToolkit.Mvvm` (`[ObservableProperty]`, `[RelayCommand]`). View models are registered as singletons in `App.xaml.cs`, and code-behind stays empty.
- View models resolve scoped services through `IServiceScopeFactory`, never by holding a scoped service.
- Tabs live in `MainWindow.xaml`'s `TabControl`.

### Tests
- xUnit. Hand-written fakes in the test files; there is no mocking library.
- Database tests use a temporary SQLite file per test class and delete it with `TestDatabase.Delete(path)` (see `PersonalStatePersistenceTests.cs`).
- Each acceptance criterion in an issue should map to at least one test, unless it is a manual Windows check.

## Shared building blocks

Some helpers are needed by several issues that don't depend on each other. Whichever issue needs one first creates it **with exactly this API**; later issues reuse it.

### `LocalDay` — `src/Zoe.Application/Time/LocalDay.cs`
```csharp
namespace Zoe.Application.Time;

public static class LocalDay
{
    // The local date "now", in the clock's local time zone.
    public static DateOnly Today(TimeProvider clock);
    // The local date an instant falls on.
    public static DateOnly Of(DateTimeOffset instant, TimeZoneInfo zone);
    // [Start, End) of a local date, correct on 23- and 25-hour DST days.
    public static (DateTimeOffset Start, DateTimeOffset End) Range(DateOnly date, TimeZoneInfo zone);
    // A local wall-clock time on a date. A time inside a DST gap moves forward to the first valid instant.
    public static DateTimeOffset At(DateOnly date, TimeOnly time, TimeZoneInfo zone);
    // The Monday of the week containing the date.
    public static DateOnly WeekStart(DateOnly date);
}
```
It comes with `tests/Zoe.Tests/LocalDayTests.cs`, covering a DST spring-forward day, a fall-back day and a time inside a DST gap.

## Event catalogue

All listed events are implemented (`*now*`). Add any new event here in the same change.

| `EventType` | Published by | Payload keys |
|---|---|---|
| `WindowChanged` | `WindowMonitor` (*now*) | `application`, `windowTitle` |
| `IdleStarted` / `IdleEnded` | `IdleMonitor` (*now*) | `idleSince` (on `IdleStarted`) |
| `InterventionTriggered` | `InterventionDeliveryService` (*now*) | `action`, `message`, `delivered`, `interventionId`, `commitmentId` |
| `GoalUpdated` / `GoalCompleted` | `GoalService` (*now*) | `goalId` |
| `UserReflection` | `ReflectionService` (*now*), on save, edit and delete | `reflectionId`, `kind`, `localDate`, `deleted` (deletes only) |
| `CommitmentCreated` | `CommitmentService` (*now*) | `commitmentId`, `localDate`, `source` |
| `CommitmentResolved` | `CommitmentService` (*now*) | `commitmentId`, `status` |
| `PromptShown` | `IPromptService` (*now*) | `kind`, `referenceId` |
| `PromptAnswered` | `PromptDispatcher` (*now*) | `kind`, `referenceId`, `buttonId`, `hasText` |
| `CheckInFired` | `CheckInSchedulerService` (*now*) | `kind`, `localDate` |
| `MonitoringStarted` / `MonitoringStopped` | `MonitoringService` (*now*) | `sessionId` |
| `SystemSuspended` / `SystemResumed` | `PowerEventsMonitor` (*now*) | — |
| `ClassificationCorrected` | `ClassificationCorrectionService` (*now*) | `scope`, `fromCategory`, `toCategory`, `goalId`, `origin` |
| `BudgetReached` | `RedactingLlmClient` (*now*) | `month` |
| `GoalStruggleDismissed` | `GoalStruggleActionService` (*now*) | `goalId` |
| `MemoryDistilled` | `MemoryDistillationLoopService` (*now*) | `weekStart` |
| `NudgeFeedback` | `NudgeResponseHandler` (*now*) | `interventionId`, `buttonId` |
| `NudgeSnoozed` | `NudgeResponseHandler` (*now*) | `until` |

What the user wrote (commitment text, reasons, answers, reflections) never goes into an event payload. It lives in its own table.

## Prompt kinds

Interactive prompts (toasts with buttons and a text box) go through `IPromptService` from #11. Each `kind` has one `IPromptResponseHandler`.

| Kind | Owner | `referenceId` | Buttons |
|---|---|---|---|
| `debug.test` | #11 | anything | two sample buttons |
| `checkin.morning` | #13 | local date `yyyy-MM-dd` | `commit`, `skip` |
| `checkin.evening` | #14, #22 | commitment id | `kept`, `partial`, `missed`, `moved`, `wrong` |
| `checkin.evening.none` | #14 | local date | `commit`, `notnow` |
| `checkin.oneline` | #16 | local date | `send` |
| `checkin.morning.suggest` | #27 | commitment id | `use`, `keep` |
| `reflection.ready` | #28 | local date | `open`, `later` |
| `review.weekly.ready` | #29 | week start date | `open`, `later` |
| `review.period.ready` | #38 (`PeriodReviewPrompts`) | `monthly:yyyy-MM-dd` or `quarterly:yyyy-MM-dd` | `open`, `later` |
| `nudge` | #35 | intervention id | `back`, `thisiswork`, `moveit`, `snooze` |

Answers can arrive late or twice, so every handler checks current state first and ignores stale answers.

## Definition of done

- [ ] Every acceptance criterion in the issue is met, and each has a test or a recorded manual check.
- [ ] `dotnet build` and `dotnet test` pass. For issues that need Windows, `src/Zoe.UI` also builds, either on Windows or in CI.
- [ ] Contracts match the issue. Anything you changed is updated in the issues that use it.
- [ ] New events and prompt kinds are listed in this file.
- [ ] README is updated if setup or user-visible behaviour changed.
- [ ] Commit messages follow the house style: a short imperative subject in sentence case with no prefix (e.g. "Add check-in scheduler"), and a body that says why. Reference the issue with `Closes #N`.
- [ ] The repository owner pushes straight to `main`. Everyone else opens a pull request whose description says `Closes #N` and lists any manual Windows checks still to do.
