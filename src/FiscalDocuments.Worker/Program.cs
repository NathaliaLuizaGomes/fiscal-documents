using FiscalDocuments.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddFiscalDocumentsWorker(builder.Configuration);

using IHost host = builder.Build();
await host.RunAsync();
