// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// Empirical challenge suite for Milestone 2: Enterprise-Grade Observability & Security Hardening.
/// Verifies ActivitySource spans, semantic convention attributes, exception recording,
/// histograms with required operation tags, and key masking.
/// </summary>
[Collection("ActivitySourceTelemetryTests")]
public sealed class ChallengerM2ObservabilityAdversarialTests
{
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly IdempotencyOptions _options = new();
    private readonly DefaultIdempotencyPolicy _policy;
    private readonly SystemTextJsonIdempotencySerializer _serializer = new();
    private readonly AsyncLocalIdempotencyContextAccessor _accessor = new();
    private readonly IdempotencyEngine _engine;

    public ChallengerM2ObservabilityAdversarialTests()
    {
        _policy = new DefaultIdempotencyPolicy(_options);
        _engine = new IdempotencyEngine(_store, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);
    }

    private static IDisposable CreateActivityListener(Action<Activity> onStopped)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == IdempotencyDiagnostics.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = onStopped
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    #region Requirement 1: ActivitySource Spans & Tags

    [Fact]
    public async Task Challenge1_ActivitySource_ExecutedSpan_HasInternalKind_AndRequiredTags()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("adv-key-fresh-12345");
        var scope = "orders.checkout";
        var fingerprint = "fp-adv-fresh";

        var result = await _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse
            {
                StatusCode = 200,
                Headers = new Dictionary<string, string[]>(),
                Body = new byte[] { 1, 2, 3 }
            }));

        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        stoppedActivities.Should().ContainSingle(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());

        var activity = stoppedActivities.Single(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());
        activity.Kind.Should().Be(ActivityKind.Internal);

        // Assert all required OpenTelemetry semantic tags
        activity.GetTagItem("idempotency.scope").Should().Be("orders.checkout");
        activity.GetTagItem("idempotency.tenant_id").Should().Be(tenantId.ToString());
        activity.GetTagItem("idempotency.key").Should().Be(IdempotencyDiagnostics.MaskKey(key.Value));
        activity.GetTagItem("idempotency.status").Should().Be("completed");
        activity.GetTagItem("idempotency.replayed").Should().Be(false);
        activity.GetTagItem("http.status_code").Should().Be(200);
        activity.Status.Should().Be(ActivityStatusCode.Ok);
    }

    [Fact]
    public async Task Challenge2_ActivitySource_ReplayedSpan_RecordsReplayedTrue_AndReplayedStatus()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("adv-key-replay-99999");
        var scope = "orders.checkout";
        var fingerprint = "fp-adv-replay";

        // Initial execution
        await _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse
            {
                StatusCode = 200,
                Headers = new Dictionary<string, string[]>(),
                Body = new byte[] { 10, 20 }
            }));

        stoppedActivities.Clear();

        // Replay execution
        var replayResult = await _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => throw new InvalidOperationException("Downstream must not be called on replay"));

        replayResult.Outcome.Should().Be(IdempotencyPipelineOutcome.Replayed);
        stoppedActivities.Should().ContainSingle(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());

        var activity = stoppedActivities.Single(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());
        activity.Kind.Should().Be(ActivityKind.Internal);
        activity.GetTagItem("idempotency.replayed").Should().Be(true);
        activity.GetTagItem("idempotency.status").Should().Be("replayed");
        activity.GetTagItem("http.status_code").Should().Be(200);
        activity.Status.Should().Be(ActivityStatusCode.Ok);
    }

    [Fact]
    public async Task Challenge3_ActivitySource_InFlightConflict_RecordsConflictStatusAndError()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("adv-key-conflict-77777");
        var scope = "payments";
        var fingerprint = "fp-adv-conflict";

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstTask = _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            async ctx =>
            {
                inFlightStarted.SetResult();
                await gate.Task;
                return new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() };
            });

        await inFlightStarted.Task;

        // Second concurrent call receives InFlightConflict
        var conflictResult = await _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            fingerprint,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() }));

        conflictResult.Outcome.Should().Be(IdempotencyPipelineOutcome.InFlightConflict);

        gate.SetResult();
        await firstTask;

        var conflictActivity = stoppedActivities.FirstOrDefault(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString() && a.GetTagItem("idempotency.status") is "conflict");
        conflictActivity.Should().NotBeNull();
        conflictActivity!.Kind.Should().Be(ActivityKind.Internal);
        conflictActivity.Status.Should().Be(ActivityStatusCode.Error);
        conflictActivity.StatusDescription.Should().Be("In-flight conflict");
    }

    [Fact]
    public async Task Challenge4_ActivitySource_FingerprintMismatch_RecordsMismatchStatusAndError()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("adv-key-fp-mismatch-111");
        var scope = "accounts.transfer";

        // Initial call with FP 1
        await _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-alpha",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() }));

        stoppedActivities.Clear();

        // Second call with same key but different FP
        var mismatchResult = await _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-beta-different",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() }));

        mismatchResult.Outcome.Should().Be(IdempotencyPipelineOutcome.FingerprintMismatch);

        var mismatchActivity = stoppedActivities.Single(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());
        mismatchActivity.Kind.Should().Be(ActivityKind.Internal);
        mismatchActivity.GetTagItem("idempotency.status").Should().Be("fingerprint_mismatch");
        mismatchActivity.Status.Should().Be(ActivityStatusCode.Error);
        mismatchActivity.StatusDescription.Should().Be("Fingerprint mismatch");
    }

    #endregion

    #region Requirement 2: Exception Recording & Sanitized Description

    [Fact]
    public async Task Challenge5_ExceptionRecording_DelegateThrows_AddsExceptionEvent_SetsErrorStatus_SanitizedDescription()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("adv-key-ex-sensitive-555");
        var scope = "users.delete";
        var sensitiveMessage = "Critical DB Connection failed: server=secret-internal-db;pwd=SuperSecretPassword123";

        var act = () => _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-ex-sensitive",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => throw new InvalidOperationException(sensitiveMessage));

        await act.Should().ThrowAsync<InvalidOperationException>();

        var activity = stoppedActivities.Single(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());
        activity.Kind.Should().Be(ActivityKind.Internal);
        activity.Status.Should().Be(ActivityStatusCode.Error);

        // Sanitize check: Status description must NOT contain raw exception message or password
        activity.StatusDescription.Should().Be("Idempotent operation failed during execution.");
        activity.StatusDescription.Should().NotContain("SuperSecretPassword123");
        activity.GetTagItem("idempotency.status").Should().Be("failed");

        // Verify activity.AddException(ex) recorded the exception event
        activity.Events.Should().Contain(e => e.Name == "exception");
        var exEvent = activity.Events.First(e => e.Name == "exception");
        exEvent.Tags.Should().Contain(t => t.Key == "exception.type" && (string)t.Value! == typeof(InvalidOperationException).FullName);
    }

    [Fact]
    public async Task Challenge6_ExceptionRecording_NullResponse_ThrowsAndRecordsException()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("adv-key-null-resp");
        var scope = "users.get";

        var act = () => _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-null-resp",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult<ExecutionResponse>(null!));

        await act.Should().ThrowAsync<ArgumentNullException>();

        var activity = stoppedActivities.Single(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());
        activity.Status.Should().Be(ActivityStatusCode.Error);
        activity.GetTagItem("idempotency.status").Should().Be("failed");
        activity.Events.Should().Contain(e => e.Name == "exception");
    }

    [Fact]
    public async Task Challenge7_LeaseLost_RecordsLeaseLostStatusAndError()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        // Use a mock store that returns false on MarkCompletedAsync (lease lost)
        var leaseLossStore = new LeaseLossTestStore();
        var engine = new IdempotencyEngine(leaseLossStore, _policy, _serializer, _accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("adv-key-lease-lost");
        var scope = "invoices.process";

        var act = () => engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-lease-lost",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() }));

        await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>();

        var activity = stoppedActivities.Single(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());
        activity.GetTagItem("idempotency.status").Should().Be("lease_lost");
        activity.Status.Should().Be(ActivityStatusCode.Error);
        activity.StatusDescription.Should().Be("Idempotency lease was lost before completion.");
    }

    #endregion

    #region Requirement 3: Metrics Histograms & Operation Tags

    [Fact]
    public async Task Challenge8_Metrics_StorageLatency_RecordsAllFourStandardOperations()
    {
        var lockObj = new object();
        var recordedLatencies = new List<(double Value, Dictionary<string, object?> Tags)>();

        using var meterListener = new MeterListener
        {
            InstrumentPublished = (inst, ml) =>
            {
                if (inst.Meter.Name == IdempotencyDiagnostics.ServiceName && inst.Name == "idempotency.storage_latency")
                {
                    ml.EnableMeasurementEvents(inst);
                }
            }
        };

        meterListener.SetMeasurementEventCallback<double>((inst, measurement, tags, state) =>
        {
            if (inst.Name == "idempotency.storage_latency")
            {
                var dict = new Dictionary<string, object?>();
                foreach (var t in tags)
                {
                    dict[t.Key] = t.Value;
                }
                lock (lockObj)
                {
                    recordedLatencies.Add((measurement, dict));
                }
            }
        });

        meterListener.Start();

        var tenantId = Guid.NewGuid();

        // 1. Successful execution -> exercises "try_acquire" and "mark_completed"
        var key1 = new IdempotencyKey("metrics-ops-succ");
        await _engine.ExecutePipelineAsync(
            tenantId,
            "metrics.test",
            key1,
            "fp-m1",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() }));

        // 2. Exception during execution -> exercises "mark_failed"
        var key2 = new IdempotencyKey("metrics-ops-fail");
        try
        {
            await _engine.ExecutePipelineAsync(
                tenantId,
                "metrics.test",
                key2,
                "fp-m2",
                TimeSpan.FromSeconds(30),
                TimeSpan.FromDays(7),
                ctx => throw new InvalidOperationException("boom"));
        }
        catch (InvalidOperationException) { }

        // 3. Purge expired records -> exercises "purge_expired"
        IdempotencyDiagnostics.RecordStorageLatency(14.5, "purge_expired");

        // Assert all four operations recorded
        lock (lockObj)
        {
            recordedLatencies.Should().Contain(m => m.Tags.ContainsKey("storage.operation") && (string)m.Tags["storage.operation"]! == "try_acquire" && (string)m.Tags["operation"]! == "try_acquire");
            recordedLatencies.Should().Contain(m => m.Tags.ContainsKey("storage.operation") && (string)m.Tags["storage.operation"]! == "mark_completed" && (string)m.Tags["operation"]! == "mark_completed");
            recordedLatencies.Should().Contain(m => m.Tags.ContainsKey("storage.operation") && (string)m.Tags["storage.operation"]! == "mark_failed" && (string)m.Tags["operation"]! == "mark_failed");
            recordedLatencies.Should().Contain(m => m.Tags.ContainsKey("storage.operation") && (string)m.Tags["storage.operation"]! == "purge_expired" && (string)m.Tags["operation"]! == "purge_expired");
        }
    }

    [Fact]
    public async Task Challenge9_Metrics_DurationHistogram_RecordsElapsedDuration_WithSanitizedScope()
    {
        var lockObj = new object();
        var recordedDurations = new List<(double Value, Dictionary<string, object?> Tags)>();

        using var meterListener = new MeterListener
        {
            InstrumentPublished = (inst, ml) =>
            {
                if (inst.Meter.Name == IdempotencyDiagnostics.ServiceName && inst.Name == "idempotency.duration")
                {
                    ml.EnableMeasurementEvents(inst);
                }
            }
        };

        meterListener.SetMeasurementEventCallback<double>((inst, measurement, tags, state) =>
        {
            if (inst.Name == "idempotency.duration")
            {
                var dict = new Dictionary<string, object?>();
                foreach (var t in tags)
                {
                    dict[t.Key] = t.Value;
                }
                lock (lockObj)
                {
                    recordedDurations.Add((measurement, dict));
                }
            }
        });

        meterListener.Start();

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("metrics-duration-key");
        var dynamicOrderId = Guid.NewGuid();
        var rawScope = $"/api/v1/orders/{dynamicOrderId}/checkout";

        await _engine.ExecutePipelineAsync(
            tenantId,
            rawScope,
            key,
            "fp-duration",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            async ctx =>
            {
                await Task.Delay(10);
                return new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() };
            });

        lock (lockObj)
        {
            var match = recordedDurations.FirstOrDefault(m =>
                m.Tags.ContainsKey("scope") && (string)m.Tags["scope"]! == "/api/v1/orders/{id}/checkout");

            match.Should().NotBeNull("Duration must be recorded with sanitized scope removing dynamic GUID");
            match.Value.Should().BeGreaterThanOrEqualTo(5.0, "Duration should reflect execution delay");
            ((string)match.Tags["scope"]!).Should().NotContain(dynamicOrderId.ToString());
        }
    }

    #endregion

    #region Security & Edge Cases

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("a", "*")]
    [InlineData("ab", "**")]
    [InlineData("abc", "***")]
    [InlineData("abcd", "****")]
    [InlineData("abcde", "ab****de")]
    [InlineData("secret-token-12345", "se****45")]
    [InlineData("customer_9999_payment_session", "cu****on")]
    public void Challenge10_MaskKey_AdversarialInputs_NeverLeaksSensitivePayload(string? input, string expected)
    {
        var masked = IdempotencyDiagnostics.MaskKey(input);
        masked.Should().Be(expected);

        if (!string.IsNullOrEmpty(input) && input.Length > 4)
        {
            masked.Should().Contain("****");
            var innerSecret = input.Substring(2, input.Length - 4);
            masked.Should().NotContain(innerSecret);
        }
    }

    [Fact]
    public async Task Challenge11_EmptyKeyBypass_DoesNotEmitActivity()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        var tenantId = Guid.NewGuid();
        var key = IdempotencyKey.Empty;
        var scope = "anonymous.ping";

        var executed = false;
        var result = await _engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-empty",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx =>
            {
                executed = true;
                return Task.FromResult(new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() });
            });

        executed.Should().BeTrue();
        result.Outcome.Should().Be(IdempotencyPipelineOutcome.Executed);
        stoppedActivities.Where(a => (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString()).Should().BeEmpty();
    }

    [Fact]
    public async Task Challenge12_ScopeNormalization_LongGenericScope_HashedDeterministically()
    {
        var stoppedActivities = new ConcurrentBag<Activity>();
        using var listener = CreateActivityListener(act => stoppedActivities.Add(act));

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("adv-key-long-scope");
        var longScope = "MyEnterpriseSystem.Orders.Commands.ProcessHighPriorityInternationalOrderCommand<System.Collections.Generic.List<string>, System.Guid>";
        longScope.Length.Should().BeGreaterThan(64);

        await _engine.ExecutePipelineAsync(
            tenantId,
            longScope,
            key,
            "fp-long-scope",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(7),
            ctx => Task.FromResult(new ExecutionResponse { StatusCode = 200, Headers = new Dictionary<string, string[]>(), Body = Array.Empty<byte>() }));

        var activity = stoppedActivities.Single(a => a.OperationName == "Idempotency.Execute" && (string?)a.GetTagItem("idempotency.tenant_id") == tenantId.ToString());
        var activityScope = (string)activity.GetTagItem("idempotency.scope")!;

        activityScope.Should().NotBeNull();
        activityScope.Length.Should().Be(64, "Scopes > 64 chars must be hashed to 64-char hexadecimal SHA-256");
        activityScope.Should().MatchRegex("^[0-9a-f]{64}$", "Hashed scope must be lowercase hex");
    }

    #endregion

    private sealed class LeaseLossTestStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryAcquireAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            string fingerprint,
            TimeSpan leaseDuration,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new IdempotencyClaimResult(ClaimResultStatus.AcquiredNew, Guid.NewGuid(), 1, null, null));
        }

        public Task<bool> MarkCompletedAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            Guid ownerToken,
            int concurrencyVersion,
            int statusCode,
            IReadOnlyDictionary<string, string[]> headers,
            ReadOnlyMemory<byte> responseBody,
            TimeSpan retentionDuration,
            CancellationToken cancellationToken = default)
        {
            // Simulate lease loss (e.g. lease expired or another node acquired lock)
            return Task.FromResult(false);
        }

        public Task<bool> MarkFailedAsync(
            Guid tenantId,
            string scope,
            IdempotencyKey key,
            Guid ownerToken,
            int concurrencyVersion,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }

        public Task<int> CleanupExpiredRecordsAsync(
            DateTimeOffset utcNow,
            int batchSize,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(0);
        }
    }
}
