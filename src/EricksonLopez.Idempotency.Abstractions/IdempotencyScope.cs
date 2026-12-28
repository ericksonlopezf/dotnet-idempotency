// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics.CodeAnalysis;

namespace EricksonLopez.Idempotency;

/// <summary>
/// Represents the logical partition or functional boundary of an idempotent operation (e.g. endpoint route or command type).
/// </summary>
/// <remarks>
/// This type encapsulates a non-empty scope string of up to 64 characters.
/// Comparison and value equality are both performed using <see cref="StringComparison.Ordinal"/> rules.
/// An uninitialized <see langword="default"/>(<see cref="IdempotencyScope"/>) instance equals <see cref="Empty"/>,
/// has <see cref="IsEmpty"/> equal to <see langword="true"/>, and exposes an empty <see cref="Value"/>.
/// </remarks>
public readonly record struct IdempotencyScope : IEquatable<IdempotencyScope>, IComparable<IdempotencyScope>, IComparable
{
    private readonly string? _value;

    /// <summary>
    /// Represents an empty or uninitialized idempotency scope.
    /// </summary>
    public static readonly IdempotencyScope Empty;

    /// <summary>
    /// Gets the default fallback scope used when no specific scope is supplied.
    /// </summary>
    public static readonly IdempotencyScope Default = new("default");

    /// <summary>
    /// Gets the underlying string value representing the scope, or an empty string if uninitialized.
    /// </summary>
    public string Value => _value ?? string.Empty;

    /// <summary>
    /// Gets a value indicating whether this idempotency scope is empty or uninitialized.
    /// </summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(_value);

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyScope"/> struct.
    /// </summary>
    /// <param name="value">The scope string identifying the functional partition.</param>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/>, empty, white-space, or contains control characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> exceeds 64 characters.</exception>
    public IdempotencyScope(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Idempotency scope cannot exceed 64 characters.");
        }
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException("Idempotency scope cannot contain ASCII or Unicode control characters.", nameof(value));
            }
        }
        _value = value;
    }

    /// <summary>
    /// Validates and wraps a bounded scope string (&lt;= 64 characters, non-whitespace, no control characters).
    /// </summary>
    /// <param name="value">Scope identifier (1..64 characters without ASCII/Unicode control characters).</param>
    /// <returns>A validated <see cref="IdempotencyScope"/> value object.</returns>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/>, empty, white-space, or contains control characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> exceeds 64 characters.</exception>
    public static IdempotencyScope Create(string value) => new(value);

    /// <summary>
    /// Creates a new <see cref="IdempotencyScope"/> instance, deterministically normalizing the input value if it exceeds 64 characters.
    /// </summary>
    /// <param name="value">The raw scope string.</param>
    /// <returns>A normalized <see cref="IdempotencyScope"/> whose length is guaranteed to be 64 characters or fewer.</returns>
    public static IdempotencyScope CreateNormalized(string value) => new(ScopeHasher.Normalize(value));

    /// <summary>
    /// Attempts to parse a string into an <see cref="IdempotencyScope"/>.
    /// </summary>
    /// <param name="candidate">The string candidate to parse.</param>
    /// <param name="scope">When this method returns, contains the parsed <see cref="IdempotencyScope"/> if valid; otherwise, <see cref="Empty"/>.</param>
    /// <returns><see langword="true"/> if parsing succeeded; otherwise, <see langword="false"/>.</returns>
    public static bool TryParse([NotNullWhen(true)] string? candidate, out IdempotencyScope scope)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 64)
        {
            scope = default;
            return false;
        }

        foreach (var ch in candidate)
        {
            if (char.IsControl(ch))
            {
                scope = default;
                return false;
            }
        }

        scope = new IdempotencyScope(candidate);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Value;

    /// <inheritdoc />
    public int CompareTo(IdempotencyScope other) => string.Compare(Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="obj"/> is not of type <see cref="IdempotencyScope"/>.</exception>
    public int CompareTo(object? obj)
    {
        if (obj is null) return 1;
        if (obj is IdempotencyScope other) return CompareTo(other);
        throw new ArgumentException("Object must be of type IdempotencyScope", nameof(obj));
    }

    /// <summary>
    /// Determines whether a specified <see cref="IdempotencyScope"/> is less than another specified <see cref="IdempotencyScope"/>.
    /// </summary>
    /// <param name="left">The first <see cref="IdempotencyScope"/> to compare.</param>
    /// <param name="right">The second <see cref="IdempotencyScope"/> to compare.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> is less than <paramref name="right"/>; otherwise, <see langword="false"/>.</returns>
    public static bool operator <(IdempotencyScope left, IdempotencyScope right) => left.CompareTo(right) < 0;

    /// <summary>
    /// Determines whether a specified <see cref="IdempotencyScope"/> is less than or equal to another specified <see cref="IdempotencyScope"/>.
    /// </summary>
    /// <param name="left">The first <see cref="IdempotencyScope"/> to compare.</param>
    /// <param name="right">The second <see cref="IdempotencyScope"/> to compare.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> is less than or equal to <paramref name="right"/>; otherwise, <see langword="false"/>.</returns>
    public static bool operator <=(IdempotencyScope left, IdempotencyScope right) => left.CompareTo(right) <= 0;

    /// <summary>
    /// Determines whether a specified <see cref="IdempotencyScope"/> is greater than another specified <see cref="IdempotencyScope"/>.
    /// </summary>
    /// <param name="left">The first <see cref="IdempotencyScope"/> to compare.</param>
    /// <param name="right">The second <see cref="IdempotencyScope"/> to compare.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> is greater than <paramref name="right"/>; otherwise, <see langword="false"/>.</returns>
    public static bool operator >(IdempotencyScope left, IdempotencyScope right) => left.CompareTo(right) > 0;

    /// <summary>
    /// Determines whether a specified <see cref="IdempotencyScope"/> is greater than or equal to another specified <see cref="IdempotencyScope"/>.
    /// </summary>
    /// <param name="left">The first <see cref="IdempotencyScope"/> to compare.</param>
    /// <param name="right">The second <see cref="IdempotencyScope"/> to compare.</param>
    /// <returns><see langword="true"/> if <paramref name="left"/> is greater than or equal to <paramref name="right"/>; otherwise, <see langword="false"/>.</returns>
    public static bool operator >=(IdempotencyScope left, IdempotencyScope right) => left.CompareTo(right) >= 0;

    /// <summary>
    /// Converts an <see cref="IdempotencyScope"/> to its underlying <see cref="string"/> representation.
    /// </summary>
    /// <param name="scope">The <see cref="IdempotencyScope"/> to convert.</param>
    /// <returns>The underlying string representation of the scope.</returns>
    public static implicit operator string(IdempotencyScope scope) => scope.Value;

    /// <summary>
    /// Converts a <see cref="string"/> to an <see cref="IdempotencyScope"/> instance.
    /// </summary>
    /// <param name="value">The string value to convert.</param>
    /// <returns>A new <see cref="IdempotencyScope"/> initialized with the specified value.</returns>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/>, empty, white-space, or contains control characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> exceeds 64 characters.</exception>
    public static explicit operator IdempotencyScope(string value) => new(value);
}
