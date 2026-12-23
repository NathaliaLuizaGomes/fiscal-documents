using System.Globalization;
using System.Text.RegularExpressions;
using FiscalDocuments.Api.Errors;
using FiscalDocuments.Api.Security;
using FiscalDocuments.Api.Uploads;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Documents;
using FiscalDocuments.Application.Documents.Delete;
using FiscalDocuments.Application.Documents.GetById;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Documents.List;
using FiscalDocuments.Application.Documents.Update;
using FiscalDocuments.Domain.Enums;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace FiscalDocuments.Api.Controllers;

[ApiController]
[Route("api/v1/fiscal-documents")]
public sealed class FiscalDocumentsController(ISender sender, LinkGenerator linkGenerator) : ControllerBase
{
    private const string MultipartFormData = "multipart/form-data";
    private const string ApplicationJson = "application/json";
    private const string FileFieldName = "file";
    private const string DetailsRouteName = "GetFiscalDocumentById";
    private const int MaximumIfMatchLength = 128;
    private const string Iso8601OffsetPattern =
        @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]{1,7})?)?(?:Z|[+-][0-9]{2}:[0-9]{2})\z";
    private static readonly Regex Iso8601OffsetRegex =
        new(Iso8601OffsetPattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);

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
                    linkGenerator.GetPathByName(HttpContext, DetailsRouteName, new { id = result.Value.DocumentId })
                    ?? throw new InvalidOperationException("The document details route could not be generated."),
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

    [HttpGet(Name = "ListFiscalDocuments")]
    [Authorize(Policy = ApiKeyAuthenticationDefaults.OperationalPermission)]
    [ProducesResponseType(typeof(FiscalDocumentListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> List(
        CancellationToken cancellationToken,
        [FromQuery(Name = "pageNumber")] int pageNumber = 1,
        [FromQuery(Name = "pageSize")] int pageSize = 20,
        [FromQuery(Name = "issuedFrom")] string? issuedFrom = null,
        [FromQuery(Name = "issuedBefore")] string? issuedBefore = null,
        [FromQuery(Name = "taxId")] string? taxId = null,
        [FromQuery(Name = "stateCode")] string? stateCode = null,
        [FromQuery(Name = "type")] string? type = null)
    {
        if (Request.Query.TryGetValue("type", out var typeValues) && typeValues.Count != 1)
        {
            return ApplicationProblem(ApplicationError.InvalidInput);
        }

        if (!TryParseIssuedAt(issuedFrom, out var parsedIssuedFrom)
            || !TryParseIssuedAt(issuedBefore, out var parsedIssuedBefore)
            || !TryParseDocumentType(type, out var documentType))
        {
            return ApplicationProblem(ApplicationError.InvalidInput);
        }

        var result = await sender.Send(
            new ListFiscalDocumentsQuery(
                pageNumber,
                pageSize,
                parsedIssuedFrom,
                parsedIssuedBefore,
                taxId,
                stateCode,
                documentType),
            cancellationToken);

        if (!result.IsSuccess)
        {
            return ApplicationProblem(result.Error
                ?? throw new InvalidOperationException("The list result has no error code."));
        }

        SetNoStore();
        var page = result.Value;
        var response = new FiscalDocumentListResponse(
            page.Items.Select(MapListItem).ToArray(),
            page.TotalCount,
            page.PageNumber,
            page.PageSize,
            page.TotalPages);
        return Ok(response);
    }

    [HttpGet("{id}", Name = DetailsRouteName)]
    [Authorize(Policy = ApiKeyAuthenticationDefaults.OperationalPermission)]
    [ProducesResponseType(typeof(FiscalDocumentDetailsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetById(string id, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(id, "D", out var documentId))
        {
            return ApplicationProblem(ApplicationError.InvalidInput);
        }

        var result = await sender.Send(new GetFiscalDocumentByIdQuery(documentId), cancellationToken);
        if (!result.IsSuccess)
        {
            return ApplicationProblem(result.Error
                ?? throw new InvalidOperationException("The document lookup result has no error code."));
        }

        var details = result.Value;
        var entityTag = CreateEntityTag(details.Version);
        SetNoStore();
        Response.Headers[HeaderNames.ETag] = entityTag;
        return Ok(MapDetails(details));
    }

    [HttpPut("{id}", Name = "UpdateFiscalDocument")]
    [Authorize(Policy = ApiKeyAuthenticationDefaults.WritePermission)]
    [Consumes(ApplicationJson)]
    [ProducesResponseType(typeof(FiscalDocumentDetailsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Update(
        string id,
        [FromBody] FiscalDocumentUpdateRequest request,
        CancellationToken cancellationToken)
    {
        SetNoStore();
        if (!Guid.TryParseExact(id, "D", out var documentId) || documentId == Guid.Empty)
        {
            return ApplicationProblem(ApplicationError.InvalidInput);
        }

        var precondition = ParseIfMatch(Request.Headers);
        if (precondition.Status == IfMatchStatus.Missing)
        {
            return HttpProblem(StatusCodes.Status428PreconditionRequired);
        }

        if (precondition.Status == IfMatchStatus.Invalid)
        {
            return HttpProblem(StatusCodes.Status400BadRequest);
        }

        if (precondition.Status == IfMatchStatus.Weak)
        {
            return ApplicationProblem(ApplicationError.ConcurrencyConflict);
        }

        if (!TryParseIssuedAt(request.IssuedAt, out var issuedAt) || issuedAt is null)
        {
            return ApplicationProblem(ApplicationError.InvalidInput);
        }

        var result = await sender.Send(
            new UpdateFiscalDocumentCommand(
                documentId,
                precondition.Version,
                request.IssuerTaxId,
                issuedAt.Value,
                request.RecipientTaxId,
                request.StateCode,
                request.TotalAmount,
                request.Description,
                request.Reason),
            cancellationToken);

        if (!result.IsSuccess)
        {
            return ApplicationProblem(result.Error
                ?? throw new InvalidOperationException("The update result has no error code."));
        }

        var details = result.Value.Document;
        Response.Headers[HeaderNames.ETag] = CreateEntityTag(details.Version);
        return Ok(MapDetails(details));
    }

    [HttpDelete("{id}", Name = "DeleteFiscalDocument")]
    [Authorize(Policy = ApiKeyAuthenticationDefaults.WritePermission)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Delete(string id, CancellationToken cancellationToken)
    {
        SetNoStore();
        if (!Guid.TryParseExact(id, "D", out var documentId) || documentId == Guid.Empty)
        {
            return ApplicationProblem(ApplicationError.InvalidInput);
        }

        var precondition = ParseIfMatch(Request.Headers);
        if (precondition.Status == IfMatchStatus.Missing)
        {
            return HttpProblem(StatusCodes.Status428PreconditionRequired);
        }

        if (precondition.Status == IfMatchStatus.Invalid)
        {
            return HttpProblem(StatusCodes.Status400BadRequest);
        }

        if (precondition.Status == IfMatchStatus.Weak)
        {
            return ApplicationProblem(ApplicationError.ConcurrencyConflict);
        }

        var result = await sender.Send(
            new DeleteFiscalDocumentCommand(documentId, precondition.Version),
            cancellationToken);
        if (!result.IsSuccess)
        {
            return ApplicationProblem(result.Error
                ?? throw new InvalidOperationException("The deletion result has no error code."));
        }

        return NoContent();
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

    private static bool TryParseIssuedAt(string? value, out DateTimeOffset? issuedAt)
    {
        issuedAt = null;
        if (value is null)
        {
            return true;
        }

        if (!Iso8601OffsetRegex.IsMatch(value)
            || !DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return false;
        }

        issuedAt = parsed;
        return true;
    }

    private static bool TryParseDocumentType(string? value, out FiscalDocumentType? documentType)
    {
        documentType = value?.ToUpperInvariant() switch
        {
            "NFE" => FiscalDocumentType.NFe,
            "CTE" => FiscalDocumentType.CTe,
            "NFSE" => FiscalDocumentType.NFSe,
            null => null,
            _ => (FiscalDocumentType?)null
        };
        return value is null || documentType is not null;
    }

    private static FiscalDocumentListItemResponse MapListItem(FiscalDocumentListItem item) =>
        new(item.Id, PublicTypeName(item.Type), item.StateCode, item.IssuedAt, item.TotalAmount);

    private static FiscalDocumentDetailsResponse MapDetails(FiscalDocumentDetails details) =>
        new(
            details.Id,
            PublicTypeName(details.Type),
            details.IssuerTaxId,
            details.RecipientTaxId,
            details.StateCode,
            details.IssuedAt,
            details.TotalAmount,
            details.Description,
            details.CreatedAt,
            details.UpdatedAt);

    private static string PublicTypeName(FiscalDocumentType type) =>
        type switch
        {
            FiscalDocumentType.NFe => "NFe",
            FiscalDocumentType.CTe => "CTe",
            FiscalDocumentType.NFSe => "NFSe",
            _ => throw new InvalidOperationException("The read store returned an unknown document type.")
        };

    private static string CreateEntityTag(string version)
    {
        if (!Guid.TryParseExact(version, "D", out var parsed)
            || parsed == Guid.Empty
            || !StringComparer.Ordinal.Equals(version, parsed.ToString("D")))
        {
            throw new InvalidOperationException("The read store returned an invalid concurrency version.");
        }

        return $"\"{version}\"";
    }

    private static IfMatchPrecondition ParseIfMatch(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue(HeaderNames.IfMatch, out var values))
        {
            return new IfMatchPrecondition(IfMatchStatus.Missing, null);
        }

        if (values.Count != 1 || string.IsNullOrEmpty(values[0]) || values[0]!.Length > MaximumIfMatchLength)
        {
            return new IfMatchPrecondition(IfMatchStatus.Invalid, null);
        }

        IList<string> rawValues = [values[0]!];
        if (!EntityTagHeaderValue.TryParseList(rawValues, out var entityTags)
            || entityTags is null
            || entityTags.Count != 1
            || entityTags[0].Tag == "*")
        {
            return new IfMatchPrecondition(IfMatchStatus.Invalid, null);
        }

        var entityTag = entityTags[0];
        if (entityTag.IsWeak)
        {
            return new IfMatchPrecondition(IfMatchStatus.Weak, null);
        }

        var tag = entityTag.Tag.ToString();
        if (tag.Length < 2 || tag[0] != '"' || tag[^1] != '"')
        {
            return new IfMatchPrecondition(IfMatchStatus.Invalid, null);
        }

        return new IfMatchPrecondition(IfMatchStatus.Strong, tag[1..^1]);
    }

    private enum IfMatchStatus
    {
        Missing,
        Invalid,
        Weak,
        Strong
    }

    private sealed record IfMatchPrecondition(IfMatchStatus Status, string? Version);

    private void SetNoStore() =>
        Response.Headers[HeaderNames.CacheControl] = "no-store";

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
            ?? throw new InvalidOperationException("The application error has no HTTP mapping.");
        return ProblemResult(problem);
    }

    private static ObjectResult ProblemResult(ProblemDetails problem) =>
        new(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json" }
        };
}
