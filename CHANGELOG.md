# Changelog

## [3.3.0] - 2026-12-08

### Added

- `ITelegramBotCommandHandler.IsFallback` (#54): the one handler that receives free text — a text message that starts
  with no `/`, matches no command and arrives while the chat holds no conversation state. An unknown `/command` is
  still answered with *"Unsupported command"*. Since 3.0.1 a handler with an empty `CommandText` no longer receives
  every message (it did in 2.0.0, which matched commands by prefix): to keep such a handler, add
  `public bool IsFallback => true;`. The dispatcher checks at startup that at most one handler is the fallback and that
  it lists `UpdateType.Message`; tests that build it with `MockBehavior.Strict` handler mocks must set up `IsFallback`.

## [3.2.0] - 2026-12-08

### Added

- `TelegramBotOptions.PollingErrorThreshold` (default 2 minutes): how long receiving updates may keep failing before
  each failure is logged as an error rather than a warning (#52).

### Fixed

- A failed `getUpdates` call is retried after a delay instead of immediately: 1 second, doubled after every failure,
  up to 1 minute, with jitter; a `429` waits for its `retry_after` (#52). During a Bot API outage the bot used to send
  dozens of requests per second and log each failure as an error.
- Polling failures are logged as `Telegram polling failed (attempt …, failing for …), retrying in …` (instead of
  `Error while receiving Telegram messages`): `Warning` for a short outage, `Error` after `PollingErrorThreshold` and at
  once for `401`, `404` and `409`; the first successful poll after failures logs `Information` with the outage's
  duration (#52). Update log queries and alerts that match the old message.
- At shutdown the updates of the last poll are confirmed to Telegram with one more `getUpdates`. Telegram confirms an
  update only by the next poll, so that batch used to be delivered again after a restart; with
  `QueuePersistenceFilePath` it was also restored from the file, and its commands ran twice. `StopAsync` now stops
  polling before it completes the update queue, and an update that can no longer be queued is left to Telegram
  instead of being logged as a handler error.

## [3.1.0] - 2026-10-23

### Added

- Inline keyboard buttons (callback queries) reach command handlers (#28):
  - `ITelegramBotCommandHandler.CallbackDataPrefix` — a handler gets presses of buttons whose callback data is
    `prefix` or `prefix:payload`; it must list `UpdateType.CallbackQuery` in `SupportedUpdateTypes`. Without a matching
    prefix a press goes to the handler holding the chat's conversation state, if it supports callback queries.
    Prefixes are validated when the dispatcher is created (non-empty, no `:`, unique).
  - Every press is answered after the handler returns, also when it throws: `TelegramBotCommandProcessingResult.CallbackAnswer`
    (`TelegramBotCallbackAnswer`: text, alert) sets the answer; a handler that answered itself is tolerated.
  - `CallbackData.Create` / `TryParse` build and parse callback data and reject data over Telegram's 64-byte limit.
  - `TelegramBotExtensions.GetCallbackData()` / `GetCallbackPayload()`.
- `ITelegramBotCommandHandler.CommandText` is nullable: null (or empty) marks a handler that is not a typed command
  (e.g. buttons only): it never matches a message and is not listed by `/help`. Existing implementations returning
  `string` compile unchanged; code reading `CommandText` gets a nullable warning.

### Changed

- A button press in a chat that is not authorized is answered *"Not authorized."* instead of starting the password flow
  (*"Hi! Your chat ID is …"*), and a press nobody handles is answered *"This button is no longer supported."* instead of
  posting *"Unsupported command"* to the chat.
- A button press routed to a handler other than the one holding the chat's conversation state no longer clears that state.
- The dispatcher reads `CallbackDataPrefix` of every handler at startup: tests that build it with `MockBehavior.Strict`
  handler mocks must set up `CallbackDataPrefix` (returning `null`); loose mocks and real handlers need no change.

## [3.0.1] - 2026-10-03

### Fixed

- A command matched any message that merely started with its `CommandText`: `/pinger` went to the `/ping` handler.
  The command text must now be followed by the end of the message, whitespace or `@` (`/ping now`, `/ping@MyBot`).
  When several commands match, the one with the longest `CommandText` wins instead of the first registered one, and
  matching is ordinal instead of culture-sensitive.

## [3.0.0] - 2026-09-29

### Removed

- **Breaking:** dropped the `net8.0` target framework. Supported targets are now `net9.0` and `net10.0`: move the consuming project to `net9.0` or later, or stay on 2.x while it targets `net8.0`.

## [2.0.0] - 2026-09-28

### Changed

- **Breaking:** package renamed from `Markeli.TelegramBot` to `Curiosus.TelegramBot` and now published by the [curiosus-dev](https://www.nuget.org/profiles/curiosus-dev) organization. Namespaces, assemblies and types were renamed accordingly (`Markeli.TelegramBot` → `Curiosus.TelegramBot`): replace the namespace in your code to migrate.
- Build, CI and release setup is shared with the other Curiosus libraries and synced from [curiosus-dev/dotnet-tools](https://github.com/curiosus-dev/dotnet-tools): `build/curiosus.cake`, `build/Curiosus.props`, `.editorconfig`, `nuget.config`, `build.yml` and `release-packages.yml`.
- Publishing moved from the `v*` tag workflow (`release.yml`, long-lived `NUGET_API_KEY` secret) to `release-packages.yml`: every push to `main` publishes a new `<Version>` via NuGet Trusted Publishing (OIDC) and creates the `v<Version>` tag and GitHub release automatically.
- `ci.yml` replaced by the shared `build.yml` (all target frameworks in one run) and `coverage.yml`; the Cake `Coverage-Report` target is now `CoverageReport` and always collects coverage.
- Indentation switched from tabs to 4 spaces, as in the other Curiosus libraries.

### Removed

- Explicit `Microsoft.SourceLink.GitHub` package reference: Source Link is part of the .NET 8+ SDK. This also removes the `NU1902` warning for the transitive `Microsoft.Build.Tasks.Git` 10.0.301.

## [1.0.0] - 2026-08-11

### Removed

- **Breaking:** dropped `net6.0` and `net7.0` target frameworks (both out of support). Supported targets are now `net8.0`, `net9.0` and `net10.0`.

### Added

- Repository-level `NuGet.config` restricting package restore to nuget.org: inherited sources are cleared, `disabledPackageSources` is reset, and every package pattern is mapped to nuget.org via `packageSourceMapping`.
- Rich message support (Bot API 10.1):
  - `TelegramBotExtensions.GetMessageText()` — reads the message text with a fallback that flattens `Message.RichMessage` to plain text (blocks joined with newlines, inline formatting dropped). Used for command resolution and password verification, so rich messages now route to handlers instead of being answered with *"Unsupported command"* — previously such a message also abandoned an in-progress multi-step state.
  - `TelegramBotExtensions.GetRichBlocks()` — exposes the structured `RichBlock[]` of a rich message.
  - `TelegramBotMessageTypes.TextOrRich` — shared `SupportedMessageTypes` set covering `MessageType.Text` and `MessageType.RichMessage`. Adopted by `HelpCommandHandler`.
- `AddTelegramBotInfrastructure` now rejects a malformed `ApiToken` at registration time instead of failing when `ITelegramBotClient` is first resolved.

### Changed

- Updated `Telegram.Bot` 19.0.0 → 22.10.2.1. Renamed API usages: `SendTextMessageAsync` → `SendMessage`, `DeleteMessageAsync` → `DeleteMessage`; `ITelegramBotClient.MakeRequestAsync` → `SendRequest`.
- Updated package versions: `Moq` 4.20.72, `coverlet.msbuild` 10.0.1, `Microsoft.NET.Test.Sdk` 18.8.1 (single version, per-framework condition removed), `Microsoft.SourceLink.GitHub` 10.0.301, `Microsoft.Extensions.*` 9.0.18 / 10.0.10.
- Updated build tools: `Cake.Tool` 6.2.0, `dotnet-reportgenerator-globaltool` 5.5.11.
- CI matrix and release workflow SDK list reduced to 8.0.x / 9.0.x / 10.0.x.

### Fixed

- `NullReferenceException` in `TelegramUpdateProcessor` when an unauthenticated chat sent an update without a `Message` (e.g. a callback query). The exception was swallowed by the surrounding handler, so the chat silently received no reply and could never authenticate.

## [0.3.0] - 2026-03-22

### Added

- HTTP proxy support via `TelegramBotOptions.HttpProxy` (`HttpProxyOptions`) — when set, the bot client routes all Telegram API traffic through the specified proxy. Supports optional username/password authentication.

## [0.2.0] - 2026-02-23

### Added

- Multi-target framework support: `net6.0`, `net7.0`, `net8.0`, `net9.0`, `net10.0`.
- Built-in `/help` command handler that lists all registered commands, auto-registered via `addDefaultHelpCommand` parameter in `AddTelegramBotInfrastructure`.
- CI/CD workflows: `ci.yml` with matrix testing across all target frameworks and separate coverage job; `release.yml` with multi-framework SDK setup and automated GitHub release creation.
- Cake build targets: `Coverage-Report` and `Pack`; `--framework` and `--coverage` arguments for granular control.
- SourceLink support, deterministic builds, and NuGet package metadata for CI.
- Comprehensive README with prerequisites, architecture overview, configuration reference, authentication flow, and usage examples.
- Unit tests for `SimpleCommandState`, `TelegramBotCommandProcessingResult`, `TelegramBotExtensions`, `TelegramBotServiceCollectionExtensions`, `TelegramBotUpdateDispatcher`, `TelegramUpdateProcessor`, `TelegramUpdateQueue`, and `HelpCommandHandler`.
- Cake build tool configuration in `dotnet-tools.json`.
- Per-framework `Microsoft.Extensions.*` dependency versioning in `Directory.Packages.props`.

### Changed

- Restructured `Core` namespace: command interfaces moved to `Core.Commands`, state types moved to `Core.Commands.States`.
- Authentication prompt now includes the chat ID so users can easily share it with the bot administrator.
- Centralized dependency management via `Directory.Build.props` / `Directory.Packages.props`; removed shared `TargetFramework` from `Directory.Build.props` in favour of per-project `TargetFrameworks`.
- `Pack` Cake target now depends on `Build` instead of `Coverage-Report`.
- Updated package versions: `xunit` 2.9.3, `xunit.runner.visualstudio` 3.1.5, `coverlet.msbuild` 8.0.0, `Microsoft.NET.Test.Sdk` 18.0.1.
- Enabled `CS1591` warning (removed `NoWarn` suppression) to enforce XML documentation.

### Removed

- Legacy `build.sh` script (replaced by Cake).

## [0.1.0] - 2026-02-22

### Added

- `ITelegramBotCommandHandler` interface for implementing bot commands.
- `ITelegramBotCommandState` / `TelegramBotCommandStateBase` for multi-step conversational state.
- `TelegramBotCommandStateCache` — in-memory state cache with 1-hour expiration.
- `TelegramBotUpdateDispatcher` — hosted service for parallel update dispatching with lock support.
- `TelegramUpdateProcessor` — update processing with authentication and message type validation.
- `TelegramUpdateQueue` — thread-safe update queue with optional disk persistence.
- `TelegramBotOptions` — configuration with token, password, allowed chats, parallelism, and persistence path.
- `AddTelegramBotInfrastructure` / `AddTelegramBotCommandHandler<T>` DI extensions.
- `SimpleCommandState` for stateless command results.
- Cake build script (`build.cake`) with Clean, Build, Test, Pack, and Push targets.
- xUnit test project with Moq.
