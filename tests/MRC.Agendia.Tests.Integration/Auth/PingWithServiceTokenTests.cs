using System.Net.Http.Headers;
using System.Net.Http.Json;
using MRC.Agendia.Api.Contracts;
using MRC.Agendia.Application.ServiceAuth.DTO;
using MRC.Agendia.Domain.Constants;
using MRC.Agendia.Tests.Integration.Infrastructure;

namespace MRC.Agendia.Tests.Integration.Auth
{
    /// <summary>
    /// The same connectivity check, reached with a real M2M token (#370). Separate class
    /// because it needs the host that has a registry of trusted clients configured.
    /// </summary>
    public class PingWithServiceTokenTests : IClassFixture<ServiceAuthWebApplicationFactory>
    {
        private readonly HttpClient _client;

        public PingWithServiceTokenTests(ServiceAuthWebApplicationFactory factory)
        {
            _client = factory.CreateClient();
        }

        [Fact]
        public async Task Ping_marks_a_service_token_and_names_its_client()
        {
            var tokenResponse = await _client.PostAsJsonAsync("/api/auth/service-token",
                new ServiceTokenRequestDto(
                    ServiceAuthWebApplicationFactory.ClientId,
                    ServiceAuthWebApplicationFactory.ClientSecret));
            tokenResponse.EnsureSuccessStatusCode();
            var issued = await tokenResponse.Content.ReadFromJsonAsync<ServiceTokenResponseDto>();

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ping");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued!.AccessToken);
            var response = await _client.SendAsync(request);

            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<PingResponseDto>();

            Assert.Equal("service", body!.TokenUse);
            // The M2M token's subject is the clientId, not a person - worth seeing at a glance,
            // because it is what every ownership check downstream would compare against.
            Assert.Equal(ServiceAuthWebApplicationFactory.ClientId, body.UserId);
            Assert.Contains(Roles.Admin, body.Roles);
            // Agendia signs this one itself, so it also proves the signing issuer stays accepted
            // alongside the additional ones (#368).
            Assert.Equal(TestTokenFactory.Issuer, body.Issuer);
        }
    }
}
