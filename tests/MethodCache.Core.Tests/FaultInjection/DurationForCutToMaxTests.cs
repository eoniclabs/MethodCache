using System.Collections.Concurrent;
using MethodCache.Core.PolicyPipeline.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace MethodCache.Core.Tests.FaultInjection;

/// <summary>
/// A time from <c>DurationFor</c> longer than <c>MaxExpiration</c> is kept for <c>MaxExpiration</c>, and the first such
/// value of each method or manual call name logs a warning that says so, instead of failing a call that worked.
/// </summary>
public class DurationForCutToMaxTests
{
    public interface ITokens
    {
        [Cache] Task<string> GetAsync(int id);
    }

    public sealed class Tokens : ITokens
    {
        public int Calls { get; private set; }
        public Task<string> GetAsync(int id) => Task.FromResult($"token{id}:{++Calls}");
    }

    [Fact]
    public async Task ACachedMethod_KeepsTheValueForMaxExpiration_AndWarnsOnce()
    {
        var logs = new Logs();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var tokens = new Tokens();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<ITokens>(tokens);
        services.AddMethodCache(mc => mc.Method((ITokens t) => t.GetAsync(Any<int>.Value)).DurationFor(_ => TimeSpan.FromDays(8)));
        await using var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<ITokens>();

        await service.GetAsync(1);
        await service.GetAsync(2);
        time.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        await service.GetAsync(1);
        Assert.Equal(2, tokens.Calls);

        time.Advance(TimeSpan.FromMinutes(2));
        await service.GetAsync(1);
        Assert.Equal(3, tokens.Calls);

        var warning = Assert.Single(logs.Warnings);
        Assert.StartsWith(MethodIds.For(typeof(ITokens), nameof(ITokens.GetAsync)) + " gets 8.00:00:00 from DurationFor", warning, StringComparison.Ordinal);
        Assert.Contains("so values are kept for 7.00:00:00 in memory and in the distributed cache", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualCalls_WarnOncePerName_AndNotWithinMaxExpiration()
    {
        var logs = new Logs();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddMethodCache();
        await using var provider = services.BuildServiceProvider();
        var cache = provider.GetRequiredService<ICacheManager>();

        foreach (var key in new[] { "a", "b" })
        {
            await cache.GetOrCreateAsync("geo:" + key, _ => ValueTask.FromResult(1),
                o => o.WithName("geocoding").DurationFor<int>(_ => TimeSpan.FromDays(30)));
            await cache.GetOrCreateAsync("short:" + key, _ => ValueTask.FromResult(1),
                o => o.WithName("short").DurationFor<int>(_ => TimeSpan.FromDays(7)));
        }

        var warning = Assert.Single(logs.Warnings);
        Assert.StartsWith("The manual call named 'geocoding' gets 30.00:00:00 from DurationFor", warning, StringComparison.Ordinal);
    }

    private sealed class Logs : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Text)> _messages = new();
        internal IReadOnlyList<string> Warnings => _messages.Where(static m => m.Level == LogLevel.Warning).Select(static m => m.Text).ToArray();
        public ILogger CreateLogger(string categoryName) => new Sink(_messages, categoryName);
        public void Dispose() { }

        private sealed class Sink(ConcurrentQueue<(LogLevel, string)> messages, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
            {
                if (category.StartsWith("MethodCache", StringComparison.Ordinal)) messages.Enqueue((level, formatter(state, error)));
            }
        }
    }
}
