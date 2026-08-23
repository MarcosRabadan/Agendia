using System.Net;
using System.Net.Http.Headers;
using MRC.Agendia.Domain.Constants;
using MRC.Agendia.Tests.Integration.Infrastructure;

namespace MRC.Agendia.Tests.Integration.Auth
{
    /// <summary>
    /// Agendia accepts tokens from more than one issuer (#368).
    ///
    /// There are genuinely two: SoundMate signs the USER tokens, and Agendia signs its own M2M
    /// service tokens. Both reach the same JwtBearer scheme, so <c>Jwt:Issuer</c> - which is
    /// what <c>JwtServiceTokenIssuer</c> stamps on what Agendia signs - could not also be the
    /// only value accepted without one of the two becoming a lie.
    ///
    /// The FALLBACK half needs no test of its own: the rest of the integration suite runs with
    /// only <c>Jwt__Issuer</c> configured and no list at all, so every one of those tests is the
    /// single-issuer path. <c>HarmonyTokenContractTests.Token_from_a_different_issuer_is_rejected</c>
    /// covers the rejection there.
    /// </summary>
    public class MultiIssuerTokenTests : IClassFixture<CustomWebApplicationFactory>
    {
        /// <summary>Stands in for SoundMate, listed in Jwt:AdditionalIssuers.</summary>
        private const string SecondIssuer = "SoundMate";

        private readonly HttpClient _client;

        public MultiIssuerTokenTests(CustomWebApplicationFactory factory)
        {
            _client = factory.CreateClient();
        }

        [Fact]
        public async Task A_token_from_the_second_issuer_is_accepted()
        {
            var token = TestTokenFactory.CreateCustom(
                userId: $"harmony-{Guid.NewGuid():N}",
                roles: new[] { Roles.Admin },
                issuer: SecondIssuer);

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/Employee");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var response = await _client.SendAsync(request);

            // Anything but 401 proves the token authenticated: the issuer was accepted.
            Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            response.EnsureSuccessStatusCode();
        }

        [Fact]
        public async Task A_token_from_an_issuer_outside_the_list_is_still_rejected()
        {
            var token = TestTokenFactory.CreateCustom(
                userId: $"harmony-{Guid.NewGuid():N}",
                roles: new[] { Roles.Admin },
                issuer: "https://not-soundmate.example");

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/Employee");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var response = await _client.SendAsync(request);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }
}
