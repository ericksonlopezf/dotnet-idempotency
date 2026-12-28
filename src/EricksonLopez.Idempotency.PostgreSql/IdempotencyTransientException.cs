// Copyright © Erickson Lopez. MIT License.
using System;
using EricksonLopez.Idempotency.Exceptions;

namespace EricksonLopez.Idempotency.PostgreSql;

/// <summary>
/// Represents the exception thrown when a transient, retryable PostgreSQL error (such as a 40P01 deadlock) occurs.
/// </summary>
public class IdempotencyTransientException : EricksonLopez.Idempotency.Exceptions.IdempotencyTransientException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyTransientException"/> class.
    /// </summary>
    public IdempotencyTransientException() { }

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyTransientException"/> class with a specified message.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    public IdempotencyTransientException(string message) : base(message) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="IdempotencyTransientException"/> class with a specified message and inner exception.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The inner exception that caused this exception.</param>
    public IdempotencyTransientException(string message, Exception innerException) : base(message, innerException) { }
}
