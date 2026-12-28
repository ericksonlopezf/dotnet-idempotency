# ADR-009: Mediator Pipeline Integration via IPipelineBehavior

// Copyright © Erickson Lopez. MIT License.  
Author: Erickson Lopez (<ericksonlopezf@gmail.com>)

## Status
Accepted

## Date
2026-09-04

## Context
Application layers using `EricksonLopez.Mediator` require command interception based on strongly-typed marker interfaces without modifying command handlers.

## Decision
Provide `IdempotencyPipelineBehavior<TRequest, TResponse>` (`public sealed class`, registered as `Scoped`, with `where TRequest : notnull` and zero-allocation `where TNext : struct, INext<TResponse>` Mediator continuations) intercepting requests that implement `IIdempotentRequest` within an optional package `EricksonLopez.Idempotency.Mediator`.

## Consequences
- **Positive**: Zero coupling in `EricksonLopez.Idempotency.Core` to Mediator or MediatR.
- **Positive**: Handler logic remains purely focused on domain use-case execution.
