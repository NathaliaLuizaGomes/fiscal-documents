namespace FiscalDocuments.Api.Health;

internal static class ContainerHealthProbe
{
    private static readonly Uri[] ProbeUris =
    [
        new("http://127.0.0.1:8080/health/live"),
        new("http://127.0.0.1:8080/health/ready")
    ];

    public static async Task<int> RunAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        foreach (var uri in ProbeUris)
        {
            try
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    Console.Error.WriteLine("Container health probe received an unsuccessful response.");
                    return 1;
                }
            }
            catch (HttpRequestException)
            {
                Console.Error.WriteLine("Container health probe could not reach the API.");
                return 1;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Container health probe timed out.");
                return 1;
            }
        }

        return 0;
    }
}
