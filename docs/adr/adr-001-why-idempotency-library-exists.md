# ADR-001: Creation of EricksonLopez.Idempotency Framework

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

## Status
Accepted

## Date
2026-09-04

## Context
In distributed microservices and HTTP APIs, network dropped connections and retries cause duplicate execution of side-effecting operations (such as payments or order creation). Existing solutions either rely on in-memory caches, generic Redis distributed locks that do not store responses, or tightly coupled ASP.NET filters without Native AOT support.

## Decision
Create `EricksonLopez.Idempotency` as an independent, Native AOT-first, Pure ADO.NET and Redis Lua powered idempotency framework adhering strictly to Clean Architecture and DDD principles.

## Consequences
- **Positive**: Effectively-once execution semantics within a shared ACID transaction and retention window (and at-most-once side effects for guarded operations) across distributed nodes.
- **Positive**: Native AOT trimming compatibility and zero reflection overhead across 12 of 13 packages (with Oracle explicitly excluded due to upstream ODP.NET driver reflection).
- **Negative**: Adds a storage overhead for caching completed response payloads.
