using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Entities;
using MediatR;

namespace FiscalDocuments.ArchitectureTests;

[TestFixture]
public sealed class ApplicationBoundaryTests
{
    [Test]
    public void Domain_ReferencesOnlyFrameworkAssemblies()
    {
        var dependencies = typeof(FiscalDocument).Assembly.GetReferencedAssemblies();

        Assert.That(dependencies.Select(dependency => dependency.Name),
            Has.All.Matches<string>(name => name == "System" || name.StartsWith("System.", StringComparison.Ordinal)));
    }

    [Test]
    public void Application_DoesNotReferenceOuterLayers()
    {
        var dependencies = typeof(IngestFiscalDocumentCommand).Assembly.GetReferencedAssemblies();

        Assert.That(dependencies.Select(dependency => dependency.Name),
            Does.Not.Contain("FiscalDocuments.Infrastructure")
                .And.Not.Contain("FiscalDocuments.Api")
                .And.Not.Contain("FiscalDocuments.Worker")
                .And.Not.Contain("RabbitMQ.Client"));
    }

    [Test]
    public void IngestionEvent_IsNotMediatRNotification()
    {
        Assert.That(typeof(INotification).IsAssignableFrom(typeof(FiscalDocumentIngested)), Is.False);
    }
}
