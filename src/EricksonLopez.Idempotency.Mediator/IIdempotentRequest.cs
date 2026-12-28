// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Idempotency.Mediator;

/// <summary>
/// Defines a contract for requests in the Mediator pipeline that require deterministic idempotency enforcement.
/// </summary>
public interface IIdempotentRequest
{
    /// <summary>
    /// Gets the unique idempotency key associated with this request.
    /// </summary>
    IdempotencyKey IdempotencyKey { get; }

    /// <summary>
    /// Gets the tenant identifier for this request.
    /// </summary>
    /// <remarks>
    /// In multi-tenant systems, this returns the current tenant's <see cref="Guid"/>.
    /// In single-tenant systems, returns <see cref="Guid.Empty"/>.
    /// The tenant identifier is included in the idempotency composite key <c>(TenantId, Scope, Key)</c>
    /// to guarantee per-tenant isolation of idempotency records.
    /// </remarks>
    Guid TenantId { get; }

    /// <summary>
    /// Gets the authenticated subject or user identifier for this request, if any.
    /// Enables strict user-level cryptographic partitioning and cross-user replay prevention.
    /// </summary>
    string? AuthenticatedSubject => null;

    /// <summary>
    /// Gets the optional custom functional scope identifying this request partition.
    /// If <see langword="null"/> or unassigned, the scope defaults to the command type's full name.
    /// </summary>
    string? Scope => null;
}
