using FiscalDocuments.Api.Errors;
using FiscalDocuments.Api.Security;
using FiscalDocuments.Api.Uploads;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Documents.Ingest;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace FiscalDocuments.Api.Controllers;

[ApiController]
[Route("api/v1/fiscal-documents")]
public sealed class FiscalDocumentsController(ISender sender) : ControllerBase
{
    private const string MultipartFormData = "multipart/form-data";
    private const string FileFieldName = "file";

    [HttpPost(Name = "IngestFiscalDocument")]
    [Authorize(Policy = ApiKeyAuthenticationDefaults.IngestPermission)]
    [DisableFormValueModelBinding]
    [Consumes(MultipartFormData)]
    [ProducesResponseType(typeof(FiscalDocumentIngestionResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(FiscalDocumentIngestionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Ingest(CancellationToken cancellationToken)
    {
        ConfigureRequestBodyLimit();
        if (Request.ContentLength > FiscalDocumentUploadLimits.MaximumRequestBytes)
        {
            return HttpProblem(StatusCodes.Status413PayloadTooLarge);
        }

        if (!TryGetBoundary(Request.ContentType, out var boundary, out var isMultipart))
        {
            return isMultipart
                ? InvalidMultipartProblem()
                : HttpProblem(StatusCodes.Status415UnsupportedMediaType);
        }

        using var requestBody = new LimitedReadStream(
            Request.Body,
            FiscalDocumentUploadLimits.MaximumRequestBytes,
            UploadReadLimitKind.Request);
        var reader = new MultipartReader(boundary, requestBody)
        {
            HeadersCountLimit = FiscalDocumentUploadLimits.MultipartHeadersCountLimit,
            HeadersLengthLimit = FiscalDocumentUploadLimits.MultipartHeadersLengthLimit
        };

        try
        {
            var section = await reader.ReadNextSectionAsync(cancellationToken);
            if (section is null || !IsFileSection(section))
            {
                return InvalidMultipartProblem();
            }

            using var xmlBuffer = new MemoryStream();
            using (var fileBody = new LimitedReadStream(
                       section.Body,
                       FiscalDocumentUploadLimits.MaximumXmlBytes,
                       UploadReadLimitKind.XmlDocument))
            {
                await fileBody.CopyToAsync(
                    xmlBuffer,
                    FiscalDocumentUploadLimits.CopyBufferSize,
                    cancellationToken);
            }

            var hasAdditionalSection = false;
            MultipartSection? additionalSection;
            while ((additionalSection = await reader.ReadNextSectionAsync(cancellationToken)) is not null)
            {
                hasAdditionalSection = true;
                await additionalSection.Body.CopyToAsync(
                    Stream.Null,
                    FiscalDocumentUploadLimits.CopyBufferSize,
                    cancellationToken);
            }

            await requestBody.CopyToAsync(
                Stream.Null,
                FiscalDocumentUploadLimits.CopyBufferSize,
                cancellationToken);

            if (xmlBuffer.Length == 0)
            {
                return ApplicationProblem(ApplicationError.EmptyDocument);
            }

            var bodyBytes = Request.ContentLength ?? requestBody.BytesRead;
            if (bodyBytes > FiscalDocumentUploadLimits.MaximumRequestBytes
                || bodyBytes - xmlBuffer.Length > FiscalDocumentUploadLimits.MaximumMultipartOverheadBytes)
            {
                return HttpProblem(StatusCodes.Status413PayloadTooLarge);
            }

            if (hasAdditionalSection)
            {
                return InvalidMultipartProblem();
            }

            var originalContent = new ReadOnlyMemory<byte>(
                xmlBuffer.GetBuffer(),
                0,
                checked((int)xmlBuffer.Length));
            var result = await sender.Send(new IngestFiscalDocumentCommand(originalContent), cancellationToken);

            if (!result.IsSuccess)
            {
                return ApplicationProblem(result.Error
                    ?? throw new InvalidOperationException("The ingestion result has no error code."));
            }

            var response = new FiscalDocumentIngestionResponse(result.Value.DocumentId);
            return result.Value.Status switch
            {
                IngestStatus.Created => Created(
                    $"/api/v1/fiscal-documents/{result.Value.DocumentId:D}",
                    response),
                IngestStatus.AlreadyExists => Ok(response),
                _ => throw new InvalidOperationException("The ingestion result has an unknown status.")
            };
        }
        catch (UploadReadLimitExceededException exception)
        {
            return exception.Kind == UploadReadLimitKind.XmlDocument
                ? ApplicationProblem(ApplicationError.DocumentTooLarge)
                : HttpProblem(StatusCodes.Status413PayloadTooLarge);
        }
        catch (InvalidDataException)
        {
            return InvalidMultipartProblem();
        }
        catch (BadHttpRequestException exception) when (
            !HttpContext.RequestAborted.IsCancellationRequested
            && exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return HttpProblem(StatusCodes.Status413PayloadTooLarge);
        }
        catch (BadHttpRequestException exception) when (
            !HttpContext.RequestAborted.IsCancellationRequested
            && exception.StatusCode == StatusCodes.Status400BadRequest)
        {
            return InvalidMultipartProblem();
        }
        catch (IOException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            return InvalidMultipartProblem();
        }
    }

    private void ConfigureRequestBodyLimit()
    {
        var bodySizeFeature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
        {
            bodySizeFeature.MaxRequestBodySize = FiscalDocumentUploadLimits.MaximumRequestBytes;
        }
    }

    private static bool TryGetBoundary(
        string? rawContentType,
        out string boundary,
        out bool isMultipart)
    {
        boundary = string.Empty;
        isMultipart = false;
        if (!MediaTypeHeaderValue.TryParse(rawContentType, out var contentType) || contentType is null)
        {
            isMultipart = HasMultipartMediaType(rawContentType);
            return false;
        }

        isMultipart = string.Equals(contentType.MediaType.Value, MultipartFormData, StringComparison.OrdinalIgnoreCase);
        if (!isMultipart)
        {
            return false;
        }

        boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value ?? string.Empty;
        return IsValidBoundary(boundary);
    }

    private static bool HasMultipartMediaType(string? rawContentType)
    {
        if (string.IsNullOrWhiteSpace(rawContentType))
        {
            return false;
        }

        var separator = rawContentType.IndexOf(';');
        var mediaType = (separator >= 0 ? rawContentType[..separator] : rawContentType).Trim();
        return string.Equals(mediaType, MultipartFormData, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidBoundary(string boundary)
    {
        if (boundary.Length is 0 or > FiscalDocumentUploadLimits.MaximumBoundaryLength
            || boundary[^1] == ' ')
        {
            return false;
        }

        const string allowedPunctuation = "'()+_,-./:=?";
        return boundary.All(character =>
            char.IsAsciiLetterOrDigit(character)
            || character == ' '
            || allowedPunctuation.Contains(character, StringComparison.Ordinal));
    }

    private static bool IsFileSection(MultipartSection section)
    {
        if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
            || disposition is null)
        {
            return false;
        }

        var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value;
        var filename = HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
        var filenameStar = HeaderUtilities.RemoveQuotes(disposition.FileNameStar).Value;
        return string.Equals(disposition.DispositionType.Value, "form-data", StringComparison.OrdinalIgnoreCase)
            && string.Equals(name, FileFieldName, StringComparison.Ordinal)
            && (!string.IsNullOrEmpty(filename) || !string.IsNullOrEmpty(filenameStar));
    }

    private ObjectResult InvalidMultipartProblem() =>
        ProblemResult(HttpProblemDetails.ForValidation(Request.Path.Value, HttpContext.TraceIdentifier));

    private ObjectResult HttpProblem(int statusCode) =>
        ProblemResult(HttpProblemDetails.ForStatus(
            statusCode,
            Request.Path.Value,
            HttpContext.TraceIdentifier));

    private ObjectResult ApplicationProblem(ApplicationError error)
    {
        var problem = HttpProblemDetails.ForApplicationError(
            error,
            Request.Path.Value,
            HttpContext.TraceIdentifier)
            ?? throw new InvalidOperationException("The ingestion error has no HTTP mapping.");
        return ProblemResult(problem);
    }

    private static ObjectResult ProblemResult(ProblemDetails problem) =>
        new(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json" }
        };
}
