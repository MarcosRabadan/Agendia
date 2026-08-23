using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MRC.Agendia.Api.Contracts;

namespace MRC.Agendia.Api.Controllers
{
    /// <summary>
    /// Connectivity check for the services that call Agendia (#370).
    ///
    /// Deliberately NOT anonymous: "is the service up" is already answered by /health/live.
    /// What this adds is the half that actually breaks in an integration - the token - by
    /// echoing back the identity Agendia resolved from it.
    /// </summary>
    [ApiController]
    [Route("api/ping")]
    [Produces("application/json")]
    [Authorize]
    public class PingController : ControllerBase
    {
        /// <summary>
        /// Confirms the caller's token is accepted and reports the identity read from it.
        /// </summary>
        /// <remarks>
        /// A **401** means the token never got this far: signature, issuer, audience or expiry.
        /// A **200 with a null userId and no roles** means the opposite and far more confusing
        /// failure - the token validated, but the claims did not arrive under the names Agendia
        /// reads, so every authorization check downstream would answer 403. That is what
        /// happens when the issuer emits the LONG claim URIs instead of the short "sub" and
        /// "role" (see docs/harmony-token-contract.md).
        /// </remarks>
        [HttpGet]
        [ProducesResponseType(typeof(PingResponseDto), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        public ActionResult<PingResponseDto> Ping()
        {
            var roles = User.FindAll(ClaimTypes.Role)
                .Select(claim => claim.Value)
                .ToList();

            // "iss" survives the inbound claim mapping; the Issuer property of any claim is the
            // fallback for a principal shaped differently.
            var issuer = User.FindFirst("iss")?.Value
                ?? User.Claims.FirstOrDefault()?.Issuer;

            return Ok(new PingResponseDto(
                Service: "MRC.Agendia",
                UtcNow: DateTime.UtcNow,
                UserId: User.FindFirstValue(ClaimTypes.NameIdentifier),
                Roles: roles,
                Issuer: issuer,
                TokenUse: User.FindFirst("token_use")?.Value));
        }
    }
}
