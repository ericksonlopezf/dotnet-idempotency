// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Text;
using AwesomeAssertions;

namespace EricksonLopez.Idempotency.Auditing.Reproductions.Performance;

/// <summary>
/// Telemetry cardinality bound and deterministic hashing/normalization verification harness.
/// </summary>
public static class PerformanceAndCardinalityHarness
{
    public static void RunAll()
    {
        VerifyScopeSanitizationBoundsCardinality();
        VerifyScopeHasherIdempotenceAndLengthBound();
        VerifyLengthPrefixedFingerprintDisjointness();
    }

    private static void VerifyScopeSanitizationBoundsCardinality()
    {
        const string isolatedRoutePrefix = "/api/v1/cardinality-harness-orders/";
        var observedScopes = new HashSet<string>(StringComparer.Ordinal);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == IdempotencyDiagnostics.ServiceName && instrument.Name == "idempotency.requests")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "scope" &&
                    tag.Value is string s &&
                    s.StartsWith(isolatedRoutePrefix, StringComparison.Ordinal))
                {
                    observedScopes.Add(s);
                }
            }
        });
        listener.Start();

        for (var i = 0; i < 200; i++)
        {
            IdempotencyDiagnostics.RecordRequest($"{isolatedRoutePrefix}{Guid.NewGuid():D}/items/{i + 100}");
        }

        observedScopes.Count.Should().Be(1, "200 dynamic GUID and integer route URLs must collapse to a single bounded metric tag");
    }

    private static void VerifyScopeHasherIdempotenceAndLengthBound()
    {
        var longScope = "/api/v1/enterprise/tenants/organizations/departments/settlements/batches/execute";
        var normalized = ScopeHasher.Normalize(longScope);
        normalized.Length.Should().Be(64);
        ScopeHasher.Normalize(normalized).Should().Be(normalized);
    }

    private static void VerifyLengthPrefixedFingerprintDisjointness()
    {
        var payload = Encoding.UTF8.GetBytes("{\"amount\":100}");
        var fp1 = IdempotencyFingerprintHasher.Compute("POST:a", "b", "t1", "u1", payload);
        var fp2 = IdempotencyFingerprintHasher.Compute("POST", "a:b", "t1", "u1", payload);
        var fpNull = IdempotencyFingerprintHasher.Compute("POST", "orders", "t1", null, payload);
        var fpEmpty = IdempotencyFingerprintHasher.Compute("POST", "orders", "t1", string.Empty, payload);

        fp1.Should().NotBe(fp2);
        fpNull.Should().NotBe(fpEmpty);
    }
}
