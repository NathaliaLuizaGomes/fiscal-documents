using FiscalDocuments.Api;
using FiscalDocuments.Api.Controllers;
using FiscalDocuments.Api.Errors;
using FiscalDocuments.Api.Health;
using FiscalDocuments.Api.Security;
using FiscalDocuments.Api.Uploads;
using FiscalDocuments.Application;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi;

if (args is ["--container-healthcheck"])
{
    Environment.ExitCode = await ContainerHealthProbe.RunAsync();
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

var connectionString = builder.Configuration.GetConnectionString("FiscalDocuments");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("The FiscalDocuments database connection string is required.");
}

builder.Services.AddApplication();
builder.Services.AddInfrastructure(connectionString);
builder.Services.AddApiKeySecurity(builder.Configuration);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentActor, HttpContextCurrentActor>();
builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
        options.InvalidModelStateResponseFactory = context =>
            new BadRequestObjectResult(HttpProblemDetails.ForValidation(
                context.HttpContext.Request.Path.Value,
                context.HttpContext.TraceIdentifier)));
builder.Services.AddProblemDetails(options =>
    options.CustomizeProblemDetails = HttpProblemDetails.Customize);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddHealthChecks()
    .AddCheck(
        "process",
        () => HealthCheckResult.Healthy(),
        tags: ["live"])
    .AddCheck<PostgreSqlReadinessHealthCheck>(
        "postgresql",
        failureStatus: HealthStatus.Unhealthy,
        tags: ["ready"],
        timeout: TimeSpan.FromSeconds(3));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Fiscal Documents API",
        Version = "v1",
        Description =
            "API REST para ingestão, consulta e correção administrativa de documentos fiscais brasileiros. " +
            "O resumo é processado de forma assíncrona a partir do XML original."
    });
    options.OrderActionsBy(description =>
        $"{description.RelativePath}_{description.HttpMethod}");
    options.AddSecurityDefinition(ApiKeyAuthenticationDefaults.Scheme, new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.ApiKey,
        Name = ApiKeyAuthenticationDefaults.HeaderName,
        In = ParameterLocation.Header,
        Description = "Informe a API Key fornecida pelo administrador do serviço."
    });
    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference(ApiKeyAuthenticationDefaults.Scheme, document)] = []
    });
    options.OperationFilter<FiscalDocumentIngestionOperationFilter>();
    options.OperationFilter<FiscalDocumentQueryOperationFilter>();
    options.OperationFilter<FiscalDocumentAdministrativeOperationFilter>();
    options.SchemaFilter<FiscalDocumentSchemaFilter>();
    options.DocumentFilter<FiscalDocumentsHealthDocumentFilter>();
});

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    var isHealthCheckPath = context.Request.Path.Equals("/health/live", StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.Equals("/health/ready", StringComparison.OrdinalIgnoreCase);
    if (isHealthCheckPath
        && !HttpMethods.IsGet(context.Request.Method)
        && !HttpMethods.IsHead(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        context.Response.Headers["Allow"] = "GET, HEAD";
        return;
    }

    if ((HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method))
        && context.Request.Path.StartsWithSegments("/api/v1/fiscal-documents"))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    }

    await next();
});

if (app.Environment.IsDevelopment())
{
    app.UseDefaultFiles();
    app.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = context =>
        {
            var headers = context.Context.Response.Headers;
            headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; " +
                "img-src 'self'; font-src 'self'; object-src 'none'; base-uri 'none'; " +
                "form-action 'self'; frame-ancestors 'none'";
            headers["Referrer-Policy"] = "no-referrer";
            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = "DENY";
            headers.CacheControl = "no-store";
        }
    });
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options => options.ConfigObject.PersistAuthorization = false);
}

app.UseAuthentication();
app.UseAuthorization();

var healthResponseWriter = static (HttpContext context, HealthReport report) =>
    context.Response.WriteAsJsonAsync(
        new { status = report.Status.ToString() },
        cancellationToken: context.RequestAborted);

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live"),
    ResponseWriter = healthResponseWriter
}).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = healthResponseWriter
}).AllowAnonymous();
app.MapControllers();
app.Run();

public partial class Program
{
}
