using Microsoft.Extensions.Logging.Abstractions;
using MRC.Agendia.Application.Common;
using MRC.Agendia.Application.Appointments;
using MRC.Agendia.Application.Availability;
using MRC.Agendia.Application.Waitlist;
using MRC.Agendia.Domain.Entities;
using MRC.Agendia.Domain.Enums;
using MRC.Agendia.Domain.Events;
using MRC.Agendia.Domain.Interfaces;
using NSubstitute;
using BusinessEntity = MRC.Agendia.Domain.Entities.Business;

namespace MRC.Agendia.Tests.Unit.Application.Waitlist
{
    /// <summary>
    /// Unit tests for the hold expiry sweep (#268): a hold that ran out is marked Expired
    /// and the slot moves to the next client in the queue, but only while it is really
    /// free.
    /// </summary>
    public class WaitlistHoldProcessorTests
    {
        private static readonly Guid BusinessId = TestIds.Of(1);
        private static readonly Guid ServiceId = TestIds.Of(2);
        private static readonly Guid EmployeeId = TestIds.Of(3);
        private static readonly DateOnly Date = new(2035, 6, 4);
        private static readonly TimeOnly StartTime = new(10, 0);

        private readonly IWaitlistRepository _repository = Substitute.For<IWaitlistRepository>();
        private readonly IAvailabilityService _availability = Substitute.For<IAvailabilityService>();
        private readonly IBusinessRepository _businessRepository = Substitute.For<IBusinessRepository>();
        private readonly IBookingConcurrencyGuard _guard = Substitute.For<IBookingConcurrencyGuard>();
        private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
        private readonly IClock _clock = Substitute.For<IClock>();
        private readonly WaitlistHoldProcessor _sut;

        public WaitlistHoldProcessorTests()
        {
            _clock.TimeZoneId.Returns("Europe/Madrid");
            // The guard just runs the critical section directly in unit tests.
            _guard.ExecuteSerializedAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<Func<Task>>(), Arg.Any<CancellationToken>())
                .Returns(ci => ci.Arg<Func<Task>>()());
            _businessRepository.GetActiveByIdAsync(BusinessId, Arg.Any<CancellationToken>())
                .Returns(new BusinessEntity { DefaultLanguage = "es" });

            _sut = NewProcessor(new WaitlistOptions());
        }

        private WaitlistHoldProcessor NewProcessor(WaitlistOptions options) => new(
            _repository, _availability, _businessRepository, _guard, _unitOfWork,
            _clock, options, NullLogger<WaitlistHoldProcessor>.Instance);

        [Fact]
        public async Task An_expired_hold_moves_the_slot_to_the_next_in_the_queue()
        {
            var expired = Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1));
            var next = Entry("client-2", WaitlistStatus.Waiting);
            _repository.GetExpiredHoldsAsync(Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new List<WaitlistEntry> { expired });
            Candidates(next);
            _availability.GetSlotCapacityAsync(BusinessId, Date, StartTime, ServiceId, EmployeeId, Arg.Any<CancellationToken>())
                .Returns(1);

            var processed = await _sut.ExpireDueHoldsAsync();

            Assert.Equal(1, processed);
            Assert.Equal(WaitlistStatus.Expired, expired.Status);

            // The next client is now the one holding it, with a fresh window and its event.
            Assert.Equal(WaitlistStatus.Notified, next.Status);
            Assert.NotNull(next.HoldUntil);
            var raised = Assert.Single(next.DomainEvents.OfType<WaitlistSlotAvailable>());
            Assert.Equal(next.HoldUntil, raised.HoldUntil);
        }

        [Fact]
        public async Task A_slot_that_filled_up_again_expires_the_hold_without_notifying()
        {
            var expired = Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1));
            var next = Entry("client-2", WaitlistStatus.Waiting);
            _repository.GetExpiredHoldsAsync(Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new List<WaitlistEntry> { expired });
            Candidates(next);
            // Someone booked it in the meantime.
            _availability.GetSlotCapacityAsync(BusinessId, Date, StartTime, ServiceId, EmployeeId, Arg.Any<CancellationToken>())
                .Returns(0);

            await _sut.ExpireDueHoldsAsync();

            Assert.Equal(WaitlistStatus.Expired, expired.Status);
            Assert.Equal(WaitlistStatus.Waiting, next.Status);
            Assert.Empty(next.DomainEvents);
        }

        [Fact]
        public async Task Nothing_due_does_nothing()
        {
            _repository.GetExpiredHoldsAsync(Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new List<WaitlistEntry>());

            Assert.Equal(0, await _sut.ExpireDueHoldsAsync());
            await _unitOfWork.DidNotReceiveWithAnyArgs().Save();
        }

        /// <summary>
        /// The expiring hold frees ITS window, so the queue it moves on to is everybody whose
        /// slot overlaps it, not only whoever asked for the same start time (#350).
        /// </summary>
        [Fact]
        public async Task The_freed_window_is_searched_by_overlap()
        {
            var expired = Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1));
            _repository.GetExpiredHoldsAsync(Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new List<WaitlistEntry> { expired });
            Candidates();

            await _sut.ExpireDueHoldsAsync();

            // 10:00 + 60 min of service: anybody starting after 09:00 and before 11:00 overlaps.
            await _repository.Received(1).GetWaitingCandidatesForSlotAsync(
                BusinessId, ServiceId, Date, new TimeOnly(11, 0), new TimeOnly(9, 0), EmployeeId,
                Arg.Any<int>(), Arg.Any<CancellationToken>());
        }

        /// <summary>
        /// And a candidate whose own slot is still blocked must not starve the ones behind it:
        /// the sweep walks the queue and hands the slot to the first that actually fits.
        /// </summary>
        [Fact]
        public async Task A_candidate_that_still_does_not_fit_does_not_block_the_next_one()
        {
            var expired = Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1));
            var blocked = Entry("client-2", WaitlistStatus.Waiting, startTime: new TimeOnly(10, 30));
            var fits = Entry("client-3", WaitlistStatus.Waiting);
            _repository.GetExpiredHoldsAsync(Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new List<WaitlistEntry> { expired });
            Candidates(blocked, fits);
            _availability.GetSlotCapacityAsync(BusinessId, Date, new TimeOnly(10, 30), ServiceId, EmployeeId, Arg.Any<CancellationToken>())
                .Returns(0);
            _availability.GetSlotCapacityAsync(BusinessId, Date, StartTime, ServiceId, EmployeeId, Arg.Any<CancellationToken>())
                .Returns(1);

            await _sut.ExpireDueHoldsAsync();

            Assert.Equal(WaitlistStatus.Waiting, blocked.Status);
            Assert.Equal(WaitlistStatus.Notified, fits.Status);
        }

        // #351: an "any employee" hold used to bail out before looking for anybody, so the whole
        // queue behind it waited for a turn that never came. Nothing else would ever notify that
        // slot again: the only other trigger is a cancellation, and a slot nobody rebooked has
        // none left to cancel. The three tests that existed all used an entry WITH an employee -
        // the branch that worked.

        [Fact]
        public async Task An_expired_any_employee_hold_moves_the_slot_to_the_next_in_the_queue()
        {
            var expired = Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1), anyEmployee: true);
            var next = Entry("client-2", WaitlistStatus.Waiting, anyEmployee: true);
            ExpiredHolds(expired);
            Candidates(next);
            SlotCapacity(employeeId: null, capacity: 1);

            await _sut.ExpireDueHoldsAsync();

            Assert.Equal(WaitlistStatus.Expired, expired.Status);
            Assert.Equal(WaitlistStatus.Notified, next.Status);
            Assert.NotNull(next.HoldUntil);
            Assert.Single(next.DomainEvents.OfType<WaitlistSlotAvailable>());
        }

        /// <summary>
        /// The seat that frees belongs to the BUSINESS, so it can go to somebody who asked for a
        /// particular teacher - as long as that teacher has room, which the capacity probe is what
        /// decides. So the query must be asked with no employee at all.
        /// </summary>
        [Fact]
        public async Task An_expired_any_employee_hold_asks_without_an_employee()
        {
            ExpiredHolds(Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1), anyEmployee: true));
            Candidates();

            await _sut.ExpireDueHoldsAsync();

            await _repository.Received(1).GetWaitingCandidatesForSlotAsync(
                BusinessId, ServiceId, Date, Arg.Any<TimeOnly?>(), Arg.Any<TimeOnly?>(),
                null, Arg.Any<int>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task An_expired_any_employee_hold_can_hand_the_slot_to_someone_waiting_for_a_specific_employee()
        {
            var expired = Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1), anyEmployee: true);
            var wantsThisTeacher = Entry("client-2", WaitlistStatus.Waiting);
            ExpiredHolds(expired);
            Candidates(wantsThisTeacher);
            SlotCapacity(EmployeeId, capacity: 1);

            await _sut.ExpireDueHoldsAsync();

            Assert.Equal(WaitlistStatus.Notified, wantsThisTeacher.Status);
        }

        [Fact]
        public async Task An_expired_any_employee_hold_skips_a_candidate_whose_employee_is_full()
        {
            var expired = Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1), anyEmployee: true);
            var teacherIsFull = Entry("client-2", WaitlistStatus.Waiting);
            var anyTeacherWillDo = Entry("client-3", WaitlistStatus.Waiting, anyEmployee: true);
            ExpiredHolds(expired);
            Candidates(teacherIsFull, anyTeacherWillDo);
            SlotCapacity(EmployeeId, capacity: 0);
            SlotCapacity(employeeId: null, capacity: 1);

            await _sut.ExpireDueHoldsAsync();

            Assert.Equal(WaitlistStatus.Waiting, teacherIsFull.Status);
            Assert.Equal(WaitlistStatus.Notified, anyTeacherWillDo.Status);
        }

        /// <summary>
        /// Same clamp as the notification on a freed appointment, and same reason to test it: a
        /// zero in the config would become Take(0) and the sweep would expire holds without ever
        /// passing the turn on - no notification, no error, nothing in the log.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public async Task An_absurd_candidate_limit_still_looks_at_one(int configured)
        {
            var sut = NewProcessor(new WaitlistOptions { NotifyCandidateLimit = configured });
            var expired = Entry("client-1", WaitlistStatus.Notified, DateTime.UtcNow.AddMinutes(-1));
            _repository.GetExpiredHoldsAsync(Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new List<WaitlistEntry> { expired });
            Candidates();

            await sut.ExpireDueHoldsAsync();

            await _repository.Received(1).GetWaitingCandidatesForSlotAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<TimeOnly?>(),
                Arg.Any<TimeOnly?>(), Arg.Any<Guid?>(), 1, Arg.Any<CancellationToken>());
        }

        private void ExpiredHolds(params WaitlistEntry[] entries)
            => _repository.GetExpiredHoldsAsync(Arg.Any<DateTime>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(entries.ToList());

        /// <summary>
        /// Capacity for the slot as ONE candidate would ask it. The employee is matched by value,
        /// not by <c>Arg.Any</c>, because an "any employee" candidate asks with null and the whole
        /// point is telling the two apart.
        /// </summary>
        private void SlotCapacity(Guid? employeeId, int? capacity)
            => _availability.GetSlotCapacityAsync(BusinessId, Date, Arg.Any<TimeOnly>(), ServiceId, employeeId, Arg.Any<CancellationToken>())
                .Returns(capacity);

        private void Candidates(params WaitlistEntry[] entries)
            => _repository.GetWaitingCandidatesForSlotAsync(
                    Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<TimeOnly?>(),
                    Arg.Any<TimeOnly?>(), Arg.Any<Guid?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(entries);

        /// <param name="anyEmployee">
        /// True for an entry that takes the slot from whoever (EmployeeId null), the case #351 was
        /// about. A flag and not a nullable id, so "not specified" and "explicitly nobody" cannot
        /// be confused.
        /// </param>
        private static WaitlistEntry Entry(string clientUserId,
                                           WaitlistStatus status,
                                           DateTime? holdUntil = null,
                                           TimeOnly? startTime = null,
                                           bool anyEmployee = false) => new()
                                           {
                                               Id = Guid.NewGuid(),
                                               BusinessId = BusinessId,
                                               ServiceId = ServiceId,
                                               EmployeeId = anyEmployee ? null : EmployeeId,
                                               ClientUserId = clientUserId,
                                               Date = Date,
                                               StartTime = startTime ?? StartTime,
                                               Status = status,
                                               HoldUntil = holdUntil,
                                               CreatedAt = DateTime.UtcNow,
                                               // The repository loads it with the expired hold: the sweep needs the
                                               // duration to work out which queued slots overlap the one it frees.
                                               Service = new Service { Id = ServiceId, DurationMinutes = 60 },
                                           };
    }
}
