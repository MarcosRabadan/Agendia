using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MRC.Agendia.Application.Schedules.DTO;
using MRC.Agendia.Domain.Constants;
using MRC.Agendia.Domain.Enums;
using MRC.Agendia.Tests.Integration.Infrastructure;

namespace MRC.Agendia.Tests.Integration.Schedules
{
    /// <summary>
    /// A schedule may only be hung off a business that exists (#346).
    ///
    /// Runs against a REAL PostgreSQL because that is the only level where the defect is
    /// visible: the InMemory provider does not enforce foreign keys, so creating a template
    /// with a made-up businessId succeeds there and a test written at the default level would
    /// report a false green. On Postgres the INSERT hit
    /// FK_ScheduleTemplates_Businesses_BusinessId, and UnitOfWork only translates uniqueness
    /// violations (23505), so the foreign-key one (23503) surfaced as a raw DbUpdateException
    /// and the middleware's catch-all turned it into a 500.
    ///
    /// Only an Admin - or the M2M provisioning token, which carries the Admin role - can reach
    /// this: Owner and Employee callers are denied earlier, which is why it went unnoticed.
    ///
    /// Skipped automatically when Docker is unavailable.
    /// </summary>
    [Collection(PostgresApiCollection.Name)]
    public class ScheduleBusinessExistencePostgresTests
    {
        private readonly PostgresWebApplicationFactory _factory;

        public ScheduleBusinessExistencePostgresTests(PostgresWebApplicationFactory factory)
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
            var missingBusinessId = Guid.NewGuid();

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

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/businesses/{missingBusinessId}/schedules/templates")
            {
                Content = JsonContent.Create(dto)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<ApiError>();
            Assert.Equal("BUSINESS_NOT_FOUND", error!.Code);

            // The request must die at authorization, well before the INSERT that used to fail.
            await using var db = _factory.CreateDbContext();
            Assert.Empty(await db.ScheduleTemplates.ToListAsync());
        }
    }
}
