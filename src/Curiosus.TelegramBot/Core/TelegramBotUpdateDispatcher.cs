using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Curiosus.TelegramBot;

/// <summary>
/// Dispatches Telegram updates for parallel processing.
/// Resolves commands, manages locks, and delegates execution to processor.
/// </summary>
public class TelegramBotUpdateDispatcher : IHostedService
{
    private const int LockSpinIterations = 100;
    private const string UnsupportedButtonText = "This button is no longer supported.";
    private static readonly TimeSpan LockWaitDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>Covers the poller's confirmation of the last batch, which may take up to 5 seconds.</summary>
    private static readonly TimeSpan PollingStopTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger<TelegramBotUpdateDispatcher> _logger;
    private readonly TelegramUpdateQueue _queue;
    private readonly TelegramUpdateProcessor _updateProcessor;
    private readonly ITelegramBotClient _botClient;
    private readonly TelegramBotCommandStateCache _stateCache;
    private readonly IReadOnlyList<ITelegramBotCommandHandler> _telegramCommands;
    private readonly IReadOnlyList<ITelegramBotCommandHandler> _callbackHandlers;
    private readonly ITelegramBotCommandHandler? _fallbackHandler;
    private readonly ISet<UpdateType> _supportedUpdateTypes;
    private readonly TelegramUpdatePoller _poller;

    private CancellationTokenSource _cancellationTokenSource = null!;
    private Task? _dispatchingTask;
    private Task? _pollingTask;

    private readonly SemaphoreSlim _parallelismSemaphore;
    private readonly ConcurrentDictionary<string, byte> _activeLocks = new();
    private int _activeProcessingCount;

    /// <inheritdoc cref="TelegramBotUpdateDispatcher"/>
    public TelegramBotUpdateDispatcher(
        ILogger<TelegramBotUpdateDispatcher> logger,
        TelegramBotOptions botOptions,
        TelegramUpdateQueue queue,
        TelegramUpdateProcessor updateProcessor,
        ITelegramBotClient botClient,
        IEnumerable<ITelegramBotCommandHandler> commands,
        TelegramBotCommandStateCache stateCache)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(botOptions);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(updateProcessor);
        ArgumentNullException.ThrowIfNull(botClient);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(stateCache);

        botOptions.AssertValid();

        _logger = logger;
        _queue = queue;
        _updateProcessor = updateProcessor;
        _botClient = botClient;
        _stateCache = stateCache;

        // the longest command text wins when several match, e.g. "/report daily" over "/report"
        _telegramCommands = commands.OrderByDescending(x => x.CommandText?.Length ?? 0).ToArray();
        _callbackHandlers = GetCallbackHandlers(_telegramCommands);
        _fallbackHandler = GetFallbackHandler(_telegramCommands);
        _supportedUpdateTypes = new HashSet<UpdateType>(_telegramCommands
            .SelectMany(x => x.SupportedUpdateTypes)
            .Distinct()
            .ToArray());

        _parallelismSemaphore = new SemaphoreSlim(botOptions.MaxDegreeOfParallelism);
        _poller = new TelegramUpdatePoller(botClient, logger, TimeProvider.System, botOptions.PollingErrorThreshold);
    }

    /// <summary>
    /// Finds the one handler that receives free text, if any.
    /// </summary>
    private static ITelegramBotCommandHandler? GetFallbackHandler(IEnumerable<ITelegramBotCommandHandler> commands)
    {
        var fallbacks = commands.Where(x => x.IsFallback).ToArray();

        if (fallbacks.Length > 1)
        {
            throw new InvalidOperationException(
                "Only one command may be the fallback for free text, but several are: " +
                String.Join(", ", fallbacks.Select(x => $"\"{x.CommandName}\"")) + ".");
        }

        var fallback = fallbacks.SingleOrDefault();
        if (fallback != null && !fallback.SupportedUpdateTypes.Contains(UpdateType.Message))
        {
            throw new InvalidOperationException(
                $"Command \"{fallback.CommandName}\" is the fallback for free text " +
                $"but does not list {nameof(UpdateType.Message)} in {nameof(fallback.SupportedUpdateTypes)}: " +
                "it would never receive a message.");
        }

        return fallback;
    }

    /// <summary>
    /// Validates the callback prefixes and orders the handlers that declare one, the longest prefix first.
    /// </summary>
    private static IReadOnlyList<ITelegramBotCommandHandler> GetCallbackHandlers(
        IEnumerable<ITelegramBotCommandHandler> commands)
    {
        var handlers = commands.Where(x => x.CallbackDataPrefix != null).ToArray();

        foreach (var handler in handlers)
        {
            if (!CallbackData.TryValidatePrefix(handler.CallbackDataPrefix, out var error))
                throw new InvalidOperationException($"Command \"{handler.CommandName}\": {error}");

            if (!handler.SupportedUpdateTypes.Contains(UpdateType.CallbackQuery))
            {
                throw new InvalidOperationException(
                    $"Command \"{handler.CommandName}\" declares callback data prefix \"{handler.CallbackDataPrefix}\" " +
                    $"but does not list {nameof(UpdateType.CallbackQuery)} in {nameof(handler.SupportedUpdateTypes)}: " +
                    "it would never receive its button presses.");
            }
        }

        var duplicate = handlers
            .GroupBy(x => x.CallbackDataPrefix, StringComparer.Ordinal)
            .FirstOrDefault(x => x.Count() > 1);
        if (duplicate != null)
        {
            throw new InvalidOperationException(
                $"Callback data prefix \"{duplicate.Key}\" is declared by several commands: " +
                String.Join(", ", duplicate.Select(x => $"\"{x.CommandName}\"")) + ".");
        }

        return handlers.OrderByDescending(x => x.CallbackDataPrefix!.Length).ToArray();
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Starting TelegramBotUpdateDispatcher...");

        _cancellationTokenSource = new CancellationTokenSource();

        await _queue.LoadPersistedUpdatesAsync(cancellationToken);

        _dispatchingTask = DispatchUpdatesAsync(_cancellationTokenSource.Token);

        var allowedUpdates = _supportedUpdateTypes.ToArray();
        var pollingToken = _cancellationTokenSource.Token;
        // off the caller's thread: a poll that completes synchronously must not hold up the host's start
        _pollingTask = Task.Run(() => PollAsync(allowedUpdates, pollingToken), CancellationToken.None);

        _logger.LogDebug("TelegramBotUpdateDispatcher started");
    }

    private async Task PollAsync(UpdateType[] allowedUpdates, CancellationToken cancellationToken)
    {
        try
        {
            await _poller.RunAsync(allowedUpdates, HandleUpdateAsync, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Telegram polling stopped: no more updates will be received until restart");
        }
    }

    private Task HandleUpdateAsync(Update update, CancellationToken cancellationToken)
    {
        _logger.LogDebug("Received update {UpdateId}, enqueueing", update.Id);
        _queue.Enqueue(update);
        return Task.CompletedTask;
    }

    private async Task DispatchUpdatesAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();

        _logger.LogDebug("Update dispatching started");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var update = _queue.Take(cancellationToken);

                var chatId = update.GetChatId();
                if (!IsValidUpdateType(update))
                {
                    _logger.LogWarning(
                        "Received unsupported update type {UpdateType} in chat ChatId={chatId}",
                        update.Type,
                        chatId);
                    continue;
                }

                await DispatchUpdateAsync(update, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Update dispatching stopping due to cancellation");
                break;
            }
            catch (InvalidOperationException)
            {
                _logger.LogDebug("Queue completed, stopping dispatching");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error dispatching update");
            }
        }

        _logger.LogDebug("Update dispatching finished");
    }

    internal async Task DispatchUpdateAsync(Update update, CancellationToken cancellationToken)
    {
        var chatId = update.GetChatId();
        var command = ResolveCommand(update, chatId);

        if (command == null)
        {
            if (update.CallbackQuery != null)
            {
                await AnswerUnsupportedCallbackAsync(update.CallbackQuery, cancellationToken);
            }
            else
            {
                await SendUnsupportedCommandNotificationAsync(chatId, update, cancellationToken);
            }

            return;
        }

        if (command.TryGetLockKey(update, out var lockKey))
        {
            var acquired = await TryAcquireLockAsync(lockKey!, cancellationToken);
            if (!acquired)
            {
                _logger.LogDebug(
                    "Lock {LockKey} is busy for update {UpdateId}, re-enqueueing",
                    lockKey,
                    update.Id);
                _queue.Enqueue(update);
                return;
            }
        }

        await _parallelismSemaphore.WaitAsync(cancellationToken);
        var processorId = Interlocked.Increment(ref _activeProcessingCount);

        var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["ProcessorId"] = processorId,
            ["UpdateId"] = update.Id,
            ["ChatId"] = chatId,
            ["Command"] = command.CommandText ?? command.CommandName
        });

        _ = _updateProcessor.ProcessAsync(update, command, cancellationToken)
            .ContinueWith(
                task =>
                {
                    try
                    {
                        if (task.IsFaulted)
                        {
                            _logger.LogError(
                                task.Exception?.GetBaseException(),
                                "Error processing update");
                        }
                    }
                    finally
                    {
                        scope?.Dispose();

                        if (lockKey != null)
                        {
                            ReleaseLock(lockKey);
                        }

                        _parallelismSemaphore.Release();
                        Interlocked.Decrement(ref _activeProcessingCount);
                    }
                },
                cancellationToken);
    }

    internal ITelegramBotCommandHandler? ResolveCommand(Update update, long chatId)
    {
        if (update.CallbackQuery != null)
            return ResolveCallbackHandler(update.CallbackQuery, chatId);

        var message = update.Message;
        if (message == null)
            return null;

        var messageText = update.GetMessageText()?.Trim();
        if (String.IsNullOrWhiteSpace(messageText) && message.Type != MessageType.Document)
            return null;

        var cachedState = _stateCache.GetEntry(chatId);

        if (cachedState != null)
        {
            var command = cachedState.CommandHandler;

            if (!String.IsNullOrEmpty(messageText) && messageText.StartsWith("/"))
            {
                var nestedCommand = FindCommand(messageText);
                if (nestedCommand != null)
                {
                    return nestedCommand;
                }
            }

            return command;
        }

        if (!String.IsNullOrEmpty(messageText))
        {
            // an unknown /command is a typo or e.g. /start, not free text
            return FindCommand(messageText) ?? (messageText.StartsWith('/') ? null : _fallbackHandler);
        }

        return null;
    }

    /// <summary>
    /// A press goes to the handler whose prefix matches the button's data, otherwise to the handler holding the chat's
    /// conversation state when it accepts callback queries (buttons of a multi-step dialog).
    /// </summary>
    private ITelegramBotCommandHandler? ResolveCallbackHandler(CallbackQuery callbackQuery, long chatId)
    {
        var data = callbackQuery.Data;
        if (!String.IsNullOrEmpty(data))
        {
            var handler = _callbackHandlers.FirstOrDefault(x => CallbackData.Matches(data, x.CallbackDataPrefix!));
            if (handler != null)
                return handler;
        }

        var stateHolder = _stateCache.GetEntry(chatId)?.CommandHandler;
        return stateHolder?.SupportedUpdateTypes.Contains(UpdateType.CallbackQuery) == true ? stateHolder : null;
    }

    private async Task AnswerUnsupportedCallbackAsync(CallbackQuery callbackQuery, CancellationToken cancellationToken)
    {
        // a press is answered in place: posting "Unsupported command" to a channel or a group would be noise
        _logger.LogDebug(
            "Unsupported button \"{CallbackData}\" in chat ChatId={ChatId}",
            callbackQuery.Data,
            callbackQuery.Message?.Chat.Id);

        try
        {
            await _botClient.AnswerCallbackQuery(
                callbackQuery.Id,
                UnsupportedButtonText,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to answer unsupported button \"{CallbackData}\"", callbackQuery.Data);
        }
    }

    private ITelegramBotCommandHandler? FindCommand(string messageText) =>
        _telegramCommands.FirstOrDefault(x => IsCommandMatch(messageText, x.CommandText));

    /// <summary>
    /// Checks that the message starts with the whole command text: the command is followed by the end of the message,
    /// whitespace or <c>@</c> (as in <c>/ping@MyBot</c>), so <c>/pinger</c> does not match <c>/ping</c>.
    /// </summary>
    internal static bool IsCommandMatch(string messageText, string? commandText)
    {
        if (String.IsNullOrEmpty(commandText) || !messageText.StartsWith(commandText, StringComparison.Ordinal))
            return false;

        if (messageText.Length == commandText.Length)
            return true;

        var next = messageText[commandText.Length];
        return Char.IsWhiteSpace(next) || next == '@';
    }

    private async Task SendUnsupportedCommandNotificationAsync(
        long chatId,
        Update update,
        CancellationToken cancellationToken)
    {
        var messageText = update.GetMessageText()?.Trim() ?? "";

        _logger.LogDebug(
            "Unsupported command in chat ChatId={ChatId}. Command - \"{Command}\"",
            chatId,
            messageText);

        try
        {
            await _botClient.SendMessage(
                chatId,
                "Unsupported command. I can process only limited list of commands. Please, click on \"Menu\" to list all of them.",
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send unsupported command notification to chat {ChatId}", chatId);
        }
    }

    private bool IsValidUpdateType(Update update)
    {
        return _supportedUpdateTypes.Contains(update.Type);
    }

    private async Task<bool> TryAcquireLockAsync(string lockKey, CancellationToken cancellationToken)
    {
        if (_activeLocks.TryAdd(lockKey, 0))
            return true;

        for (var i = 0; i < LockSpinIterations; i++)
        {
            Thread.SpinWait(10);

            if (_activeLocks.TryAdd(lockKey, 0))
                return true;
        }

        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(LockWaitDelay, cancellationToken);

            if (_activeLocks.TryAdd(lockKey, 0))
                return true;
        }

        return false;
    }

    private void ReleaseLock(string lockKey)
    {
        _activeLocks.TryRemove(lockKey, out _);
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Stopping TelegramBotUpdateDispatcher...");

        _cancellationTokenSource.Cancel();

        if (_pollingTask != null)
        {
            try
            {
                // before the queue is completed: a poll that was in flight may still enqueue its updates
                await _pollingTask.WaitAsync(PollingStopTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Telegram polling did not stop in time");
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
        }

        _queue.CompleteAdding();

        if (_dispatchingTask != null)
        {
            try
            {
                await _dispatchingTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Update dispatching did not complete in time");
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
        }

        var waitIterations = 0;
        while (_activeProcessingCount > 0 && waitIterations < 50)
        {
            await Task.Delay(100, CancellationToken.None);
            waitIterations++;
        }

        if (_activeProcessingCount > 0)
        {
            _logger.LogWarning(
                "Stopping with {Count} updates still being processed",
                _activeProcessingCount);
        }

        await _queue.PersistRemainingUpdatesAsync(CancellationToken.None);

        _logger.LogDebug("TelegramBotUpdateDispatcher stopped");
    }
}
