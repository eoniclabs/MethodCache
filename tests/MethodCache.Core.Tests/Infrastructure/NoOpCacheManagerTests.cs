using MethodCache.Extensibility;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MethodCache.Core.Tests.Infrastructure;

public class NoOpCacheManagerTests
{
    [Fact]
    public async Task EveryCall_RunsTheFactory_AndEveryLookupMisses()
    {
        ICacheManager manager = new NoOpCacheManager();
        var calls = 0;
        await manager.GetOrCreateAsync("key", _ => ValueTask.FromResult(++calls));
        await manager.GetOrCreateAsync("key", _ => ValueTask.FromResult(++calls));
        Assert.Equal(2, calls);
        Assert.False((await manager.TryGetAsync<int>("key")).Found);
    }

    // As the cache does, so a test with NoOpCacheManager finds the mistake before production
    [Fact]
    public async Task CacheWhenOrDurationForAnotherResultType_Throws_BeforeTheFactoryRuns()
    {
        ICacheManager manager = new NoOpCacheManager();
        var calls = 0;

        var cacheWhen = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await manager.GetOrCreateAsync("key", _ => ValueTask.FromResult(++calls), o => o.CacheWhen<long?>(value => value > 0)));
        var durationFor = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await manager.GetOrCreateAsync("key", _ => ValueTask.FromResult(++calls), o => o.DurationFor<string>(_ => TimeSpan.FromMinutes(1))));

        Assert.Contains("CacheWhen<long?> can't check the int result of key", cacheWhen.Message, StringComparison.Ordinal);
        Assert.Contains("DurationFor<string> can't check the int result", durationFor.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    // The built-in cache rejects these in the call, so a test that turns caching off finds them before production
    [Fact]
    public async Task DurationOrSlidingWindow_LongerThanMaxExpiration_Throws_BeforeTheFactoryRuns()
    {
        ICacheManager manager = new NoOpCacheManager();
        var calls = 0;

        var duration = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await manager.GetOrCreateAsync("key", _ => ValueTask.FromResult(++calls), o => o.WithDuration(TimeSpan.FromDays(8))));
        var sliding = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await manager.GetOrCreateAsync("key", _ => ValueTask.FromResult(++calls), o => o.WithSlidingExpiration(TimeSpan.FromDays(90))));
        var set = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await manager.SetAsync("key", 1, o => o.WithDuration(TimeSpan.FromDays(8))));
        var many = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await manager.GetOrCreateManyAsync(["a"], (keys, _) =>
                ValueTask.FromResult<IReadOnlyDictionary<string, int>>(keys.ToDictionary(k => k, _ => ++calls)),
                o => o.WithDuration(TimeSpan.FromDays(8))));

        Assert.Contains("The Duration 8.00:00:00 is longer than MethodCacheMemoryOptions.MaxExpiration (7.00:00:00)", duration.Message, StringComparison.Ordinal);
        Assert.Contains("The SlidingExpiration 90.00:00:00 is longer than MethodCacheMemoryOptions.MaxExpiration (7.00:00:00)", sliding.Message, StringComparison.Ordinal);
        Assert.Contains("MaxExpiration (7.00:00:00)", set.Message, StringComparison.Ordinal);
        Assert.Contains("MaxExpiration (7.00:00:00)", many.Message, StringComparison.Ordinal);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RegisteredAfterAddMethodCache_UsesTheMaxExpirationTheAppSets()
    {
        var services = new ServiceCollection();
        services.AddMethodCache(mc => mc.Memory(o => o.MaxExpiration = TimeSpan.FromDays(30)));
        services.AddSingleton<ICacheManager, NoOpCacheManager>();
        await using var provider = services.BuildServiceProvider();
        var manager = provider.GetRequiredService<ICacheManager>();

        Assert.Equal(1, await manager.GetOrCreateAsync("key", _ => ValueTask.FromResult(1), o => o.WithDuration(TimeSpan.FromDays(20))));
        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await manager.GetOrCreateAsync("key", _ => ValueTask.FromResult(1), o => o.WithDuration(TimeSpan.FromDays(31))));
        Assert.Contains("MaxExpiration (30.00:00:00)", error.Message, StringComparison.Ordinal);
    }
}
