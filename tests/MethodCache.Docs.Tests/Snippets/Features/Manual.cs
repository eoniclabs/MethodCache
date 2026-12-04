using MethodCache;
using MethodCache.Extensibility;
using Microsoft.Extensions.Logging;

namespace Docs.Manual
{
    public sealed record Order(int Id, int CustomerId);

    public sealed record User(int Id);

    // begin-snippet: manual-cooldown
    // After a sync, the next sync of the account waits an hour, on every instance
    public sealed class SyncCooldown(ICacheManager cache)
    {
        public async ValueTask<bool> IsActiveAsync(string accountId, CancellationToken ct)
            => (await cache.TryGetAsync<DateTimeOffset>($"sync-cooldown:{accountId}", ct)).Found;

        public ValueTask StartAsync(string accountId, DateTimeOffset now, CancellationToken ct)
            => cache.SetAsync($"sync-cooldown:{accountId}", now,
                o => o.WithDuration(TimeSpan.FromHours(1)).WithDistributed(true), ct);

        public async Task EndAsync(string accountId, CancellationToken ct)
            => await cache.InvalidateKeyAsync($"sync-cooldown:{accountId}", ct);
    }
    // end-snippet

    public interface IOrderRepository
    {
        Task<Order> GetAsync(int id, CancellationToken ct);

        Task<List<Order>> ListAsync(int customerId, string status, CancellationToken ct);

        Task<List<User>> GetUsersAsync(IReadOnlyList<int> ids, CancellationToken ct);

        Task<Order> SaveAsync(Order order, CancellationToken ct);
    }

    // begin-snippet: manual-basic
    public sealed class OrderReader(ICacheManager cache, IOrderRepository orders)
    {
        public ValueTask<Order> GetAsync(int id, CancellationToken ct = default) =>
            cache.GetOrCreateAsync(
                $"order:{id}",
                async token => await orders.GetAsync(id, token),
                o => o.WithDuration(TimeSpan.FromMinutes(30)).AddTags("orders", $"order:{id}"),
                cancellationToken: ct);
    }
    // end-snippet

    public static class Examples
    {
        public static async Task AllOptions(ICacheManager cache, IOrderRepository orders, ILogger logger, int customerId, string status)
        {
            // begin-snippet: manual-options
            var list = await cache.GetOrCreateAsync(
                $"orders:{customerId}:{status}",
                async ct => await orders.ListAsync(customerId, status, ct),
                o => o.WithDuration(TimeSpan.FromMinutes(30))
                      .WithSlidingExpiration(TimeSpan.FromMinutes(10))
                      .WithRefreshAhead(TimeSpan.FromMinutes(5))
                      .AddTags("orders", $"customer:{customerId}")
                      .WithVersion(2)
                      .WithEnabled(customerId > 0));   // skip the cache when false
            // end-snippet
        }

        public static async Task TryGet(ICacheManager cache)
        {
            // begin-snippet: manual-try-get
            var lookup = await cache.TryGetAsync<Order>("order:42");
            if (lookup.Found)
            {
                Console.WriteLine(lookup.Value);
            }
            // end-snippet
        }

        public static async Task Set(ICacheManager cache, IOrderRepository orders, Order order, CancellationToken ct)
        {
            // begin-snippet: manual-set
            var saved = await orders.SaveAsync(order, ct);
            await cache.SetAsync($"order:{saved.Id}", saved,
                o => o.WithDuration(TimeSpan.FromMinutes(30)).AddTags("orders", $"order:{saved.Id}"),
                ct);
            // end-snippet
        }

        public static async Task Many(ICacheManager cache, IOrderRepository repository, int[] userIds)
        {
            // begin-snippet: manual-many
            var users = await cache.GetOrCreateManyAsync<int, User>(
                userIds,
                id => $"user:{id}",
                async (missingIds, ct) =>
                {
                    var loaded = await repository.GetUsersAsync(missingIds, ct);   // one query for all misses
                    return loaded.ToDictionary(u => u.Id);   // an id without a user is left out
                },
                o => o.WithDuration(TimeSpan.FromHours(1)));
            // end-snippet
        }

        public static async Task ManyByKey(ICacheManager cache, IOrderRepository repository, int[] userIds)
        {
            // begin-snippet: manual-many-keys
            var users = await cache.GetOrCreateManyAsync<User>(
                userIds.Select(id => $"user:{id}"),
                async (missingKeys, ct) =>
                {
                    var ids = missingKeys.Select(k => int.Parse(k["user:".Length..])).ToList();
                    var loaded = await repository.GetUsersAsync(ids, ct);
                    return loaded.ToDictionary(u => $"user:{u.Id}");
                },
                o => o.WithDuration(TimeSpan.FromHours(1)));
            // end-snippet
        }

        public static void Testing(IOrderRepository repository)
        {
            // begin-snippet: manual-testing
            ICacheManager cache = new NoOpCacheManager();   // never caches: the factory runs on every call
            var reader = new OrderReader(cache, repository);
            // end-snippet
        }
    }
}
