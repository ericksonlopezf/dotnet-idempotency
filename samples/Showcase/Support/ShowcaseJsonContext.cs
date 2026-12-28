// Copyright © Erickson Lopez. MIT License.
using System;
using System.Text.Json.Serialization;
using EricksonLopez.Idempotency.Showcase.Levels;

namespace EricksonLopez.Idempotency.Showcase.Support;

public sealed record AotInvoiceReceipt(
    string ReceiptId,
    decimal Amount,
    string Currency,
    DateTimeOffset ProcessedAtUtc);

public sealed record AotPaymentConfirmation(string ConfirmationId, string Status);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AotInvoiceReceipt))]
[JsonSerializable(typeof(AotPaymentConfirmation))]
[JsonSerializable(typeof(Level8Customization.CustomSampleData))]
internal sealed partial class ShowcaseJsonContext : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Level8Customization.CustomSampleData))]
internal sealed partial class ShowcasePrettyJsonContext : JsonSerializerContext
{
}
