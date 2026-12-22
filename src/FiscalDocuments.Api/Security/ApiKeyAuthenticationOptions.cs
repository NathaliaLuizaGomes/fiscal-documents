namespace FiscalDocuments.Api.Security;

public sealed class ApiKeyAuthenticationOptions
{
    public string OperationalKey { get; set; } = string.Empty;

    public string AdministrativeKey { get; set; } = string.Empty;
}
