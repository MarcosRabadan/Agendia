using MRC.Agendia.Infrastructure.Caching;
using MRC.Agendia.Infrastructure;
using MRC.Agendia.Tests.Integration.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using BusinessEntity = MRC.Agendia.Domain.Entities.Business;

namespace MRC.Agendia.Tests.Integration.Persistence
{
    /// <summary>
    /// WHEN <see cref="UnitOfWork"/> flushes the queued cache invalidations (#306, #345).
    ///
    /// The decorators' own tests call <c>Flush()</c> by hand, with a comment standing in for
    /// the real caller - so the half of #306 that actually fixed the bug, deciding that the
    /// eviction waits for the COMMIT, had nothing holding it down. Reintroducing it (flushing
    /// inside the transaction, as the code did before #306) left the whole suite green.
    ///
    /// These run against a REAL PostgreSQL because that is the only place the behaviour
    /// exists: <c>ExecuteInTransactionAsync</c> short-circuits on a non-relational provider
    /// (<c>UnitOfWork.cs</c>, the <c>IsRelational</c> guard), so on EF InMemory no transaction
    /// is ever opened, <c>_inTransaction</c> stays false and the distinction under test
    /// disappears. An InMemory version of these tests would pass either way.
    ///
    /// Skipped automatically when Docker is unavailable.
    /// </summary>
    [Collection(PostgresCollection.Name)]
    public class UnitOfWorkPostgresTests
    {
        private const string Key = "schedule-templates:some-business";

        private readonly PostgresContainerFixture _fixture;

        public UnitOfWorkPostgresTests(PostgresContainerFixture fixture)
        {
            _fixture = fixture;
        }

        [SkippableFact]
        public async Task Save_outside_a_transaction_flushes_the_pending_invalidations()
        {
            Skip.IfNot(_fixture.Available, "Docker/Postgres not available; test skipped.");

            var (cache, pending, context, unitOfWork) = Build();
            await using var db = context;

            cache.Set(Key, "stale");
            pending.Add(Key);
            context.Businesses.Add(NewBusiness());

            await unitOfWork.Save();

            Assert.False(cache.TryGetValue(Key, out _));
        }

        [SkippableFact]
        public async Task Save_inside_a_transaction_does_not_flush_yet()
        {
            Skip.IfNot(_fixture.Available, "Docker/Postgres not available; test skipped.");

            // THE one that matters. Evicting here - before the commit - is exactly the bug #306
            // fixed: the rows are not visible to anyone else yet, so a concurrent reader would
            // miss, load the PRE-write state and re-cache it, with nothing invalidating again
            // afterwards. The stale schedule then served for the rest of the TTL.
            var (cache, pending, context, unitOfWork) = Build();
            await using var db = context;

            cache.Set(Key, "stale");
            bool cachedWhileOpen = false;

            await unitOfWork.ExecuteInTransactionAsync(async () =>
            {
                pending.Add(Key);
                context.Businesses.Add(NewBusiness());
                await unitOfWork.Save();

                // Still inside the transaction: the write is not durable, so the entry must stay.
                cachedWhileOpen = cache.TryGetValue(Key, out _);
            });

            Assert.True(cachedWhileOpen, "The eviction ran before the commit, which is the #306 bug.");
        }

        [SkippableFact]
        public async Task The_commit_flushes_what_the_inner_saves_queued()
        {
            Skip.IfNot(_fixture.Available, "Docker/Postgres not available; test skipped.");

            var (cache, pending, context, unitOfWork) = Build();
            await using var db = context;

            cache.Set(Key, "stale");

            await unitOfWork.ExecuteInTransactionAsync(async () =>
            {
                pending.Add(Key);
                context.Businesses.Add(NewBusiness());
                await unitOfWork.Save();
            });

            // Held back during the transaction, but it must not be forgotten: waiting forever
            // would be the mirror-image bug, a stale entry served for the whole TTL.
            Assert.False(cache.TryGetValue(Key, out _));
        }

        // ----- Helpers -----

        private (IMemoryCache cache, PendingCacheInvalidations pending, AgendiaDbContext context, UnitOfWork unitOfWork) Build()
        {
            var cache = new MemoryCache(new MemoryCacheOptions());
            var pending = new PendingCacheInvalidations(cache);
            var context = _fixture.CreateContext();
            return (cache, pending, context, new UnitOfWork(context, pending));
        }

        /// <summary>A row to write, so the save and the transaction have real work to commit.</summary>
        private static BusinessEntity NewBusiness() => new()
        {
            IsActive = true,
            OwnerUserId = $"harmony-uow-{Guid.NewGuid():N}",
        };
    }
}
