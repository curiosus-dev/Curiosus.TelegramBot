# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

@.claude/curiosus.md

## Release

Single-package repository: the version and the release notes come from the root `CHANGELOG.md`, releases are tagged `v<version>`.

## Build notes

`DotNetClean` (the Cake `Clean` target) does not remove stale per-framework output. After changing a
package version in `Directory.Packages.props`, wipe `bin`/`obj` before trusting a test run — leftover
assets from the previous version can make the same tests execute twice:

```bash
find src tests -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
```

## Architecture

NuGet library for building Telegram bots on .NET. Single solution, single library project + test project. Targets `net9.0` and `net10.0`.

**Update processing pipeline:**

```
Telegram API (getUpdates long polling)
  → TelegramUpdatePoller (own loop, not StartReceiving: backoff on failures, recovery log)
  → TelegramBotUpdateDispatcher (IHostedService, concurrency via SemaphoreSlim)
    → TelegramUpdateQueue (thread-safe BlockingCollection, optional disk persistence)
      → TelegramUpdateProcessor (auth gate → message type guard → state lookup → command dispatch)
        → ITelegramBotCommandHandler.ProcessCommandAsync()
```

**Key abstractions:**
- `ITelegramBotCommandHandler` — command contract: `CommandName`, `CommandText`, `SupportedUpdateTypes`, `SupportedMessageTypes`, `ProcessCommandAsync()`, optional `TryGetLockKey()` for exclusive per-key execution.
- `ITelegramBotCommandState` / `TelegramBotCommandStateBase` — multi-step conversational state stored in `TelegramBotCommandStateCache` (IMemoryCache, 1-hour expiry).
- `TelegramBotCommandProcessingResult` — record returned by handlers; `WithoutState()` or `WithSimpleState()`.
- `TelegramBotOptions` — configuration record with self-validation (`ApiToken`, `Password`, `AllowedChatIds`, `MaxDegreeOfParallelism`, `QueuePersistenceFilePath`, `PollingErrorThreshold`). Token *format* is not validated here — `AddTelegramBotInfrastructure` builds `TelegramBotClientOptions` eagerly so a malformed token throws at registration time without duplicating Telegram.Bot's undocumented format rule.
- `TelegramUpdatePoller` (internal) — polls `getUpdates` itself: Telegram.Bot's `StartReceiving`/`ReceiveAsync` retry a
  failed call immediately (no delay) and call no handler on a successful empty poll, so they can't back off or report
  recovery. Delays go through `TimeProvider`; tests drive them with `FakeTimeProvider`; the
  timer of a retry delay is created before the failure is logged, so a test may advance the clock once it sees the log.
  When polling stops, the offset of the last batch is confirmed with one more `getUpdates` (`timeout=0`, `limit=1`):
  otherwise Telegram delivers that batch again after a restart, on top of the copy persisted with the queue.
- `ITelegramBotCommandHandler.IsFallback` — the one handler for free text (no `/`, no command, no state); an empty
  `CommandText` alone matches nothing since 3.0.1 (spec `docs/specs/2026-12-08-fallback-handler.md`).
- `TelegramBotMessageTypes.TextOrRich` — shared `SupportedMessageTypes` set covering `MessageType.Text` and `MessageType.RichMessage`.
- Callback queries (inline buttons): routed by `ITelegramBotCommandHandler.CallbackDataPrefix`, then to the chat's state
  holder; `TelegramUpdateProcessor` answers every press (`TelegramBotCommandProcessingResult.CallbackAnswer`) and never
  posts to the chat for presses (no password prompt, no "Unsupported command"). `CallbackData` keeps data within 64 bytes.
- `TelegramBotExtensions.GetMessageText()` / `GetRichBlocks()` — read message text with a rich-message fallback (rich messages leave `Message.Text` null), or reach the structured blocks.

**DI registration:**
```csharp
services.AddTelegramBotInfrastructure(options, addDefaultHelpCommand: true);
services.AddTelegramBotCommandHandler<MyCommandHandler>();
```
All services registered as singletons. Options validated eagerly at registration time.

## Code Conventions

- C# latest, nullable reference types enabled, implicit usings enabled.
- XML doc comments (`///`) on public APIs; `CS1591` warning enforced.
- Null checks via `ArgumentNullException.ThrowIfNull()`.
- Async methods take `CancellationToken`.
- Central package versioning via `Directory.Packages.props` with per-framework `Microsoft.Extensions.*` versions.
- Tests use xUnit with Moq; naming convention: `MethodName_Context_ExpectedResult`.
