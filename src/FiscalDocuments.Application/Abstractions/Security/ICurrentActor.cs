namespace FiscalDocuments.Application.Abstractions.Security;

public interface ICurrentActor
{
    string? ActorId { get; }
}
