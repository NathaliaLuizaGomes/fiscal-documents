namespace FiscalDocuments.Application.Common.Errors;

public enum ApplicationError
{
    InvalidInput,
    EmptyDocument,
    DocumentTooLarge,
    InvalidXml,
    UnsupportedDocumentType,
    DocumentNotFound,
    FiscalIdentityConflict,
    ConcurrencyConflict,
    UnauthorizedAdministrativeOperation,
    TimestampNotIncreasing
}

public interface IApplicationResult
{
    bool IsSuccess { get; }
}

public sealed class ApplicationResult<T> : IApplicationResult
{
    private readonly T? value;

    private ApplicationResult(T value)
    {
        this.value = value;
        IsSuccess = true;
    }

    private ApplicationResult(ApplicationError error)
    {
        Error = error;
    }

    public bool IsSuccess { get; }

    public ApplicationError? Error { get; }

    public T Value => IsSuccess
        ? value!
        : throw new InvalidOperationException("The result has no value.");

    public static ApplicationResult<T> Success(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new ApplicationResult<T>(value);
    }

    public static ApplicationResult<T> Failure(ApplicationError error)
    {
        if (!Enum.IsDefined(error))
        {
            throw new ArgumentOutOfRangeException(nameof(error));
        }

        return new ApplicationResult<T>(error);
    }
}
