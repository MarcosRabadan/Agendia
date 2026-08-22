using MRC.Agendia.Domain.Entities;
using MRC.Agendia.Domain.Enums;
using MRC.Agendia.Infrastructure.Repositories;
using MRC.Agendia.Tests.Integration.Infrastructure;
// The sibling "...Integration.Business" namespace (a test folder) shadows the entity.
using BusinessEntity = MRC.Agendia.Domain.Entities.Business;

namespace MRC.Agendia.Tests.Integration.Waitlist
{
    /// <summary>
    /// The candidate query of #350 against a REAL PostgreSQL, for the shape InMemory cannot
    /// vouch for: an overlap bound that is NULL.
    ///
    /// <para>Null means "unbounded on that side" and happens at the edges of the day - a freed
    /// window running past midnight, or opening less than one service duration after it. It
    /// becomes <c>(@p IS NULL OR "StartTime" &lt; @p)</c>, and a provider that refused to
    /// translate it would throw inside the best-effort try/catch of the notification: swallowed,
    /// logged, and green everywhere else.</para>
    ///
    /// Skipped automatically when Docker is unavailable.
    /// </summary>
    [Collection(PostgresCollection.Name)]
    public class WaitlistRepositoryPostgresTests
    {
        private readonly PostgresContainerFixture _postgres;

        public WaitlistRepositoryPostgresTests(PostgresContainerFixture postgres)
        {
            _postgres = postgres;
        }

        [SkippableFact]
        public async Task Las_cotas_nulas_no_filtran_y_traducen_a_SQL()
        {
            Skip.IfNot(_postgres.Available, "Docker/Postgres not available; test skipped.");

            var day = new DateOnly(2035, 6, 4);
            Guid businessId, serviceId, employeeId;

            await using (var seed = _postgres.CreateContext())
            {
                var business = new BusinessEntity { IsActive = true, DefaultLanguage = "es" };
                var service = new Service { Business = business, DurationMinutes = 60 };
                var employee = new Employee { Business = business, IsActive = true, MaxConcurrentAppointments = 1 };
                seed.AddRange(business, service, employee);
                await seed.SaveChangesAsync();

                businessId = business.Id;
                serviceId = service.Id;
                employeeId = employee.Id;

                // One at each edge of the day plus one in the middle.
                seed.WaitlistEntries.AddRange(
                    Entry("just-after-midnight", new TimeOnly(0, 15)),
                    Entry("midday", new TimeOnly(10, 30)),
                    Entry("just-before-midnight", new TimeOnly(23, 45)));
                await seed.SaveChangesAsync();

                WaitlistEntry Entry(string clientUserId, TimeOnly startTime) => new()
                {
                    BusinessId = business.Id,
                    ServiceId = service.Id,
                    EmployeeId = employee.Id,
                    ClientUserId = clientUserId,
                    Date = day,
                    StartTime = startTime,
                    Status = WaitlistStatus.Waiting,
                    CreatedAt = DateTime.UtcNow,
                };
            }

            await using var ctx = _postgres.CreateContext();
            var repository = new WaitlistRepository(ctx);

            // Both bounds null: nothing is filtered out by time.
            var unbounded = await repository.GetWaitingCandidatesForSlotAsync(
                businessId, serviceId, day, null, null, employeeId, 10);
            Assert.Equal(3, unbounded.Count);

            // Only an upper bound: the window ran into the previous day.
            var upperOnly = await repository.GetWaitingCandidatesForSlotAsync(
                businessId, serviceId, day, new TimeOnly(11, 0), null, employeeId, 10);
            Assert.Equal(
                new[] { "just-after-midnight", "midday" },
                upperOnly.Select(c => c.ClientUserId).OrderBy(c => c).ToArray());

            // Only a lower bound: the window runs into the next one.
            var lowerOnly = await repository.GetWaitingCandidatesForSlotAsync(
                businessId, serviceId, day, null, new TimeOnly(9, 0), employeeId, 10);
            Assert.Equal(
                new[] { "just-before-midnight", "midday" },
                lowerOnly.Select(c => c.ClientUserId).OrderBy(c => c).ToArray());
        }
    }
}
