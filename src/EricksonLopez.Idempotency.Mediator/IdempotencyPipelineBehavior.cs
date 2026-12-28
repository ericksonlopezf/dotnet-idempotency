// Copyright © Erickson Lopez. MIT License.
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EricksonLopez.Idempotency.Mediator;

/// <summary>
/// Provides a pipeline behavior for <see cref="EricksonLopez.Mediator"/> that enforces idempotency semantics
/// on commands implementing <see cref="IIdempotentRequest"/> by delegating execution, state machine transitions,
/// locking, and replay handling to <see cref="IdempotencyEngine"/>.
/// </summary>
/// <typeparam name="TRequest">The type of request being handled.</typeparam>
/// <typeparam name="TResponse">The type of response yielded by the pipeline.</typeparam>
public sealed class IdempotencyPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
{
    private static readonly string _legacyClrDefaultScope = typeof(TRequest).FullName ?? typeof(TRequest).Name;
    private static readonly string _versionInvariantDefaultScope = BuildVersionInvariantTypeName(typeof(TRequest));

    private readonly IdempotencyEngine _engine;
    private readonly IIdempotencySerializer _serializer;
    private readonly IIdempotencyFingerprintGenerator _fingerprintGenerator;
    private readonly IdempotencyOptions? _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyPipelineBehavior{TRequest, TResponse}"/> class with the specified engine, serializer, and optional dependencies.
    /// </summary>
    /// <param name="engine">The core idempotency engine.</param>
    /// <param name="serializer">The serializer used for payload and response serialization.</param>
    /// <param name="fingerprintGenerator">The optional fingerprint generator SPI.</param>
    /// <param name="store">The optional persistence store.</param>
    /// <param name="policy">The optional evaluation policy.</param>
    /// <param name="contextAccessor">The optional context accessor.</param>
    /// <param name="optionsAccessor">The optional idempotency options accessor.</param>
    /// <exception cref="ArgumentNullException"><paramref name="engine"/> or <paramref name="serializer"/> is <see langword="null"/>.</exception>
    [ActivatorUtilitiesConstructor]
    public IdempotencyPipelineBehavior(
        IdempotencyEngine engine,
        IIdempotencySerializer serializer,
        IIdempotencyFingerprintGenerator? fingerprintGenerator = null,
        IIdempotencyStore? store = null,
        IIdempotencyPolicy? policy = null,
        IIdempotencyContextAccessor? contextAccessor = null,
        IOptions<IdempotencyOptions>? optionsAccessor = null)
    {
        _ = store;
        _ = policy;
        _ = contextAccessor;
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
        _fingerprintGenerator = fingerprintGenerator ?? new IdempotencyFingerprintHasher();
        _options = optionsAccessor?.Value;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyPipelineBehavior{TRequest, TResponse}"/> class with the specified store, serializer, policy, and optional context accessor.
    /// </summary>
    /// <param name="store">The persistence store for recording idempotency state.</param>
    /// <param name="serializer">The serializer used for response caching.</param>
    /// <param name="policy">The evaluation policy determining lease and retention rules.</param>
    /// <param name="contextAccessor">The optional idempotency ambient execution context accessor.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/>, <paramref name="serializer"/>, or <paramref name="policy"/> is <see langword="null"/>.</exception>
    public IdempotencyPipelineBehavior(
        IIdempotencyStore store,
        IIdempotencySerializer serializer,
        IIdempotencyPolicy policy,
        IIdempotencyContextAccessor? contextAccessor = null)
        : this(
            new IdempotencyEngine(
                store,
                policy,
                serializer,
                contextAccessor ?? new AsyncLocalIdempotencyContextAccessor(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<IdempotencyEngine>.Instance),
            serializer,
            new IdempotencyFingerprintHasher())
    {
    }

    /// <summary>
    /// Intercepts the Mediator request and enforces idempotency when <typeparamref name="TRequest"/> implements
    /// <see cref="IIdempotentRequest"/> with a non-empty <see cref="IIdempotentRequest.IdempotencyKey"/>.
    /// </summary>
    /// <typeparam name="TNext">The value-type continuation struct representing the next step in the Mediator pipeline.</typeparam>
    /// <param name="request">The incoming Mediator request instance.</param>
    /// <param name="next">The continuation representing the remaining behaviors and request handler.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests during the asynchronous operation.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the freshly computed or replayed <typeparamref name="TResponse"/>.
    /// </returns>
    /// <exception cref="InvalidOperationException"><see cref="IIdempotentRequest.TenantId"/> is <see cref="Guid.Empty"/> when <see cref="IdempotencyOptions.AllowEmptyTenant"/> is <see langword="false"/>.</exception>
    public async ValueTask<TResponse> Handle<TNext>(TRequest request, TNext next, CancellationToken cancellationToken)
        where TNext : struct, INext<TResponse>
    {
        if (_options is { Enabled: false })
        {
            return await next.InvokeAsync().ConfigureAwait(false);
        }

        if (request is not IIdempotentRequest idempotentRequest)
        {
            return await next.InvokeAsync().ConfigureAwait(false);
        }

        if (idempotentRequest.IdempotencyKey.IsEmpty)
        {
            return await next.InvokeAsync().ConfigureAwait(false);
        }

        var tenantId = idempotentRequest.TenantId;
        if (tenantId == Guid.Empty && _options is { AllowEmptyTenant: false })
        {
            throw new InvalidOperationException(
                $"TenantId cannot be Guid.Empty for idempotent request '{typeof(TRequest).Name}' when IdempotencyOptions.AllowEmptyTenant is false.");
        }

        var defaultScope = _options is { UseVersionInvariantGenericRequestScopes: true }
            ? _versionInvariantDefaultScope
            : _legacyClrDefaultScope;
        var rawScope = !string.IsNullOrWhiteSpace(idempotentRequest.Scope)
            ? idempotentRequest.Scope
            : defaultScope;
        var scope = ScopeHasher.Normalize(rawScope);
        var payloadBytes = _serializer.Serialize(request);
        var subject = idempotentRequest.AuthenticatedSubject;
        var fingerprint = _fingerprintGenerator.GenerateFingerprint(typeof(TRequest).Name, scope, tenantId.ToString(), subject, payloadBytes);

        return await _engine.ExecuteAsync(
            tenantId,
            scope,
            idempotentRequest.IdempotencyKey,
            fingerprint,
            async _ => await next.InvokeAsync().ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildVersionInvariantTypeName(Type type)
    {
        var sb = new StringBuilder();
        AppendVersionInvariantTypeName(sb, type);
        return sb.ToString();
    }

    private static void AppendVersionInvariantTypeName(StringBuilder sb, Type type)
    {
        if (type.IsArray)
        {
            AppendVersionInvariantTypeName(sb, type.GetElementType()!);
            sb.Append('[');
            var rank = type.GetArrayRank();
            for (var r = 1; r < rank; r++)
            {
                sb.Append(',');
            }
            sb.Append(']');
            return;
        }

        if (type.IsByRef)
        {
            AppendVersionInvariantTypeName(sb, type.GetElementType()!);
            sb.Append('&');
            return;
        }

        if (type.IsPointer)
        {
            AppendVersionInvariantTypeName(sb, type.GetElementType()!);
            sb.Append('*');
            return;
        }

        if (!string.IsNullOrEmpty(type.Namespace))
        {
            sb.Append(type.Namespace).Append('.');
        }

        if (!type.IsGenericType && type.DeclaringType is null)
        {
            sb.Append(type.Name);
            return;
        }

        var chain = new System.Collections.Generic.List<Type>(4);
        for (var current = type; current is not null; current = current.DeclaringType)
        {
            chain.Add(current);
        }
        chain.Reverse();

        var allArgs = type.GetGenericArguments();
        var consumedArgs = 0;

        for (var c = 0; c < chain.Count; c++)
        {
            if (c > 0)
            {
                sb.Append('+');
            }

            var part = chain[c];
            var totalPartArgs = part.GetGenericArguments().Length;
            var ownArity = totalPartArgs - consumedArgs;
            var backtickIdx = part.Name.IndexOf('`');
            sb.Append(backtickIdx > 0 ? part.Name.AsSpan(0, backtickIdx) : part.Name.AsSpan());

            if (ownArity > 0)
            {
                sb.Append('<');
                for (var i = 0; i < ownArity; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }
                    AppendVersionInvariantTypeName(sb, allArgs[consumedArgs + i]);
                }
                sb.Append('>');
                consumedArgs += ownArity;
            }
        }
    }
}
