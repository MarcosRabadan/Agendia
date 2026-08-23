using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MRC.Agendia.Application.Business.DTO;
using MRC.Agendia.Application.Schedules.DTO;
using MRC.Agendia.Domain.Constants;
using MRC.Agendia.Domain.Enums;
using MRC.Agendia.Tests.Integration.Infrastructure;

namespace MRC.Agendia.Tests.Integration.Business
{
    /// <summary>
    /// Nothing may be written against a business that does not exist (#346, #365).
    ///
    /// This is the level that reproduces the SYMPTOM THAT WAS REPORTED, not the level needed
    /// to detect the defect: on Postgres the INSERT hit the foreign key, and UnitOfWork only
    /// translates uniqueness violations (23505), so the foreign-key one (23503) surfaced as a
    /// raw DbUpdateException that the middleware's catch-all turned into a 500. Detection alone
    /// is covered one level down by <c>SoftDeleteIntegrationTests</c>: InMemory does not enforce
    /// foreign keys, so without the fix it answers 2xx with an orphan row - a red for a test
    /// that asserts 404, not a false green (#365 corrected the earlier claim here).
    ///
    /// Only an Admin - or the M2M provisioning token, which carries the Admin role - can reach
    /// either path: Owner and Employee callers are denied earlier, which is why both went
    /// unnoticed.
    ///
    /// Skipped automatically when Docker is unavailable.
    /// </summary>
    [Collection(PostgresApiCollection.Name)]
    public class BusinessExistencePostgresTests
    {
        private readonly PostgresWebApplicationFactory _factory;

        public BusinessExistencePostgresTests(PostgresWebApplicationFactory factory)
        {
            _factory = factory;
        }

        [SkippableFact]
        public async Task Creating_a_template_for_a_missing_business_is_a_404_not_a_500()
        {
            Skip.IfNot(_factory.Available, "Docker/Postgres not available; test skipped.");
            await _factory.ResetDatabaseAsync();

            var client = _factory.CreateClient();
            var adminToken = TestTokenFactory.Create($"admin-{Guid.NewGuid():N}", Roles.Admin);
            var missingBusinessId = await SeedBystanderAndPickAMissingIdAsync(client);

            var dto = new CreateScheduleTemplateDto(
                BusinessId: missingBusinessId,
                Name: "Horario de una academia que no existe",
                EffectiveFrom: new DateOnly(2036, 1, 1),
                EffectiveTo: new DateOnly(2036, 12, 31),
                IsDefault: true,
                WeeklySlots: new List<CreateWeeklyTimeSlotDto>
                {
                    new(DayOfWeek.Monday, new TimeOnly(9, 0), new TimeOnly(13, 0), TimeSlotType.Regular),
                });

            var response = await PutOrPostAsync(client, HttpMethod.Post,
                $"/api/businesses/{missingBusinessId}/schedules/templates", adminToken, dto);

            await AssertBusinessNotFoundAsync(response);

            // The request must die at authorization, well before the INSERT that used to fail.
            await using var db = _factory.CreateDbContext();
            Assert.Empty(await db.ScheduleTemplates.Where(t => t.BusinessId == missingBusinessId).ToListAsync());
        }

        [SkippableFact]
        public async Task Replacing_the_cancellation_policy_of_a_missing_business_is_a_404_not_a_500()
        {
            Skip.IfNot(_factory.Available, "Docker/Postgres not available; test skipped.");
            await _factory.ResetDatabaseAsync();

            var client = _factory.CreateClient();
            var adminToken = TestTokenFactory.Create($"admin-{Guid.NewGuid():N}", Roles.Admin);
            var missingBusinessId = await SeedBystanderAndPickAMissingIdAsync(client);

            // A non-empty list is what makes it reach the INSERT: with no tiers there is nothing
            // to write and the request used to answer 200 even for a business that never existed.
            var dto = new UpdateCancellationPolicyDto(new List<CancellationPolicyTierDto>
            {
                new(MinHoursBefore: 0, PenaltyKind: CancellationPenaltyKind.Percentage, PenaltyValue: 50m),
            });

            var response = await PutOrPostAsync(client, HttpMethod.Put,
                $"/api/businesses/{missingBusinessId}/cancellation-policy", adminToken, dto);

            await AssertBusinessNotFoundAsync(response);

            await using var db = _factory.CreateDbContext();
            Assert.Empty(await db.CancellationPolicyTiers.Where(t => t.BusinessId == missingBusinessId).ToListAsync());
        }

        // ----- Helpers -----

        /// <summary>
        /// Leaves one LIVE business behind and returns an id that is not it. Without the
        /// bystander the database is empty, and "this business does not exist" would be
        /// indistinguishable from "no business exists": the check would still pass while
        /// matching on the wrong thing (#365).
        /// </summary>
        private static async Task<Guid> SeedBystanderAndPickAMissingIdAsync(HttpClient client)
        {
            await TestProvisioning.ProvisionOwnerAsync(client, "pg-bystander");
            return Guid.NewGuid();
        }

        private static async Task<HttpResponseMessage> PutOrPostAsync<T>(HttpClient client,
                                                                        HttpMethod method,
                                                                        string url,
                                                                        string token,
                                                                        T body)
        {
            using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(request);
        }

        private static async Task AssertBusinessNotFoundAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ApiError>();
            Assert.Equal("BUSINESS_NOT_FOUND", error!.Code);
        }
    }
}
