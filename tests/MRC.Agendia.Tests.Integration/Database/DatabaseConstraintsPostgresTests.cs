using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MRC.Agendia.Domain.Entities;
using MRC.Agendia.Domain.Enums;
using MRC.Agendia.Domain.Exceptions;
using MRC.Agendia.Infrastructure;
using MRC.Agendia.Infrastructure.Caching;
using MRC.Agendia.Tests.Integration.Infrastructure;
// The sibling "...Integration.Business" namespace (a test folder) shadows the entity.
using BusinessEntity = MRC.Agendia.Domain.Entities.Business;

namespace MRC.Agendia.Tests.Integration.Database
{
    /// <summary>
    /// Verifies the unique/filtered indexes against a REAL PostgreSQL (Testcontainers).
    /// EF InMemory does not enforce indexes/constraints, so a SQL-only bug (e.g. the
    /// schedule-override unique index that produced a 500 in #188) passes unnoticed under
    /// the green InMemory suite. The fixture builds the full model schema - indexes
    /// included - so these duplicate inserts must be rejected.
    ///
    /// Skipped automatically when Docker is unavailable, mirroring
    /// <c>BookingConcurrencyGuardPostgresTests</c>.
    /// </summary>
    [Collection(PostgresCollection.Name)]
    public class DatabaseConstraintsPostgresTests
    {
        private readonly PostgresContainerFixture _postgres;

        public DatabaseConstraintsPostgresTests(PostgresContainerFixture postgres)
        {
            _postgres = postgres;
        }

        [SkippableFact]
        public async Task ScheduleOverride_DuplicateBusinessDate_IsRejected()
        {
            Skip.IfNot(_postgres.Available, "Docker/Postgres not available; constraints test skipped.");

            await using var db = _postgres.CreateContext();
            var business = await SeedBusinessAsync(db);
            var date = new DateOnly(2026, 12, 25);

            db.ScheduleOverrides.Add(NewOverride(business.Id, date, "Navidad"));
            await db.SaveChangesAsync();

            // IX_ScheduleOverride_BusinessId_Date is unique: a second override for the
            // same (business, date) violates it. This is the #188 scenario that the
            // InMemory suite could not catch.
            //
            // Saved through the RAW context on purpose: this one asserts the index exists at the
            // database level. What the application gets out of that violation is a different
            // question, and its own test right below goes through UnitOfWork for it (#344).
            db.ScheduleOverrides.Add(NewOverride(business.Id, date, "Duplicado"));
            await AssertUniqueViolationAsync(() => db.SaveChangesAsync());
        }

        /// <summary>
        /// Of the three unique indexes in the model, UnitOfWork translated two. This one was
        /// missing, so a check-then-insert race on an override - a double submit is enough - came
        /// out as 500 INTERNAL_ERROR, while the very same operation answers 400 when it wins the
        /// race. The typed exception already existed, was already mapped and already documented.
        /// </summary>
        [SkippableFact]
        public async Task ScheduleOverride_DuplicateBusinessDate_ViaUnitOfWork_ThrowsTypedDomainException()
        {
            Skip.IfNot(_postgres.Available, "Docker/Postgres not available; constraints test skipped.");

            await using var db = _postgres.CreateContext();
            var business = await SeedBusinessAsync(db);
            var unitOfWork = NewUnitOfWork(db);
            var date = new DateOnly(2026, 12, 25);

            db.ScheduleOverrides.Add(NewOverride(business.Id, date, "Navidad"));
            await unitOfWork.Save();

            db.ScheduleOverrides.Add(NewOverride(business.Id, date, "Duplicado"));
            await Assert.ThrowsAsync<ScheduleOverrideConflictException>(() => unitOfWork.Save());
        }

        /// <summary>
        /// Control for the translation: only the KNOWN constraints are turned into domain
        /// exceptions. Anything else - here a duplicate primary key, also a 23505 - keeps coming
        /// out raw, so the catch cannot quietly swallow a violation nobody has thought about.
        /// </summary>
        [SkippableFact]
        public async Task AnUnknownUniqueViolation_IsNotSwallowed()
        {
            Skip.IfNot(_postgres.Available, "Docker/Postgres not available; constraints test skipped.");

            var id = Guid.NewGuid();
            await using (var seed = _postgres.CreateContext())
            {
                seed.Businesses.Add(new BusinessEntity { Id = id, IsActive = true, DefaultLanguage = "es" });
                await seed.SaveChangesAsync();
            }

            await using var db = _postgres.CreateContext();
            var unitOfWork = NewUnitOfWork(db);

            db.Businesses.Add(new BusinessEntity { Id = id, IsActive = true, DefaultLanguage = "es" });

            var ex = await Assert.ThrowsAsync<DbUpdateException>(() => unitOfWork.Save());
            var pg = ex.InnerException as Npgsql.PostgresException;
            Assert.NotNull(pg);
            Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation, pg!.SqlState);
        }

        [SkippableFact]
        public async Task WaitlistEntry_DuplicateActiveSlot_IsRejected_ButReJoinAfterCancelIsAllowed()
        {
            Skip.IfNot(_postgres.Available, "Docker/Postgres not available; constraints test skipped.");

            await using var db = _postgres.CreateContext();
            var business = await SeedBusinessAsync(db);
            var service = await SeedServiceAsync(db, business.Id);
            var clientUserId = $"harmony-{Guid.NewGuid():N}";
            var date = new DateOnly(2026, 6, 7);
            var start = new TimeOnly(16, 0);

            WaitlistEntry Entry(WaitlistStatus status) => new()
            {
                BusinessId = business.Id,
                ServiceId = service.Id,
                ClientUserId = clientUserId,
                EmployeeId = null,
                Date = date,
                StartTime = start,
                Status = status,
                CreatedAt = DateTime.UtcNow
            };

            db.WaitlistEntries.Add(Entry(WaitlistStatus.Waiting));
            await db.SaveChangesAsync();

            // A second Waiting entry for the same client+slot violates the filtered
            // unique index IX_WaitlistEntry_UniqueWaiting.
            db.WaitlistEntries.Add(Entry(WaitlistStatus.Waiting));
            await AssertUniqueViolationAsync(() => db.SaveChangesAsync());

            // The filter is WHERE Status = Waiting, so cancelling the first entry and
            // re-joining the same slot is allowed.
            db.ChangeTracker.Clear();
            var existing = await db.WaitlistEntries.FirstAsync(w => w.ClientUserId == clientUserId);
            existing.Status = WaitlistStatus.Cancelled;
            await db.SaveChangesAsync();

            db.WaitlistEntries.Add(Entry(WaitlistStatus.Waiting));
            await db.SaveChangesAsync(); // must NOT throw
        }

        [SkippableFact]
        public async Task WaitlistEntry_DuplicateActiveSlot_ViaUnitOfWork_ThrowsTypedDomainException()
        {
            Skip.IfNot(_postgres.Available, "Docker/Postgres not available; constraints test skipped.");

            await using var db = _postgres.CreateContext();
            var business = await SeedBusinessAsync(db);
            var service = await SeedServiceAsync(db, business.Id);
            var unitOfWork = new UnitOfWork(db, new PendingCacheInvalidations(new MemoryCache(new MemoryCacheOptions())));
            var clientUserId = $"harmony-{Guid.NewGuid():N}";
            var date = new DateOnly(2026, 6, 7);
            var start = new TimeOnly(16, 0);

            WaitlistEntry Entry() => new()
            {
                BusinessId = business.Id,
                ServiceId = service.Id,
                ClientUserId = clientUserId,
                EmployeeId = null,
                Date = date,
                StartTime = start,
                Status = WaitlistStatus.Waiting,
                CreatedAt = DateTime.UtcNow
            };

            db.WaitlistEntries.Add(Entry());
            await unitOfWork.Save();

            // A check-then-insert race that slips past the pre-check and hits the unique
            // index must surface through UnitOfWork.Save as the TYPED domain exception
            // (DuplicateWaitlistEntryException -> clean 4xx), not a raw DbUpdateException (500).
            db.WaitlistEntries.Add(Entry());
            await Assert.ThrowsAsync<DuplicateWaitlistEntryException>(() => unitOfWork.Save());
        }

        [SkippableFact]
        public async Task ScheduleTemplate_SecondDefaultForTheBusiness_ViaUnitOfWork_ThrowsTypedDomainException()
        {
            Skip.IfNot(_postgres.Available, "Docker/Postgres not available; constraints test skipped.");

            await using var db = _postgres.CreateContext();
            var business = await SeedBusinessAsync(db);
            var unitOfWork = new UnitOfWork(db, new PendingCacheInvalidations(new MemoryCache(new MemoryCacheOptions())));

            ScheduleTemplate Template(string name, bool isDefault, int year) => new()
            {
                BusinessId = business.Id,
                Name = name,
                EffectiveFrom = new DateOnly(year, 1, 1),
                EffectiveTo = new DateOnly(year, 12, 31),
                IsDefault = isDefault,
                CreatedAt = DateTime.UtcNow
            };

            db.ScheduleTemplates.Add(Template("Base", isDefault: true, 2035));
            await unitOfWork.Save();

            // Nothing in the application layer ever stopped a second default, and with two of
            // them the tie-break had nothing left to separate them: the same date resolved to
            // a different template depending on who asked (#307). The filtered unique index
            // stops it, and UnitOfWork must surface it as a TYPED domain exception (clean 4xx)
            // rather than a raw DbUpdateException (500).
            db.ScheduleTemplates.Add(Template("Otra", isDefault: true, 2036));
            await Assert.ThrowsAsync<DuplicateDefaultScheduleTemplateException>(() => unitOfWork.Save());
        }

        [SkippableFact]
        public async Task ScheduleTemplate_SeveralNonDefaultsForTheBusiness_AreAllowed()
        {
            Skip.IfNot(_postgres.Available, "Docker/Postgres not available; constraints test skipped.");

            await using var db = _postgres.CreateContext();
            var business = await SeedBusinessAsync(db);
            var unitOfWork = new UnitOfWork(db, new PendingCacheInvalidations(new MemoryCache(new MemoryCacheOptions())));

            // The index is FILTERED: it constrains the defaults only. A business normally has
            // several ordinary templates and they must keep coexisting.
            for (var year = 2035; year <= 2037; year++)
            {
                db.ScheduleTemplates.Add(new ScheduleTemplate
                {
                    BusinessId = business.Id,
                    Name = $"Curso {year}",
                    EffectiveFrom = new DateOnly(year, 1, 1),
                    EffectiveTo = new DateOnly(year, 12, 31),
                    IsDefault = false,
                    CreatedAt = DateTime.UtcNow
                });
            }

            await unitOfWork.Save();

            Assert.Equal(3, await db.ScheduleTemplates.CountAsync(t => t.BusinessId == business.Id));
        }

        // ----- helpers -----

        private static UnitOfWork NewUnitOfWork(AgendiaDbContext db)
            => new(db, new PendingCacheInvalidations(new MemoryCache(new MemoryCacheOptions())));

        private static async Task AssertUniqueViolationAsync(Func<Task> act)
        {
            var ex = await Assert.ThrowsAsync<DbUpdateException>(act);
            // Assert it is specifically a unique-key violation (SQLSTATE 23505), not some
            // other DbUpdateException (e.g. a FK violation), so the test really exercises
            // the unique index and cannot false-pass.
            var pg = ex.InnerException as Npgsql.PostgresException;
            Assert.NotNull(pg);
            Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation, pg!.SqlState);
        }

        private static ScheduleOverride NewOverride(Guid businessId, DateOnly date, string reason) => new()
        {
            BusinessId = businessId,
            Date = date,
            OverrideType = ScheduleOverrideType.Closed,
            Reason = reason,
            CreatedAt = DateTime.UtcNow
        };

        private static async Task<BusinessEntity> SeedBusinessAsync(AgendiaDbContext db)
        {
            var business = new BusinessEntity { IsActive = true, DefaultLanguage = "es" };
            db.Businesses.Add(business);
            await db.SaveChangesAsync();
            return business;
        }

        private static async Task<Service> SeedServiceAsync(AgendiaDbContext db, Guid businessId)
        {
            var service = new Service { BusinessId = businessId, DurationMinutes = 30 };
            db.Services.Add(service);
            await db.SaveChangesAsync();
            return service;
        }
    }
}
