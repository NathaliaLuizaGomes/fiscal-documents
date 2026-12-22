namespace FiscalDocuments.Infrastructure.Persistence.Mapping;

internal static class PersistenceVersion
{
    public static string Format(Guid version)
    {
        if (version == Guid.Empty)
        {
            throw new InvalidOperationException("The persisted concurrency version is invalid.");
        }

        return version.ToString("D");
    }

    public static bool TryParse(string? value, out Guid version)
    {
        return Guid.TryParseExact(value, "D", out version)
            && version != Guid.Empty
            && StringComparer.Ordinal.Equals(value, version.ToString("D"));
    }
}
