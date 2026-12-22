namespace FiscalDocuments.Api.Security;

public static class ApiKeyAuthenticationDefaults
{
    public const string Scheme = "ApiKey";
    public const string HeaderName = "X-Api-Key";
    public const string ConfigurationSection = "ApiKeyAuthentication";
    public const string OperationalPermission = "FiscalDocuments.Read";
    public const string IngestPermission = "FiscalDocuments.Ingest";
    public const string WritePermission = "FiscalDocuments.Write";
    public const string PermissionClaim = "permission";
    public const string ProfileClaim = "fiscal_document_profile";
    public const string OperationalProfile = "operational";
    public const string AdministrativeProfile = "administrative";
}
