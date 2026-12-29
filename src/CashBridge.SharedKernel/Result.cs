namespace CashBridge.SharedKernel;

/// <summary>The outcome of an operation that may be refused for an expected reason.</summary>
public class Result
{
    private readonly Error? _error;

    private protected Result(Error? error) => _error = error;

    public static Result Success { get; } = new(null);

    public bool IsSuccess => _error is null;

    public Error Error => _error ?? throw new InvalidOperationException("A successful result has no error.");

    public static implicit operator Result(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return new Result(error);
    }
}

/// <summary>The outcome of an operation that returns a value or is refused for an expected reason.</summary>
public sealed class Result<T> : Result
    where T : notnull
{
    private readonly T? _value;

    private Result(T? value, Error? error)
        : base(error) => _value = value;

    public T Value => IsSuccess
        ? _value!
        : throw new InvalidOperationException($"A failed result has no value. Error code: {Error.Code}.");

    public static implicit operator Result<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);

        return new Result<T>(value, null);
    }

    public static implicit operator Result<T>(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return new Result<T>(default, error);
    }
}
