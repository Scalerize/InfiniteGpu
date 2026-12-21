namespace InfiniteGPU.Backend.Features.Finance.Application;

public enum FinanceFailure { Invalid, Conflict, Unavailable }

public sealed record FinanceResult<T>(T? Value, FinanceFailure Failure = FinanceFailure.Invalid, string? Error = null)
    where T : class
{
    public static implicit operator FinanceResult<T>(T value) => new(value);
    public static FinanceResult<T> Invalid(string message) => new(null, FinanceFailure.Invalid, message);
    public static FinanceResult<T> Conflict(string message) => new(null, FinanceFailure.Conflict, message);
    public static FinanceResult<T> Unavailable() =>
        new(null, FinanceFailure.Unavailable, "Payments are currently unavailable. Try again later.");
}
