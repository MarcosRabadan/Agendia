using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using MRC.Agendia.Api.Contracts;
using MRC.Agendia.Domain.Constants;
using MRC.Agendia.Tests.Integration.Infrastructure;

namespace MRC.Agendia.Tests.Integration.Auth
{
    /// <summary>
    /// The connectivity check the calling services use (#370). All InMemory: nothing here
    /// touches the database, only the authentication pipeline.
    /// </summary>
    public class PingIntegrationTests : IClassFixture<CustomWebApplicationFactory>
    {
        private readonly HttpClient _client;

        public PingIntegrationTests(CustomWebApplicationFactory factory)
        {
            _client = factory.CreateClient();
        }

        [Fact]
        public async Task Ping_without_a_token_is_unauthorized()
        {
            var response = await _client.GetAsync("/api/ping");

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task Ping_from_an_unaccepted_issuer_is_unauthorized()
        {
            var token = TestTokenFactory.CreateCustom(
                userId: "harmony-ping-stranger",
                roles: new[] { Roles.BusinessOwner },
                issuer: "https://not-soundmate.example");

            var response = await GetAsync(token);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task Ping_echoes_the_identity_Agendia_resolved()
        {
            const string userId = "harmony-ping-owner";
            var token = TestTokenFactory.Create(userId, Roles.BusinessOwner, Roles.Employee);

            var response = await GetAsync(token);

            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<PingResponseDto>();

            Assert.NotNull(body);
            Assert.Equal("MRC.Agendia", body!.Service);
            Assert.Equal(userId, body.UserId);
            Assert.Equal(new[] { Roles.BusinessOwner, Roles.Employee }, body.Roles);
            Assert.Equal(TestTokenFactory.Issuer, body.Issuer);
            Assert.Null(body.TokenUse);
        }

        [Fact]
        public async Task Ping_reports_a_token_whose_claims_did_not_arrive()
        {
            // The confusing failure this endpoint exists for: the token VALIDATES, so it is not
            // a 401, but nothing downstream can tell who is calling. Here it is reproduced by
            // omitting the claims outright; in the wild it is the issuer emitting the long
            // claim URIs instead of the short "sub" and "role".
            var token = TestTokenFactory.CreateCustom(userId: null, roles: Array.Empty<string>());

            var response = await GetAsync(token);

            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<PingResponseDto>();

            Assert.Null(body!.UserId);
            Assert.Empty(body.Roles);
        }

        private async Task<HttpResponseMessage> GetAsync(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ping");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await _client.SendAsync(request);
        }
    }
}
