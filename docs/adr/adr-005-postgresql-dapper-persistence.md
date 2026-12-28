# ADR-005: PostgreSQL Pure ADO.NET Persistence (Superseding Early Dapper Prototype)

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

## Status
Accepted (Updated for Pure ADO.NET Native AOT Implementation)

## Date
2026-09-04

## Context
High-throughput idempotency stores require maximum execution plan predictability, atomic concurrency statements (`ON CONFLICT DO NOTHING`, `RETURNING`), and zero runtime reflection overhead for Native AOT. Although Dapper was initially evaluated during early prototyping, reflection-based materializers conflict with strict Native AOT trimming (`IsAotCompatible=true`).

## Decision
Implement `PostgreSqlIdempotencyStore` (and all sibling relational providers) using static raw parameterized SQL queries and Pure ADO.NET (`DbCommand` / `DbDataReader`) over `NpgsqlDataSource` without Dapper or Entity Framework Core.

## Consequences
- **Positive**: Maximum throughput, zero micro-ORM reflection overhead, and sub-millisecond query execution.
- **Positive**: Full Native AOT and trimming compatibility (`PublishAot=true`) with zero dynamic code generation.
