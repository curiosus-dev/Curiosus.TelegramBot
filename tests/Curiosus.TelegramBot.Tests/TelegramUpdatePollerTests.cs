using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Xunit;

namespace Curiosus.TelegramBot.Tests;

public class TelegramUpdatePollerTests
{
    private const string FailureMessagePrefix = "Telegram polling failed";
    private const string RecoveryMessagePrefix = "Telegram polling recovered";
    private static readonly TimeSpan ErrorThreshold = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BeyondMaxRetryDelay = TelegramUpdatePoller.MaxRetryDelay + TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private readonly Mock<ITelegramBotClient> _botClient = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 8, 1, 12, 29, TimeSpan.Zero));
    private readonly ListLogger _logger = new();
    private readonly ConcurrentQueue<Func<Task<Update[]>>> _responses = new();
    private readonly ConcurrentQueue<int?> _requestedOffsets = new();
    private readonly ConcurrentQueue<int?> _confirmedOffsets = new();
    private readonly CancellationTokenSource _cts = new();

    public TelegramUpdatePollerTests()
    {
        _botClient.Setup(x => x.Timeout).Returns(TimeSpan.FromSeconds(100));
        _botClient
            .Setup(x => x.SendRequest(It.IsAny<GetUpdatesRequest>(), It.IsAny<CancellationToken>()))
            .Returns((IRequest<Update[]> request, CancellationToken cancellationToken) =>
            {
                var getUpdates = (GetUpdatesRequest)request;
                if (getUpdates.Timeout == 0)
                {
                    // the confirmation at shutdown: the stopping token is cancelled by then
                    Assert.False(cancellationToken.IsCancellationRequested);
                    Assert.Equal(1, getUpdates.Limit);
                    _confirmedOffsets.Enqueue(getUpdates.Offset);
                    return Task.FromResult(Array.Empty<Update>());
                }

                _requestedOffsets.Enqueue(getUpdates.Offset);
                return _responses.TryDequeue(out var response)
                    ? response()
                    : WaitForCancellationAsync(cancellationToken);
            });
    }

    [Fact]
    public async Task RunAsync_ShortOutage_LogsWarningsThenErrorsAfterThresholdThenRecovery()
    {
        for (var i = 0; i < 3; i++)
            _responses.Enqueue(() => throw new ApiRequestException("Bad Gateway", 502));
        _responses.Enqueue(() => Task.FromResult(Array.Empty<Update>()));

        var run = StartPolling();

        await WaitUntilAsync(() => FailureLogs().Count == 1);
        // no request is sent until the retry delay passes
        await Task.Delay(100);
        Assert.Single(_requestedOffsets);

        _time.Advance(BeyondMaxRetryDelay);
        await WaitUntilAsync(() => FailureLogs().Count == 2);
        _time.Advance(BeyondMaxRetryDelay);
        await WaitUntilAsync(() => FailureLogs().Count == 3);
        _time.Advance(BeyondMaxRetryDelay);
        await WaitUntilAsync(() => _logger.Entries.Any(x => x.Message.StartsWith(RecoveryMessagePrefix)));

        var failures = FailureLogs();
        Assert.Equal(
            new[] { LogLevel.Warning, LogLevel.Warning, LogLevel.Error },
            failures.Select(x => x.Level).ToArray());
        Assert.Equal(TimeSpan.Zero, failures[0].Properties["OutageDuration"]);
        Assert.Equal(TimeSpan.FromSeconds(122), failures[2].Properties["OutageDuration"]);
        Assert.All(failures, x => Assert.NotNull(x.Exception));

        var recovery = _logger.Entries.Single(x => x.Message.StartsWith(RecoveryMessagePrefix));
        Assert.Equal(LogLevel.Information, recovery.Level);
        Assert.Equal(3, recovery.Properties["Failures"]);
        Assert.Equal(TimeSpan.FromSeconds(183), recovery.Properties["OutageDuration"]);

        await StopAsync(run);
    }

    [Fact]
    public async Task RunAsync_FailuresAfterRecovery_StartAgainFromWarning()
    {
        _responses.Enqueue(() => throw new HttpRequestException("Connection reset by peer"));
        _responses.Enqueue(() => Task.FromResult(Array.Empty<Update>()));
        _responses.Enqueue(() => throw new HttpRequestException("Connection reset by peer"));

        var run = StartPolling(errorThreshold: TimeSpan.FromSeconds(30));

        await WaitUntilAsync(() => FailureLogs().Count == 1);
        _time.Advance(BeyondMaxRetryDelay);
        await WaitUntilAsync(() => FailureLogs().Count == 2);

        var failures = FailureLogs();
        Assert.All(failures, x => Assert.Equal(LogLevel.Warning, x.Level));
        Assert.Equal(1, failures[1].Properties["Attempt"]);
        Assert.Equal(TimeSpan.Zero, failures[1].Properties["OutageDuration"]);

        await StopAsync(run);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(409)]
    public async Task RunAsync_PersistentApiError_LogsErrorAtOnce(int errorCode)
    {
        _responses.Enqueue(() => throw new ApiRequestException("Conflict", errorCode));

        var run = StartPolling();

        await WaitUntilAsync(() => FailureLogs().Count == 1);
        Assert.Equal(LogLevel.Error, FailureLogs()[0].Level);

        await StopAsync(run);
    }

    [Fact]
    public async Task RunAsync_ZeroThreshold_LogsFirstFailureAsError()
    {
        _responses.Enqueue(() => throw new ApiRequestException("Bad Gateway", 502));

        var run = StartPolling(errorThreshold: TimeSpan.Zero);

        await WaitUntilAsync(() => FailureLogs().Count == 1);
        Assert.Equal(LogLevel.Error, FailureLogs()[0].Level);

        await StopAsync(run);
    }

    [Fact]
    public async Task RunAsync_Updates_HandledInOrderAndConfirmedByOffset()
    {
        _responses.Enqueue(() => Task.FromResult(new[] { new Update { Id = 10 }, new Update { Id = 11 } }));
        var handled = new ConcurrentQueue<int>();

        var run = StartPolling(handleUpdate: (update, _) =>
        {
            handled.Enqueue(update.Id);
            return Task.CompletedTask;
        });

        await WaitUntilAsync(() => _requestedOffsets.Count == 2);

        Assert.Equal(new[] { 10, 11 }, handled.ToArray());
        Assert.Equal(new int?[] { null, 12 }, _requestedOffsets.ToArray());

        await StopAsync(run);
    }

    [Fact]
    public async Task RunAsync_HandlerThrows_LogsErrorAndKeepsPolling()
    {
        _responses.Enqueue(() => Task.FromResult(new[] { new Update { Id = 10 }, new Update { Id = 11 } }));
        var handled = new ConcurrentQueue<int>();

        var run = StartPolling(handleUpdate: (update, _) =>
        {
            handled.Enqueue(update.Id);
            return update.Id == 10 ? throw new InvalidOperationException("boom") : Task.CompletedTask;
        });

        await WaitUntilAsync(() => _requestedOffsets.Count == 2);

        Assert.Equal(new[] { 10, 11 }, handled.ToArray());
        Assert.Equal(12, _requestedOffsets.Last());
        var error = Assert.Single(_logger.Entries, x => x.Level == LogLevel.Error);
        Assert.Equal(10, error.Properties["UpdateId"]);

        await StopAsync(run);
    }

    [Fact]
    public async Task RunAsync_Stopped_ConfirmsLastBatch()
    {
        _responses.Enqueue(() => Task.FromResult(new[] { new Update { Id = 10 }, new Update { Id = 11 } }));

        var run = StartPolling();
        await WaitUntilAsync(() => _requestedOffsets.Count == 2);

        await StopAsync(run);

        // the second poll is cancelled, so Telegram has not seen offset 12 yet
        Assert.Equal(new int?[] { 12 }, _confirmedOffsets.ToArray());
    }

    [Fact]
    public async Task RunAsync_StoppedWithNothingUnconfirmed_SendsNoConfirmation()
    {
        _responses.Enqueue(() => Task.FromResult(new[] { new Update { Id = 10 } }));
        _responses.Enqueue(() => Task.FromResult(Array.Empty<Update>()));

        var run = StartPolling();
        await WaitUntilAsync(() => _requestedOffsets.Count == 3);

        await StopAsync(run);

        Assert.Empty(_confirmedOffsets);
    }

    [Fact]
    public async Task RunAsync_HandlerFailsWhileStopping_LeavesUpdateUnconfirmed()
    {
        _responses.Enqueue(() => Task.FromResult(new[] { new Update { Id = 10 }, new Update { Id = 11 } }));

        var run = StartPolling(handleUpdate: (update, _) =>
        {
            if (update.Id == 10)
                return Task.CompletedTask;

            _cts.Cancel();
            throw new InvalidOperationException("The collection has been marked as complete with regards to additions.");
        });

        await run.WaitAsync(WaitTimeout);

        Assert.Equal(new int?[] { 11 }, _confirmedOffsets.ToArray());
        Assert.DoesNotContain(_logger.Entries, x => x.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task RunAsync_CancelledWhileWaitingToRetry_Returns()
    {
        _responses.Enqueue(() => throw new ApiRequestException("Bad Gateway", 502));

        var run = StartPolling();
        await WaitUntilAsync(() => FailureLogs().Count == 1);

        await StopAsync(run);

        Assert.Single(_requestedOffsets);
        Assert.Empty(_confirmedOffsets);
    }

    [Fact]
    public async Task RunAsync_TimeoutNotCausedByCancellation_IsRetried()
    {
        _responses.Enqueue(() => throw new TaskCanceledException("HttpClient.Timeout elapsed"));

        var run = StartPolling();

        await WaitUntilAsync(() => FailureLogs().Count == 1);
        _time.Advance(BeyondMaxRetryDelay);
        await WaitUntilAsync(() => _requestedOffsets.Count == 2);

        await StopAsync(run);
    }

    [Theory]
    [InlineData(1, 0.8, 1.2)]
    [InlineData(2, 1.6, 2.4)]
    [InlineData(3, 3.2, 4.8)]
    [InlineData(6, 25.6, 38.4)]
    [InlineData(7, 51.2, 60)]
    [InlineData(1000, 51.2, 60)]
    public void GetRetryDelay_Failures_GrowsExponentiallyWithJitterUpToOneMinute(
        int failures,
        double minSeconds,
        double maxSeconds)
    {
        for (var i = 0; i < 100; i++)
        {
            var delay = TelegramUpdatePoller.GetRetryDelay(new HttpRequestException(), failures);

            Assert.InRange(delay.TotalSeconds, minSeconds, maxSeconds);
        }
    }

    [Fact]
    public void GetRetryDelay_TooManyRequestsWithRetryAfter_WaitsAsTold()
    {
        var exception = new ApiRequestException(
            "Too Many Requests",
            429,
            new ResponseParameters { RetryAfter = 30 });

        Assert.Equal(TimeSpan.FromSeconds(30), TelegramUpdatePoller.GetRetryDelay(exception, 1));
    }

    private Task StartPolling(
        TimeSpan? errorThreshold = null,
        Func<Update, CancellationToken, Task>? handleUpdate = null)
    {
        var poller = new TelegramUpdatePoller(_botClient.Object, _logger, _time, errorThreshold ?? ErrorThreshold);
        return Task.Run(() => poller.RunAsync(
            [UpdateType.Message],
            handleUpdate ?? ((_, _) => Task.CompletedTask),
            _cts.Token));
    }

    private async Task StopAsync(Task run)
    {
        _cts.Cancel();
        await run.WaitAsync(WaitTimeout);
    }

    private List<LogEntry> FailureLogs() =>
        _logger.Entries.Where(x => x.Message.StartsWith(FailureMessagePrefix)).ToList();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(WaitTimeout);
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static async Task<Update[]> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return [];
    }

    private sealed record LogEntry(
        LogLevel Level,
        string Message,
        Exception? Exception,
        IReadOnlyDictionary<string, object?> Properties);

    private sealed class ListLogger : ILogger
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
            _entries.Enqueue(new LogEntry(
                logLevel,
                formatter(state, exception),
                exception,
                properties.ToDictionary(x => x.Key, x => x.Value)));
        }
    }
}
