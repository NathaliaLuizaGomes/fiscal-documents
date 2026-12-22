namespace FiscalDocuments.ArchitectureTests;

[TestFixture]
public sealed class ApiBoundaryTests
{
    [Test]
    public void Api_DoesNotReferenceWorkerOrRabbitMqClient()
    {
        var dependencies = typeof(Program).Assembly.GetReferencedAssemblies()
            .Select(dependency => dependency.Name);

        Assert.That(dependencies,
            Does.Not.Contain("FiscalDocuments.Worker")
                .And.Not.Contain("RabbitMQ.Client"));
    }
}
