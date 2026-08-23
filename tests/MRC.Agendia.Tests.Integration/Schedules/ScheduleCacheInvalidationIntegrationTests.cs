using System.Net.Http.Json;
using MRC.Agendia.Application.Schedules.DTO;
using MRC.Agendia.Domain.Constants;
using MRC.Agendia.Tests.Integration.Infrastructure;

namespace MRC.Agendia.Tests.Integration.Schedules
{
    /// <summary>
    /// The full cycle the cache invalidation of #306 exists for: generate the year's schedule
    /// and read the calendar back, in the same breath (#345).
    ///
    /// It matters more than it looks. <c>ScheduleGenerationService</c> reads the business's
    /// templates THROUGH THE CACHE right before writing them, so on a brand new business it
    /// caches an EMPTY list. If the invalidation never lands, <c>IScheduleResolver</c> keeps
    /// answering "no templates" for the rest of the TTL: the calendar reports every day closed
    /// and the booking validator rejects everything with APPOINTMENT_OUTSIDE_SCHEDULE. Whether
    /// a business can be booked at all right after being set up hangs on that one flush.
    ///
    /// Plenty of tests fall over if the flush disappears entirely - 63 of them - but they do it
    /// by accident, while testing something else. This one says it out loud, so the guarantee
    /// has a name and a place.
    /// </summary>
    public class ScheduleCacheInvalidationIntegrationTests : IClassFixture<CustomWebApplicationFactory>
    {
        private const int Year = 2039;

        private readonly HttpClient _client;

        public ScheduleCacheInvalidationIntegrationTests(CustomWebApplicationFactory factory)
        {
            _client = factory.CreateClient();
        }

        [Fact]
        public async Task Generating_the_schedule_makes_the_calendar_reflect_it_immediately()
        {
            var owner = await TestProvisioning.ProvisionOwnerAsync(_client, "cache-cycle");

            // Reading the calendar FIRST is what makes this a real regression test: it populates
            // the template cache with the empty list of a business that has no schedule yet,
            // exactly the state the stale-cache bug fed on.
            var before = await GetCalendarAsync(owner.Business.Id);
            Assert.All(before, day => Assert.False(day.IsOpen));

            await BookableBusinessFactory.GenerateFullWeekScheduleAsync(_client, owner, Year);

            var after = await GetCalendarAsync(owner.Business.Id);

            Assert.All(after, day => Assert.True(day.IsOpen,
                $"{day.Date:yyyy-MM-dd} came back closed: the generated schedule is not visible yet."));
            Assert.All(after, day => Assert.Equal(new TimeOnly(9, 0), day.TimeSlots!.Single().StartTime));
        }

        private async Task<IReadOnlyList<CalendarDayDto>> GetCalendarAsync(Guid businessId)
        {
            var from = new DateOnly(Year, 6, 1);
            var to = from.AddDays(6);

            var response = await BookableBusinessFactory.SendAsync(_client, HttpMethod.Get,
                $"/api/businesses/{businessId}/schedules/calendar?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}",
                TestTokenFactory.Create($"admin-{Guid.NewGuid():N}", Roles.Admin));

            response.EnsureSuccessStatusCode();
            var days = await response.Content.ReadFromJsonAsync<List<CalendarDayDto>>();
            Assert.NotNull(days);
            Assert.NotEmpty(days!);
            return days!;
        }
    }
}
