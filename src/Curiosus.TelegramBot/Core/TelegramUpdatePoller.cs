using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Curiosus.TelegramBot;

/// <summary>
/// Long-polls <c>getUpdates</c> until cancelled. A failed call is retried after an exponential backoff with jitter,
/// for as long as the host runs; the backoff starts again after a successful call.
/// </summary>
/// <remarks>
/// Replaces <c>ITelegramBotClient.StartReceiving</c>, which retries a failed call immediately and never reports that
/// polling recovered (a successful empty poll calls no handler).
/// </remarks>
internal sealed class TelegramUpdatePoller
{
    internal static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);

    /// <summary>The share of the delay added or removed at random, so that bots restarted together don't retry in step.</summary>
    private const double RetryDelayJitter = 0.2;

    /// <summary>Doublings after which the delay is above <see cref="MaxRetryDelay"/> anyway; keeps the power finite.</summary>
    private const int MaxBackoffExponent = 16;

    private const int UpdatesLimit = 100;

    /// <summary>How long the call that confirms the last batch at shutdown may take.</summary>
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Bot API errors that don't go away by themselves: a revoked or wrong token (401, 404), another instance polling
    /// or a webhook set (409). Logged as errors at once.
    /// </summary>
    private static readonly HashSet<int> PersistentErrorCodes = [401, 404, 409];

    private readonly ITelegramBotClient _botClient;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _errorThreshold;

    /// <summary>The offset of the last successful <c>getUpdates</c>: Telegram has confirmed every update below it.</summary>
    private int? _confirmedOffset;

    public TelegramUpdatePoller(
        ITelegramBotClient botClient,
        ILogger logger,
        TimeProvider timeProvider,
        TimeSpan errorThreshold)
    {
        ArgumentNullException.ThrowIfNull(botClient);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _botClient = botClient;
        _logger = logger;
        _timeProvider = timeProvider;
        _errorThreshold = errorThreshold;
    }

    /// <summary>
    /// Polls until <paramref name="cancellationToken"/> is cancelled and passes every update to
    /// <paramref name="handleUpdate"/>. An update is confirmed before it is handled, so an update whose handler
    /// throws is logged and not received again; one whose handler fails because polling is stopping is left
    /// unconfirmed, so Telegram delivers it again after a restart.
    /// </summary>
    public async Task RunAsync(
        IReadOnlyCollection<UpdateType> allowedUpdates,
        Func<Update, CancellationToken, Task> handleUpdate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(allowedUpdates);
        ArgumentNullException.ThrowIfNull(handleUpdate);

        var request = new GetUpdatesRequest
        {
            Limit = UpdatesLimit,
            AllowedUpdates = allowedUpdates,
        };
        try
        {
            await PollAsync(request, handleUpdate, cancellationToken);
        }
        finally
        {
            await ConfirmLastBatchAsync(request);
        }
    }

    private async Task PollAsync(
        GetUpdatesRequest request,
        Func<Update, CancellationToken, Task> handleUpdate,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? outageStart = null;
        var failures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            request.Timeout = (int)_botClient.Timeout.TotalSeconds;

            Update[] updates;
            var offset = request.Offset;
            try
            {
                updates = await _botClient.SendRequest(request, cancellationToken) ?? [];
                _confirmedOffset = offset;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                outageStart ??= _timeProvider.GetUtcNow();
                failures++;

                var delay = GetRetryDelay(exception, failures);
                // the timer exists before the failure is logged: tests advance the clock as soon as they see the log
                var retryDelay = Task.Delay(delay, _timeProvider, cancellationToken);
                LogFailure(exception, failures, _timeProvider.GetUtcNow() - outageStart.Value, delay);

                try
                {
                    await retryDelay;
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            if (outageStart is { } start)
            {
                _logger.LogInformation(
                    "Telegram polling recovered after {OutageDuration} and {Failures} failed attempt(s)",
                    RoundToSeconds(_timeProvider.GetUtcNow() - start),
                    failures);
                outageStart = null;
                failures = 0;
            }

            foreach (var update in updates)
            {
                request.Offset = update.Id + 1;
                try
                {
                    await handleUpdate(update, cancellationToken);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    // e.g. the queue is already completed: leave the update to Telegram for the next start
                    request.Offset = update.Id;
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Failed to handle Telegram update {UpdateId}", update.Id);
                }
            }
        }
    }

    /// <summary>
    /// Telegram confirms updates only when the next <c>getUpdates</c> asks for a higher offset. Without this call the
    /// batch handed over by the last poll would be delivered again after a restart, while it may also be persisted
    /// with the update queue, so its commands would run twice. Updates this call returns are not confirmed by it.
    /// </summary>
    private async Task ConfirmLastBatchAsync(GetUpdatesRequest request)
    {
        if (request.Offset is not { } offset || offset == _confirmedOffset)
            return;

        using var timeout = new CancellationTokenSource(ConfirmTimeout, _timeProvider);
        try
        {
            var confirm = new GetUpdatesRequest
            {
                Offset = offset,
                Limit = 1,
                Timeout = 0,
                AllowedUpdates = request.AllowedUpdates,
            };
            await _botClient.SendRequest(confirm, timeout.Token);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to confirm Telegram updates before offset {Offset}: they will be received again after restart",
                offset);
        }
    }

    /// <summary>
    /// The delay before the next attempt: <c>retry_after</c> of a 429 when Telegram sends it, otherwise
    /// <see cref="InitialRetryDelay"/> doubled after every failure, up to <see cref="MaxRetryDelay"/>, ± 20 %.
    /// </summary>
    internal static TimeSpan GetRetryDelay(Exception exception, int failures)
    {
        if (exception is ApiRequestException { Parameters.RetryAfter: > 0 and var retryAfter })
            return TimeSpan.FromSeconds(retryAfter);

        var exponent = Math.Min(failures - 1, MaxBackoffExponent);
        var delay = InitialRetryDelay.TotalSeconds * Math.Pow(2, exponent);
        var jitter = 1 + (Random.Shared.NextDouble() * 2 - 1) * RetryDelayJitter;
        return TimeSpan.FromSeconds(Math.Min(delay * jitter, MaxRetryDelay.TotalSeconds));
    }

    internal static bool IsPersistentError(Exception exception) =>
        exception is ApiRequestException apiException && PersistentErrorCodes.Contains(apiException.ErrorCode);

    private void LogFailure(Exception exception, int failures, TimeSpan outageDuration, TimeSpan delay)
    {
        var level = IsPersistentError(exception) || outageDuration >= _errorThreshold
            ? LogLevel.Error
            : LogLevel.Warning;

        _logger.Log(
            level,
            exception,
            "Telegram polling failed (attempt {Attempt}, failing for {OutageDuration}), retrying in {RetryDelay}",
            failures,
            RoundToSeconds(outageDuration),
            RoundToSeconds(delay));
    }

    private static TimeSpan RoundToSeconds(TimeSpan value) => TimeSpan.FromSeconds(Math.Round(value.TotalSeconds));
}
