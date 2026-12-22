using System.Text;
using System.Text.Json.Serialization;

namespace FiscalDocuments.Infrastructure.Messaging;

public sealed class RabbitMqOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string VirtualHost { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    [JsonIgnore]
    public string Password { get; set; } = string.Empty;
    public string Exchange { get; set; } = "fiscal.documents";
    public string Queue { get; set; } = "fiscal.documents.ingested";
    public string RoutingKey { get; set; } = "fiscal_document_ingested";
    public string RejectedExchange { get; set; } = "fiscal.documents.dead";
    public string RejectedQueue { get; set; } = "fiscal.documents.rejected";
    public string RejectedRoutingKey { get; set; } = "fiscal_document_ingested.rejected";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    internal RabbitMqOptions ValidatedCopy()
    {
        if (string.IsNullOrWhiteSpace(Host) || Port is < 1 or > 65535
            || string.IsNullOrWhiteSpace(VirtualHost) || string.IsNullOrWhiteSpace(UserName)
            || string.IsNullOrWhiteSpace(Password)
            || !ValidName(Exchange) || !ValidName(Queue) || !ValidName(RoutingKey)
            || !ValidName(RejectedExchange) || !ValidName(RejectedQueue) || !ValidName(RejectedRoutingKey)
            || Timeout <= TimeSpan.Zero || Timeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentException("RabbitMQ configuration is invalid.");
        }

        return new RabbitMqOptions
        {
            Host = Host,
            Port = Port,
            VirtualHost = VirtualHost,
            UserName = UserName,
            Password = Password,
            Exchange = Exchange,
            Queue = Queue,
            RoutingKey = RoutingKey,
            RejectedExchange = RejectedExchange,
            RejectedQueue = RejectedQueue,
            RejectedRoutingKey = RejectedRoutingKey,
            Timeout = Timeout
        };
    }

    private static bool ValidName(string value) =>
        !string.IsNullOrWhiteSpace(value) && Encoding.UTF8.GetByteCount(value) <= 255;
}
