using FiscalDocuments.Api.Security;
using FiscalDocuments.Application.Abstractions.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FiscalDocuments.IntegrationTests.Api;

[ApiController]
[Route("__test/authorization")]
public sealed class AuthorizationTestController(ICurrentActor currentActor) : ControllerBase
{
    [HttpGet("read")]
    [Authorize(Policy = ApiKeyAuthenticationDefaults.OperationalPermission)]
    public IActionResult Read() => AuthenticatedIdentity();

    [HttpGet("ingest")]
    [Authorize(Policy = ApiKeyAuthenticationDefaults.IngestPermission)]
    public IActionResult Ingest() => AuthenticatedIdentity();

    [HttpGet("write")]
    [Authorize(Policy = ApiKeyAuthenticationDefaults.WritePermission)]
    public IActionResult Write() => AuthenticatedIdentity();

    [HttpGet("fallback")]
    public IActionResult Fallback() => AuthenticatedIdentity();

    [HttpGet("anonymous-actor")]
    [AllowAnonymous]
    public IActionResult AnonymousActor() => Ok(new { actorId = currentActor.ActorId });

    private IActionResult AuthenticatedIdentity() => Ok(new
    {
        actorId = currentActor.ActorId,
        profile = User.FindFirst(ApiKeyAuthenticationDefaults.ProfileClaim)?.Value,
        permissions = User.FindAll(ApiKeyAuthenticationDefaults.PermissionClaim).Select(claim => claim.Value)
    });
}
