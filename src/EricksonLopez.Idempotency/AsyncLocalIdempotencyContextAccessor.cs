// Copyright © Erickson Lopez. MIT License.
using System.Threading;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Provides access to the ambient <see cref="IdempotencyContext"/> flowed across asynchronous execution contexts.
/// </summary>
public sealed class AsyncLocalIdempotencyContextAccessor : IIdempotencyContextAccessor
{
    private static readonly AsyncLocal<IdempotencyContextHolder?> _currentContext = new();

    /// <inheritdoc />
    public IdempotencyContext? IdempotencyContext
    {
        get => _currentContext.Value?.Context;
        set
        {
            if (value is null)
            {
                var holder = _currentContext.Value;
                if (holder is not null)
                {
                    // Clear only the current scope's holder so fire-and-forget child tasks spawned in this scope
                    // cannot observe stale context, without clobbering any ancestor scope's holder.
                    holder.Context = null;
                }

                _currentContext.Value = null;
            }
            else
            {
                // Allocate a fresh holder instance (copy-on-write) so nested or parallel async scopes
                // never overwrite an ancestor or sibling scope's holder.
                _currentContext.Value = new IdempotencyContextHolder { Context = value };
            }
        }
    }

    private sealed class IdempotencyContextHolder
    {
        public IdempotencyContext? Context { get; set; }
    }
}
