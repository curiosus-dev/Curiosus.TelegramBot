# Fallback handler for free-text messages

- Status: Implemented
- Date: 2026-12-08
- Issue: [#54](https://github.com/curiosus-dev/Curiosus.TelegramBot/issues/54)

## Problem and goal

Some bots take free text as their main input. For example, a bot checks a mnemonic phrase that the user sends as a
plain message, with no command before it.

Up to 2.0.0 such a handler declared an empty `CommandText`. Commands were matched with
`messageText.StartsWith(commandText)`, and that matches every message. 3.0.1 made matching exact, and 3.1.0 made an
empty or null `CommandText` mean "not a typed command: never matches a message".

Since then a bot can't declare a handler for free text. Every such message is answered with *"Unsupported command"*,
so these bots are stuck on 2.0.0 and miss later fixes, such as the polling backoff of 3.2.0 (#52).

Goal: a handler can declare itself the fallback for free text, explicitly. Existing handlers keep working unchanged.
The release is a minor one (3.3.0).

## Scope

In scope:

- a fallback handler for text messages that no command or conversation state takes;
- checking at startup that the declaration is consistent.

Out of scope (non-goals):

- documents, photos, stickers and other messages without text: they keep today's handling;
- unknown `/commands`: they keep the *"Unsupported command"* answer;
- service messages (#40) and callback queries: no change.

## Requirements

Functional:

1. `ITelegramBotCommandHandler` gets a property `bool IsFallback`. It has a default implementation returning `false`,
   so existing implementations compile unchanged, as with `CallbackDataPrefix`.
2. A message goes to the fallback handler when all of these hold:
   - the chat has no conversation state (otherwise the state's handler gets the message, as today);
   - its text (`GetMessageText()`, so rich messages count) is not empty;
   - its text does not start with `/`;
   - it matches no command's `CommandText`.

   Everything else resolves as today.
3. A message that starts with `/` and matches no command gets *"Unsupported command"*, as today. A typo in a command,
   or `/start` from a new user, never reaches the fallback.
4. Once the fallback handler gets a message, it goes through the same pipeline as any other handler:
   - authorization, then the `SupportedMessageTypes` guard;
   - `TryGetLockKey` and parallelism;
   - the state it returns.

   A fallback that returns state holds the chat's dialog like any other handler.
5. A fallback handler may also have a `CommandText`. A message matching it goes to the handler as a command; it is then
   listed by `/help` as usual. A fallback with an empty or null `CommandText` is not listed.
6. Startup validation, when the dispatcher is created: at most one handler has `IsFallback`, and it lists
   `UpdateType.Message` in `SupportedUpdateTypes`. Otherwise `InvalidOperationException` names the handlers,
   like the existing callback prefix checks.

Non-functional:

1. Compatibility: no behaviour changes for a bot without a fallback handler. Strict Moq mocks of
   `ITelegramBotCommandHandler` in consumers' tests must set up `IsFallback`, because the dispatcher reads it at startup;
   the CHANGELOG says so, as it did for `CallbackDataPrefix`.

## Acceptance scenarios

```gherkin
Scenario: free text reaches the fallback
  Given a fallback handler and the command "/help"
  And the chat has no conversation state
  When the chat sends "abandon ability able about"
  Then the fallback handler processes the message

Scenario: a command still wins
  Given a fallback handler and the command "/help"
  When the chat sends "/help"
  Then the help handler processes the message

Scenario: an unknown command is not free text
  Given a fallback handler
  When the chat sends "/start"
  Then the bot answers "Unsupported command"
  And the fallback handler is not called

Scenario: conversation state wins
  Given a fallback handler and a handler holding the chat's conversation state
  When the chat sends "42"
  Then the state's handler processes the message

Scenario: no fallback, no change
  Given no fallback handler
  When the chat sends "hello"
  Then the bot answers "Unsupported command"

Scenario: two fallbacks are rejected
  Given two handlers with IsFallback
  When the dispatcher is created
  Then InvalidOperationException names both handlers
```

## Consumer migration

A handler written for 2.0.0 with `CommandText => ""` becomes a fallback this way:

- return `null` (or keep `""`) from `CommandText`;
- add `public bool IsFallback => true;`.

## Open questions

None.
