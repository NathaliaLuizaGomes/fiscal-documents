using FiscalDocuments.Application.Common.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace FiscalDocuments.Api.Errors;

internal static class HttpProblemDetails
{
    public static void Customize(ProblemDetailsContext context)
    {
        var problem = context.ProblemDetails;
        var status = problem.Status ?? context.HttpContext.Response.StatusCode;
        var metadata = ForStatus(status);

        problem.Type ??= "about:blank";
        problem.Status = status;
        problem.Title ??= metadata.Title;
        problem.Detail ??= metadata.Detail;
        problem.Instance ??= context.HttpContext.Request.Path.Value;
        problem.Extensions.TryAdd("code", metadata.Code);
        problem.Extensions.TryAdd("traceId", context.HttpContext.TraceIdentifier);
    }

    public static ProblemDetails ForStatus(
        int statusCode,
        string? instance,
        string traceId)
    {
        var metadata = ForStatus(statusCode);
        var problem = new ProblemDetails
        {
            Type = "about:blank",
            Status = statusCode,
            Title = metadata.Title,
            Detail = metadata.Detail,
            Instance = instance
        };
        problem.Extensions["code"] = metadata.Code;
        problem.Extensions["traceId"] = traceId;
        return problem;
    }

    public static ValidationProblemDetails ForValidation(string? instance, string traceId)
    {
        var problem = new ValidationProblemDetails(
            new Dictionary<string, string[]>
            {
                ["request"] = ["One or more request fields are invalid."]
            })
        {
            Type = "about:blank",
            Status = StatusCodes.Status400BadRequest,
            Title = "Invalid request",
            Detail = "One or more request fields are invalid.",
            Instance = instance
        };
        problem.Extensions["code"] = "invalid_request";
        problem.Extensions["traceId"] = traceId;
        return problem;
    }

    public static ProblemDetails? ForApplicationError(
        ApplicationError error,
        string? instance,
        string traceId)
    {
        var mapping = ApplicationErrorHttpMapper.Map(error);
        if (mapping is null)
        {
            return null;
        }

        var problem = new ProblemDetails
        {
            Type = "about:blank",
            Status = mapping.StatusCode,
            Title = mapping.Title,
            Detail = mapping.Detail,
            Instance = instance
        };
        problem.Extensions["code"] = mapping.Code;
        problem.Extensions["traceId"] = traceId;
        return problem;
    }

    private static HttpStatusMetadata ForStatus(int statusCode) =>
        statusCode switch
        {
            StatusCodes.Status400BadRequest =>
                new("bad_request", "Invalid request", "The request is invalid."),
            StatusCodes.Status401Unauthorized =>
                new("unauthorized", "Authentication required", "Valid authentication is required."),
            StatusCodes.Status403Forbidden =>
                new("forbidden", "Forbidden", "The caller is not authorized to perform this operation."),
            StatusCodes.Status404NotFound =>
                new("not_found", "Not Found", "The requested resource was not found."),
            StatusCodes.Status405MethodNotAllowed =>
                new("method_not_allowed", "Method Not Allowed", "The HTTP method is not supported."),
            StatusCodes.Status409Conflict =>
                new("conflict", "Conflict", "The request conflicts with the current resource state."),
            StatusCodes.Status412PreconditionFailed =>
                new("precondition_failed", "Precondition Failed", "The supplied precondition was not met."),
            StatusCodes.Status413PayloadTooLarge =>
                new("content_too_large", "Content Too Large", "The request content exceeds the permitted limit."),
            StatusCodes.Status415UnsupportedMediaType =>
                new("unsupported_media_type", "Unsupported Media Type", "The request media type is not supported."),
            StatusCodes.Status428PreconditionRequired =>
                new("precondition_required", "Precondition Required", "A required request precondition is missing."),
            StatusCodes.Status500InternalServerError =>
                new("internal_error", "Internal Server Error", "An unexpected error occurred."),
            StatusCodes.Status503ServiceUnavailable =>
                new("service_unavailable", "Service Unavailable", "The service is temporarily unavailable."),
            _ => new("http_error", "Request Failed", "The request could not be completed.")
        };

    private sealed record HttpStatusMetadata(string Code, string Title, string Detail);
}
