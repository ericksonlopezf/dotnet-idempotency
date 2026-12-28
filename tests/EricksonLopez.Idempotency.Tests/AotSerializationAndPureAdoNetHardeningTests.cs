// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Text.Json;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using Xunit;

namespace EricksonLopez.Idempotency.Tests;

/// <summary>
/// Hardening tests asserting Native AOT source-generated serialization and Pure ADO.NET invariants (FINDING-TEST-005, MUT-004).
/// </summary>
public sealed class AotSerializationAndPureAdoNetHardeningTests
{
    [Fact]
    public void IdempotencyJsonContext_SerializesProblemDetails_WithoutReflection()
    {
        var problem = new IdempotencyProblemDetails(
            "https://tools.ietf.org/html/rfc9110#section-15.5.10",
            "Idempotency Conflict",
            409,
            "An identical operation is currently in-flight.");

        var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
        bytes.Should().NotBeNull();
        bytes.Length.Should().BeGreaterThan(0);

        var deserialized = JsonSerializer.Deserialize(bytes, IdempotencyJsonContext.Default.IdempotencyProblemDetails);
        deserialized.Should().NotBeNull();
        deserialized!.Status.Should().Be(409);
        deserialized.Title.Should().Be("Idempotency Conflict");
        deserialized.Detail.Should().Contain("in-flight");
    }

    [Fact]
    public void SystemTextJsonSerializer_PrimitiveAndDomainObjects_RoundtripsSuccessfully()
    {
        var serializer = new SystemTextJsonIdempotencySerializer();

        // 1. Primitive string
        var str = "test-payload-string";
        var strBytes = serializer.Serialize(str);
        var deserializedStr = serializer.Deserialize<string>(strBytes);
        deserializedStr.Should().Be(str);

        // 2. Guid
        var id = Guid.NewGuid();
        var idBytes = serializer.Serialize(id);
        var deserializedId = serializer.Deserialize<Guid>(idBytes);
        deserializedId.Should().Be(id);

        // 3. Integer
        var number = 1337;
        var numBytes = serializer.Serialize(number);
        var deserializedNum = serializer.Deserialize<int>(numBytes);
        deserializedNum.Should().Be(number);
    }

    [Fact]
    public void ExecutionResponse_EmptyHeaders_IsSharedReadOnlySingleton()
    {
        ExecutionResponse.EmptyHeaders.Should().NotBeNull();
        ExecutionResponse.EmptyHeaders.Count.Should().Be(0);

        var resp1 = new ExecutionResponse(200);
        var resp2 = new ExecutionResponse(204);

        resp1.Headers.Should().BeSameAs(ExecutionResponse.EmptyHeaders);
        resp2.Headers.Should().BeSameAs(ExecutionResponse.EmptyHeaders);
    }
}
