namespace FiscalDocuments.Api.Uploads;

internal static class FiscalDocumentUploadLimits
{
    public const int MaximumXmlBytes = 5 * 1024 * 1024;
    public const int MaximumMultipartOverheadBytes = 64 * 1024;
    public const long MaximumRequestBytes = MaximumXmlBytes + MaximumMultipartOverheadBytes;
    public const int MaximumBoundaryLength = 70;
    public const int MultipartHeadersCountLimit = 16;
    public const int MultipartHeadersLengthLimit = 16 * 1024;
    public const int CopyBufferSize = 4096;
}
