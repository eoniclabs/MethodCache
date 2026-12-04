namespace MethodCache.Core.Tests.Infrastructure;

/// <summary>
/// An application's own cache manager, which has its own limits: it never caches and, unlike
/// <see cref="NoOpCacheManager"/>, checks no times against <see cref="MethodCacheMemoryOptions.MaxExpiration"/>.
/// </summary>
internal sealed class UncheckedCacheManager : ICacheManager
{
    private readonly NoOpCacheManager _inner = new();

    public ValueTask<T> GetOrCreateAsync<TState, T>(string key, TState state, Func<TState, CancellationToken, ValueTask<T>> factory,
        CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
        => factory(state, cancellationToken);

    public ValueTask<CacheLookupResult<T>> TryGetAsync<T>(string key, int? version, CancellationToken cancellationToken)
        => _inner.TryGetAsync<T>(key, version, cancellationToken);

    public ValueTask<InvalidationResult> InvalidateKeysAsync(IEnumerable<string> keys, int? version, CancellationToken cancellationToken)
        => _inner.InvalidateKeysAsync(keys, version, cancellationToken);

    public ValueTask<InvalidationResult> InvalidateTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken = default)
        => _inner.InvalidateTagsAsync(tags, cancellationToken);
}
