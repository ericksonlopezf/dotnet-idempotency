// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.Exceptions;
using EricksonLopez.Idempotency.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// Unit and integration test hardening verifying metric counters for lease loss and store outages (FINDING-TEST-002, MUT-002).
/// </summary>
public sealed class LeaseLossAndOutageMetricsTests
{
    [Fact]
    public void RecordLeaseLoss_HighCardinalityScope_EmitsCounterWithSanitizedTag()
    {
        var measurements = new ConcurrentBag<(string InstrumentName, long Value, Dictionary<string, object?> Tags)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == IdempotencyDiagnostics.ServiceName && instrument.Name == "idempotency.lease_loss")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kvp in tags)
            {
                dict[kvp.Key] = kvp.Value;
            }
            measurements.Add((instrument.Name, value, dict));
        });
        meterListener.Start();

        var dynamicScope = "/orders/999/items/c9b0e271-9686-4f76-8806-a70c39fbeaa7";
        IdempotencyDiagnostics.RecordLeaseLoss(dynamicScope);

        measurements.Should().Contain(m =>
            m.InstrumentName == "idempotency.lease_loss" &&
            m.Value == 1 &&
            (string)m.Tags["scope"]! == "/orders/{id}/items/{id}");
    }

    [Fact]
    public void RecordStoreOutage_HighCardinalityScope_EmitsCounterWithSanitizedTag()
    {
        var measurements = new ConcurrentBag<(string InstrumentName, long Value, Dictionary<string, object?> Tags)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == IdempotencyDiagnostics.ServiceName && instrument.Name == "idempotency.store_outage")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kvp in tags)
            {
                dict[kvp.Key] = kvp.Value;
            }
            measurements.Add((instrument.Name, value, dict));
        });
        meterListener.Start();

        var dynamicScope = "/payments/42";
        IdempotencyDiagnostics.RecordStoreOutage(dynamicScope);

        measurements.Should().Contain(m =>
            m.InstrumentName == "idempotency.store_outage" &&
            m.Value == 1 &&
            (string)m.Tags["scope"]! == "/payments/{id}");
    }

    [Fact]
    public async Task Engine_WhenLeaseLostOnCompletion_IncrementsLeaseLossMetricCounter()
    {
        var measurements = new ConcurrentBag<(string InstrumentName, long Value, Dictionary<string, object?> Tags)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == IdempotencyDiagnostics.ServiceName && instrument.Name == "idempotency.lease_loss")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var kvp in tags)
            {
                dict[kvp.Key] = kvp.Value;
            }
            measurements.Add((instrument.Name, value, dict));
        });
        meterListener.Start();

        var store = new LeaseLossFailingStore();
        var options = new IdempotencyOptions();
        var policy = new DefaultIdempotencyPolicy(options);
        var serializer = new SystemTextJsonIdempotencySerializer();
        var accessor = new AsyncLocalIdempotencyContextAccessor();
        var engine = new IdempotencyEngine(store, policy, serializer, accessor, NullLogger<IdempotencyEngine>.Instance);

        var tenantId = Guid.NewGuid();
        var key = new IdempotencyKey("k-loss-metric");
        var scope = "/api/v1/orders";

        var act = () => engine.ExecutePipelineAsync(
            tenantId,
            scope,
            key,
            "fp-123",
            TimeSpan.FromSeconds(30),
            TimeSpan.FromDays(1),
            async ctx => new ExecutionResponse(200, ExecutionResponse.EmptyHeaders, ReadOnlyMemory<byte>.Empty),
            CancellationToken.None);

        await act.Should().ThrowAsync<IdempotencyLeaseExpiredException>();

        measurements.Should().Contain(m =>
            m.InstrumentName == "idempotency.lease_loss" &&
            m.Value == 1 &&
            (string)m.Tags["scope"]! == "/api/v1/orders");
    }

    private sealed class LeaseLossFailingStore : IIdempotencyStore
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
            return Task.FromResult(new IdempotencyClaimResult(
                ClaimResultStatus.AcquiredNew,
                Guid.NewGuid(),
                1,
                null,
                null));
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
            // Simulate lease loss by returning false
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

        public Task<int> CleanupExpiredRecordsAsync(DateTimeOffset utcNow, int batchSize, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(0);
        }
    }
}
