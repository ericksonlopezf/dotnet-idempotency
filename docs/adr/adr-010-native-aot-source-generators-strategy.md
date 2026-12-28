# ADR-010: Native AOT & System.Text.Json Source Generator Strategy

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

## Status
Accepted

## Date
2026-09-04

## Context
Reflection-heavy serializers break trimming and Native AOT compilation, causing runtime exceptions when deployed as standalone AOT binaries.

## Decision
Enforce `IsAotCompatible=true` and `EnableTrimAnalyzer=true` across 12 of the 13 distributable packages (`EricksonLopez.Idempotency.Oracle` explicitly sets `IsAotCompatible=false` because `Oracle.ManagedDataAccess.Core` relies on runtime reflection). Use `System.Text.Json` with source-generated `IdempotencyJsonContext` (and `RedisIdempotencyJsonContext`) for internal DTOs and problem details, and expose `IdempotencyOptions.JsonTypeInfoResolvers` plus `ResultJsonTypeInfoResolver` for reflection-free consumer payload serialization.

## Consequences
- **Positive**: Verified Native AOT compatibility (`PublishAot=true`), zero trimming warnings, instantaneous application startup, and reduced memory footprints across all AOT-supported packages.
- **Negative**: Consumer types serialized through generic contracts must register a `[JsonSerializable]` `JsonSerializerContext` in `IdempotencyOptions.JsonTypeInfoResolvers` when publishing with `PublishAot=true`.
