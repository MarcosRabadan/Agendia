using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MRC.Agendia.Application.Appointments.DTO;
using MRC.Agendia.Application.Waitlist;
using MRC.Agendia.Application.Waitlist.DTO;
using MRC.Agendia.Domain.Enums;
using MRC.Agendia.Domain.Events;
using MRC.Agendia.Tests.Integration.Infrastructure;

namespace MRC.Agendia.Tests.Integration.Waitlist
{
    /// <summary>
    /// What the waitlist does against a REAL PostgreSQL, which is to say the parts EF InMemory
    /// cannot answer: the unique index behind the join race, and whether the notification's
    /// candidate query translates to SQL at all.
    ///
    /// <para>The "already waiting" pre-check is a check-then-act, so two overlapping joins can
    /// both pass it; the filtered unique index (with NULLS NOT DISTINCT, so "any employee"
    /// entries dedupe too) is the backstop, and its violation is translated into a domain error
    /// in the UnitOfWork - the client must see 400 DUPLICATE_WAITLIST_ENTRY, never a 500.</para>
    ///
    /// Skipped automatically when Docker is unavailable.
    /// </summary>
    [Collection(PostgresApiCollection.Name)]
    public class WaitlistApiPostgresTests
    {
        private const int Year = 2035;
        private static readonly DateOnly SlotDate = new(Year, 6, 4);
        private static readonly TimeOnly SlotTime = new(10, 0);

        private readonly PostgresWebApplicationFactory _factory;

        public WaitlistApiPostgresTests(PostgresWebApplicationFactory factory)
        {
            _factory = factory;
        }

        [SkippableFact]
        public async Task Concurrent_joins_of_the_same_slot_leave_a_single_entry()
        {
            Skip.IfNot(_factory.Available, "Docker/Postgres not available; test skipped.");
            await _factory.ResetDatabaseAsync();

            var client = _factory.CreateClient();
            var setup = await BookableBusinessFactory.CreateAsync(client, _factory.Services, "pg-waitlist", Year);
            var waiting = TestProvisioning.ProvisionClient("pg-waitlist");

            // Fill the slot (the only employee has capacity 1) so the waitlist opens up.
            var start = SlotDate.ToDateTime(SlotTime);
            (await BookableBusinessFactory.PostAppointmentAsync(client, setup.OwnerToken,
                new CreateAppointmentDto(setup.ClientUserId, setup.EmployeeId, setup.Service.Id,
                    start, start.AddMinutes(30), null))).EnsureSuccessStatusCode();

            // Same client, same slot, twice at once - "any employee" (null), which is the
            // case Postgres would treat as distinct without NULLS NOT DISTINCT.
            var dto = new JoinWaitlistDto(setup.BusinessId, setup.Service.Id, SlotDate, SlotTime, EmployeeId: null);
            var responses = await Task.WhenAll(
                BookableBusinessFactory.SendAsync(client, HttpMethod.Post, "/api/waitlist", waiting.Token, dto),
                BookableBusinessFactory.SendAsync(client, HttpMethod.Post, "/api/waitlist", waiting.Token, dto));

            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            var rejected = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.BadRequest);
            var error = await rejected.Content.ReadFromJsonAsync<ApiError>();
            Assert.Equal("DUPLICATE_WAITLIST_ENTRY", error!.Code);

            await using var db = _factory.CreateDbContext();
            Assert.Equal(1, await db.WaitlistEntries.CountAsync());
        }

        /// <summary>
        /// The overlap search of #350 against real SQL. The InMemory suite proves the rule but
        /// not that the query TRANSLATES: the two nullable bounds on StartTime become
        /// <c>(@p IS NULL OR "StartTime" &lt; @p)</c>, and a provider that refused them would
        /// throw inside the best-effort try/catch - swallowed, logged, and green everywhere else.
        /// That is precisely the failure this level exists to catch.
        /// </summary>
        [SkippableFact]
        public async Task A_queued_slot_that_overlaps_the_freed_class_is_notified()
        {
            Skip.IfNot(_factory.Available, "Docker/Postgres not available; test skipped.");
            await _factory.ResetDatabaseAsync();

            var client = _factory.CreateClient();
            var setup = await BookableBusinessFactory.CreateAsync(client, _factory.Services, "pg-wl-overlap", Year, durationMinutes: 60);
            var waiting = TestProvisioning.ProvisionClient("pg-wl-overlap");

            // 10:00-11:00 fills the only employee for the whole hour.
            var start = SlotDate.ToDateTime(SlotTime);
            var booked = await BookableBusinessFactory.PostAppointmentAsync(client, setup.OwnerToken,
                new CreateAppointmentDto(setup.ClientUserId, setup.EmployeeId, setup.Service.Id,
                    start, start.AddMinutes(60), null));
            booked.EnsureSuccessStatusCode();
            var appointment = await booked.Content.ReadFromJsonAsync<AppointmentDto>();

            // ...so 10:30 is full too, and queueing there is accepted.
            var join = await BookableBusinessFactory.SendAsync(client, HttpMethod.Post, "/api/waitlist", waiting.Token,
                new JoinWaitlistDto(setup.BusinessId, setup.Service.Id, SlotDate, new TimeOnly(10, 30), setup.EmployeeId));
            Assert.Equal(HttpStatusCode.OK, join.StatusCode);

            (await BookableBusinessFactory.SendAsync(client, HttpMethod.Delete,
                $"/api/Appointment/{appointment!.Id}", setup.OwnerToken)).EnsureSuccessStatusCode();

            await using var db = _factory.CreateDbContext();
            var entry = await db.WaitlistEntries.SingleAsync();
            Assert.Equal(WaitlistStatus.Notified, entry.Status);
            Assert.NotNull(entry.HoldUntil);
        }

        /// <summary>
        /// The hold expiry sweep end to end: real job, real repository, real advisory lock, real
        /// database. It was the only path of #350 whose wiring nothing exercised - the unit tests
        /// hand it entries built by hand, with their Service already attached, so they cannot see
        /// that the query has to LOAD it. Without that Include this throws, and in production the
        /// hosted service would swallow it and retry once a minute forever.
        /// </summary>
        [SkippableFact]
        public async Task An_expired_hold_hands_the_slot_to_the_next_overlapping_candidate()
        {
            Skip.IfNot(_factory.Available, "Docker/Postgres not available; test skipped.");
            await _factory.ResetDatabaseAsync();

            var client = _factory.CreateClient();
            var setup = await BookableBusinessFactory.CreateAsync(client, _factory.Services, "pg-wl-expiry", Year, durationMinutes: 60);
            var firstInQueue = TestProvisioning.ProvisionClient("pg-wl-expiry-1");
            var secondInQueue = TestProvisioning.ProvisionClient("pg-wl-expiry-2");

            var start = SlotDate.ToDateTime(SlotTime);
            var booked = await BookableBusinessFactory.PostAppointmentAsync(client, setup.OwnerToken,
                new CreateAppointmentDto(setup.ClientUserId, setup.EmployeeId, setup.Service.Id,
                    start, start.AddMinutes(60), null));
            booked.EnsureSuccessStatusCode();
            var appointment = await booked.Content.ReadFromJsonAsync<AppointmentDto>();

            // Queued at overlapping-but-different times; the first one gets the hold.
            await JoinAsync(client, firstInQueue.Token, setup, new TimeOnly(10, 30));
            await JoinAsync(client, secondInQueue.Token, setup, SlotTime);

            (await BookableBusinessFactory.SendAsync(client, HttpMethod.Delete,
                $"/api/Appointment/{appointment!.Id}", setup.OwnerToken)).EnsureSuccessStatusCode();

            // The hold runs out without them booking.
            await using (var db = _factory.CreateDbContext())
            {
                var held = await db.WaitlistEntries.SingleAsync(w => w.ClientUserId == firstInQueue.UserId);
                Assert.Equal(WaitlistStatus.Notified, held.Status);
                held.HoldUntil = DateTime.UtcNow.AddMinutes(-1);
                await db.SaveChangesAsync();
            }

            using (var scope = _factory.Services.CreateScope())
            {
                var processor = scope.ServiceProvider.GetRequiredService<WaitlistHoldProcessor>();
                Assert.Equal(1, await processor.ExpireDueHoldsAsync());
            }

            await using var check = _factory.CreateDbContext();
            var expired = await check.WaitlistEntries.SingleAsync(w => w.ClientUserId == firstInQueue.UserId);
            var next = await check.WaitlistEntries.SingleAsync(w => w.ClientUserId == secondInQueue.UserId);

            Assert.Equal(WaitlistStatus.Expired, expired.Status);
            // The turn passed to the 10:00 entry, whose slot overlaps the 10:30 one just released.
            Assert.Equal(WaitlistStatus.Notified, next.Status);
            Assert.NotNull(next.HoldUntil);
        }

        /// <summary>
        /// Two cancellations freeing windows that both overlap the same queued slot, at the same
        /// time, against the real advisory lock: whatever the interleaving, that client is
        /// notified EXACTLY once. Widening the search widened what can race, and InMemory has no
        /// shared database to race against.
        /// </summary>
        [SkippableFact]
        public async Task Concurrent_cancellations_notify_the_same_client_only_once()
        {
            Skip.IfNot(_factory.Available, "Docker/Postgres not available; test skipped.");
            await _factory.ResetDatabaseAsync();

            var client = _factory.CreateClient();
            var setup = await BookableBusinessFactory.CreateAsync(client, _factory.Services, "pg-wl-race", Year, durationMinutes: 60);
            var waiting = TestProvisioning.ProvisionClient("pg-wl-race");

            var first = await BookAsync(client, setup, SlotTime);
            var second = await BookAsync(client, setup, new TimeOnly(11, 0));

            // 10:30-11:30 overlaps both classes, so it is full and joining is allowed.
            var join = await JoinAsync(client, waiting.Token, setup, new TimeOnly(10, 30));
            Assert.Equal(HttpStatusCode.OK, join.StatusCode);

            await Task.WhenAll(
                BookableBusinessFactory.SendAsync(client, HttpMethod.Delete, $"/api/Appointment/{first.Id}", setup.OwnerToken),
                BookableBusinessFactory.SendAsync(client, HttpMethod.Delete, $"/api/Appointment/{second.Id}", setup.OwnerToken));

            await using var db = _factory.CreateDbContext();
            var entry = await db.WaitlistEntries.SingleAsync();
            Assert.Equal(WaitlistStatus.Notified, entry.Status);

            var announced = await db.OutboxMessages
                .CountAsync(m => m.Type == nameof(WaitlistSlotAvailable) && m.Payload.Contains(entry.Id.ToString()));
            Assert.Equal(1, announced);
        }

        /// <summary>
        /// An "any employee" hold running out, end to end (#351). The sweep used to walk away
        /// without looking for anybody - it had no employee to query with - so the whole queue
        /// behind it waited for a turn that never came. Nothing else would notify that slot again:
        /// the only other trigger is a cancellation, and a slot nobody rebooked has none left.
        ///
        /// <para>Also the case that matters most: the seat freed belongs to the BUSINESS, so it
        /// can go to somebody who asked for a particular teacher - which is what the query filter
        /// had to stop ruling out, and what the capacity probe is there to decide.</para>
        /// </summary>
        [SkippableFact]
        public async Task An_expired_any_employee_hold_passes_the_turn_on()
        {
            Skip.IfNot(_factory.Available, "Docker/Postgres not available; test skipped.");
            await _factory.ResetDatabaseAsync();

            var client = _factory.CreateClient();
            var setup = await BookableBusinessFactory.CreateAsync(client, _factory.Services, "pg-wl-any", Year, durationMinutes: 60);
            var anyTeacherWillDo = TestProvisioning.ProvisionClient("pg-wl-any-1");
            var wantsThisTeacher = TestProvisioning.ProvisionClient("pg-wl-any-2");

            var appointment = await BookAsync(client, setup, SlotTime);

            // First in the queue asks for whoever; second names the teacher, half an hour later.
            Assert.Equal(HttpStatusCode.OK,
                (await JoinAsync(client, anyTeacherWillDo.Token, setup, SlotTime, anyEmployee: true)).StatusCode);
            Assert.Equal(HttpStatusCode.OK,
                (await JoinAsync(client, wantsThisTeacher.Token, setup, new TimeOnly(10, 30))).StatusCode);

            (await BookableBusinessFactory.SendAsync(client, HttpMethod.Delete,
                $"/api/Appointment/{appointment.Id}", setup.OwnerToken)).EnsureSuccessStatusCode();

            // The first one gets the hold and lets it run out without booking.
            await using (var db = _factory.CreateDbContext())
            {
                var held = await db.WaitlistEntries.SingleAsync(w => w.ClientUserId == anyTeacherWillDo.UserId);
                Assert.Equal(WaitlistStatus.Notified, held.Status);
                Assert.Null(held.EmployeeId);

                // And the second one is STILL waiting at this point: one freed seat, one
                // notification. Without this the final assert could not tell who notified them -
                // the cancellation or the expiry, which is the whole subject of the test.
                var stillQueued = await db.WaitlistEntries.SingleAsync(w => w.ClientUserId == wantsThisTeacher.UserId);
                Assert.Equal(WaitlistStatus.Waiting, stillQueued.Status);

                held.HoldUntil = DateTime.UtcNow.AddMinutes(-1);
                await db.SaveChangesAsync();
            }

            using (var scope = _factory.Services.CreateScope())
            {
                var processor = scope.ServiceProvider.GetRequiredService<WaitlistHoldProcessor>();
                Assert.Equal(1, await processor.ExpireDueHoldsAsync());
            }

            await using var check = _factory.CreateDbContext();
            var expired = await check.WaitlistEntries.SingleAsync(w => w.ClientUserId == anyTeacherWillDo.UserId);
            var next = await check.WaitlistEntries.SingleAsync(w => w.ClientUserId == wantsThisTeacher.UserId);

            Assert.Equal(WaitlistStatus.Expired, expired.Status);
            Assert.Equal(WaitlistStatus.Notified, next.Status);
            Assert.NotNull(next.HoldUntil);
        }

        // ----- Helpers -----

        /// <param name="anyEmployee">
        /// True to queue for whoever offers the class (EmployeeId null). A flag and not a nullable
        /// id, so "not specified" and "explicitly nobody" cannot be confused.
        /// </param>
        private static Task<HttpResponseMessage> JoinAsync(HttpClient client,
                                                           string token,
                                                           BookableBusiness setup,
                                                           TimeOnly at,
                                                           bool anyEmployee = false)
            => BookableBusinessFactory.SendAsync(client, HttpMethod.Post, "/api/waitlist", token,
                new JoinWaitlistDto(setup.BusinessId, setup.Service.Id, SlotDate, at,
                    anyEmployee ? null : setup.EmployeeId));

        private static async Task<AppointmentDto> BookAsync(HttpClient client, BookableBusiness setup, TimeOnly at)
        {
            var start = SlotDate.ToDateTime(at);
            var response = await BookableBusinessFactory.PostAppointmentAsync(client, setup.OwnerToken,
                new CreateAppointmentDto(setup.ClientUserId, setup.EmployeeId, setup.Service.Id,
                    start, start.AddMinutes(60), null));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<AppointmentDto>())!;
        }
    }
}
