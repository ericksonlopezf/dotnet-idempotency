// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides a background service that periodically purges expired idempotency records from the store.
/// </summary>
/// <remarks>
/// <para>
/// Register this service by calling <c>services.AddIdempotencyCleanupService()</c> in your DI setup.
/// The service uses <see cref="IIdempotencyStore.CleanupExpiredRecordsAsync"/> internally.
/// </para>
/// <para>
/// This service is registered as an <see cref="IHostedService"/> and runs on the host background
/// task scheduler. It iteratively drains expired batches up to <see cref="IdempotencyCleanupOptions.MaxBatchesPerCycle"/>
/// per wakeup cycle so sustained high-throughput workloads do not accumulate unbounded retention backlogs.
/// </para>
/// </remarks>
internal sealed partial class IdempotencyCleanupBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IdempotencyCleanupOptions _options;
    private readonly ILogger<IdempotencyCleanupBackgroundService> _logger;
    private readonly TimeProvider _timeProvider;

    public IdempotencyCleanupBackgroundService(
        IServiceScopeFactory scopeFactory,
        IdempotencyCleanupOptions options,
        ILogger<IdempotencyCleanupBackgroundService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(_logger, _options.Interval, _options.BatchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.Interval, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await RunCleanupAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Includes internal driver/socket TaskCanceledException when stoppingToken was NOT cancelled.
                LogCycleError(_logger, ex);
            }
        }

        LogStopped(_logger);
    }

    private async Task RunCleanupAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();

        var totalPurged = 0;
        var batchSize = _options.BatchSize;
        var maxBatches = _options.MaxBatchesPerCycle;

        for (var iteration = 0; iteration < maxBatches && !cancellationToken.IsCancellationRequested; iteration++)
        {
            var startTimestamp = Stopwatch.GetTimestamp();
            var purged = await store.CleanupExpiredRecordsAsync(
                _timeProvider.GetUtcNow(),
                batchSize,
                cancellationToken).ConfigureAwait(false);
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            IdempotencyDiagnostics.RecordStorageLatency(elapsedMs, "purge_expired");

            if (purged <= 0)
            {
                break;
            }

            totalPurged += purged;
            if (purged < batchSize)
            {
                break;
            }
        }

        if (totalPurged > 0)
        {
            LogPurged(_logger, totalPurged);
        }
        else
        {
            LogNothingToClean(_logger);
        }
    }

    [LoggerMessage(EventId = 101, Level = LogLevel.Information, Message = "Idempotency cleanup service started. Interval: {Interval}, BatchSize: {BatchSize}.")]
    private static partial void LogStarted(ILogger logger, TimeSpan interval, int batchSize);

    [LoggerMessage(EventId = 102, Level = LogLevel.Information, Message = "Idempotency cleanup service stopped.")]
    private static partial void LogStopped(ILogger logger);

    [LoggerMessage(EventId = 103, Level = LogLevel.Error, Message = "Idempotency cleanup cycle failed unexpectedly.")]
    private static partial void LogCycleError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 104, Level = LogLevel.Information, Message = "Idempotency cleanup: purged {Count} expired record(s).")]
    private static partial void LogPurged(ILogger logger, int count);

    [LoggerMessage(EventId = 105, Level = LogLevel.Debug, Message = "Idempotency cleanup: no expired records found.")]
    private static partial void LogNothingToClean(ILogger logger);
}
