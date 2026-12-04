using MethodCache.Core.Configuration.Surfaces.Fluent;
using MethodCache.Infrastructure;
using MethodCache.Core.Telemetry;

namespace MethodCache.Extensibility;

internal partial class InMemoryCacheManager
{
    /// <inheritdoc />
    public ValueTask<T> GetOrCreateAsync<TState, T>(string key, TState state, Func<TState, CancellationToken, ValueTask<T>> factory,
        CacheEntryOptions? options, CancellationToken cancellationToken)
    {
        ValidateTarget(key, nameof(key));
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= CacheEntryOptions.Default;
        // A generated call's key is complete; an application key is framed with its version
        var cacheKey = options.Runtime != null ? key : MethodCacheKeys.VersionedKey(key, options.Version);
        _telemetry?.ClaimCustomRequest();
        if (options.Enabled != false && options.Runtime == null && options.CacheWhen == null && TryGetFastNode<T>(cacheKey, out var cached, out var cachedNode))
        {
            RecordHitTelemetry(options.ManualName, cachedNode);
            return new(cached!);
        }
        return GetOrCreateUserSlowAsync(key, cacheKey, state, factory, options, cancellationToken);
    }

    private ValueTask<T> GetOrCreateUserSlowAsync<TState, T>(string key, string cacheKey, TState state,
        Func<TState, CancellationToken, ValueTask<T>> factory, CacheEntryOptions options, CancellationToken cancellationToken)
    {
        if (options.Enabled == false) return _telemetry?.Enabled == true
            ? new ValueTask<T>(_telemetry.BypassAsync(options.ManualName, key, () => factory(state, cancellationToken).AsTask())) : factory(state, cancellationToken);
        // A CacheWhen<T> or DurationFor<T> that can never see this result type is a configuration error, reported before the factory runs
        CachePredicateCheck.EnsureMatches(options.CacheWhen, typeof(T), key);
        CachePredicateCheck.EnsureMatches(options.DurationFor, typeof(T), key);
        CachePredicateCheck.EnsureMatches(options.TagsFor, typeof(T), key);
        CachePredicateCheck.EnsureMatches(options.SlidingFor, typeof(T), key);
        EnsureWithinMaxExpiration(options, nameof(options));
        if (options.Runtime is { } runtime)
            return new ValueTask<T>(GetOrCreateFastAsync(cacheKey, runtime.MethodId, () => factory(state, cancellationToken).AsTask(), runtime, cancellationToken));
        return new ValueTask<T>(GetOrCreatePublishedAsync(cacheKey, options.ManualName, () => factory(state, cancellationToken).AsTask(),
            OptionsEntryPolicy(options), cancellationToken));
    }

    /// <summary>
    /// Stores <paramref name="value"/> under an application key in memory and the distributed cache, and removes the copies
    /// other instances hold, so the next read anywhere gets it. A value kept in memory only (<c>Distributed</c> false)
    /// touches only this instance. A load already running for the key doesn't overwrite it. A value the options reject
    /// (<c>CacheWhen</c>, <c>DurationFor</c>, <c>SlidingFor</c>, <c>TagsFor</c> or a null without <c>CacheNullValues</c>)
    /// isn't stored, and the key's old value is removed where the value would have gone.
    /// </summary>
    internal ValueTask SetUserAsync<T>(string key, T value, CacheEntryOptions options, CancellationToken cancellationToken)
    {
        ValidateTarget(key, nameof(key));
        cancellationToken.ThrowIfCancellationRequested();
        if (options.Enabled == false) return default;
        CachePredicateCheck.EnsureMatches(options.CacheWhen, typeof(T), key);
        CachePredicateCheck.EnsureMatches(options.DurationFor, typeof(T), key);
        CachePredicateCheck.EnsureMatches(options.TagsFor, typeof(T), key);
        CachePredicateCheck.EnsureMatches(options.SlidingFor, typeof(T), key);
        EnsureWithinMaxExpiration(options, nameof(options));
        var policy = OptionsEntryPolicy(options);
        var cacheKey = MethodCacheKeys.VersionedKey(key, options.Version);
        var shares = Shares(options.Distributed);
        if (!ShouldStore(value, policy, key, out var lifetime, out var entry))
        {
            // The key's value is now one the cache doesn't keep, so the old one must not be served either
            if (shares) return RemoveEverywhereAsync(cacheKey);
            RemoveLocal(cacheKey);
            return default;
        }

        // A load that started before this write must not overwrite it with an older result
        InvalidateFlight(cacheKey);
        var startedAt = _distributed?.Now ?? 0;
        Store(cacheKey, value, entry, lifetime: lifetime);
        // Memory only: this instance's cache, without any network call; a shared value changes with Distributed true
        // or an invalidation
        if (!shares) return default;
        return new ValueTask(_distributed!.WriteAsync(cacheKey, value, entry.Tags, startedAt, SharedLifetime(lifetime, entry), replaces: true,
            methodName: options.ManualName));
    }

    private async ValueTask RemoveEverywhereAsync(string cacheKey)
    {
        RemoveLocal(cacheKey);
        if (_distributed != null) await _distributed.RemoveAsync([cacheKey]).ConfigureAwait(false);
    }

    /// <summary>
    /// Throws when an application's own call asks to keep an entry, or to slide it, longer than the cache keeps any, before
    /// its factory runs, instead of cutting it short. A generated call's times were checked when its policy was set.
    /// </summary>
    internal void EnsureWithinMaxExpiration(CacheEntryOptions options, string parameterName)
        => EnsureWithinMaxExpiration(options, _options.MaxExpiration, parameterName);

    /// <summary>
    /// The check of <see cref="EnsureWithinMaxExpiration(CacheEntryOptions, string)"/> against <paramref name="maxExpiration"/>,
    /// which <see cref="NoOpCacheManager"/> makes too, so a test without caching finds the times production rejects.
    /// </summary>
    internal static void EnsureWithinMaxExpiration(CacheEntryOptions options, TimeSpan maxExpiration, string parameterName)
    {
        if (options.Runtime == null && options.Duration is { } duration && duration > maxExpiration)
        {
            throw new ArgumentOutOfRangeException(parameterName, duration,
                $"The Duration {duration} is longer than MethodCacheMemoryOptions.MaxExpiration ({maxExpiration}), the longest " +
                "MethodCache keeps an entry, so it would be removed early. Shorten the Duration, or raise MaxExpiration with " +
                "mc.Memory(o => o.MaxExpiration = ...).");
        }

        if (options.Runtime == null && options.SlidingExpiration is { } sliding && sliding > maxExpiration)
        {
            throw new ArgumentOutOfRangeException(parameterName, sliding,
                $"The SlidingExpiration {sliding} is longer than MethodCacheMemoryOptions.MaxExpiration ({maxExpiration}), the " +
                "longest MethodCache keeps an entry, so reads would never extend it. Shorten the window, or raise MaxExpiration " +
                "with mc.Memory(o => o.MaxExpiration = ...).");
        }
    }

    /// <inheritdoc />
    public ValueTask<CacheLookupResult<T>> TryGetAsync<T>(string key, int? version, CancellationToken cancellationToken)
        => TryGetPreparedAsync<T>(MethodCacheKeys.StoredKey(key, version), cancellationToken);

    internal ValueTask<CacheLookupResult<T>> TryGetPreparedAsync<T>(string key, CancellationToken cancellationToken)
    {
        ValidateTarget(key, nameof(key));
        cancellationToken.ThrowIfCancellationRequested();
        if (TryGetFresh<T>(key, _engine.Now, out var value, out var node, out _))
        {
            RecordHitTelemetry(CacheKeyLookup.MethodName, node);
            return new(CacheLookupResult<T>.Hit(value!));
        }
        return ReadDistributedLookupAsync<T>(key, cancellationToken);
    }

    internal CacheLookupResult<T> TryGetFreshForLookup<T>(string key)
        => TryGetFresh<T>(key, _engine.Now, out var value, out _, out _) ? CacheLookupResult<T>.Hit(value!) : CacheLookupResult<T>.Miss;

    private async ValueTask<CacheLookupResult<T>> ReadDistributedLookupAsync<T>(string key, CancellationToken token)
    {
        var outcome = RequestResult.Error;
        try
        {
            var policy = _lookupPolicy?.Invoke(key) ?? CacheRuntimePolicy.Empty(CacheKeyLookup.MethodName);
            var result = await TryGetDistributedAsync<T>(key, CacheKeyLookup.MethodName,
                policy, token).ConfigureAwait(false);
            outcome = result.Found ? RequestResult.Hit : RequestResult.Miss;
            return result.Found ? CacheLookupResult<T>.Hit(result.Value!) : CacheLookupResult<T>.Miss;
        }
        finally { _telemetry?.Request("method", CacheKeyLookup.MethodName, outcome); }
    }

    /// <inheritdoc />
    public ValueTask<InvalidationResult> InvalidateKeysAsync(IEnumerable<string> keys, int? version, CancellationToken cancellationToken)
    {
        if (version < 0) throw new ArgumentOutOfRangeException(nameof(version));
        return InvalidateTargetsAsync(ValidateTargets(keys).Select(key => MethodCacheKeys.StoredKey(key, version)), false, cancellationToken);
    }

    internal ValueTask<InvalidationResult> InvalidatePreparedKeysAsync(IEnumerable<string> keys, CancellationToken token)
        => InvalidateTargetsAsync(keys, false, token);

    /// <inheritdoc />
    public ValueTask<InvalidationResult> InvalidateTagsAsync(IEnumerable<string> tags, CancellationToken cancellationToken)
        => InvalidateTargetsAsync(tags, true, cancellationToken);

    private ValueTask<InvalidationResult> InvalidateTargetsAsync(IEnumerable<string> targets, bool tags, CancellationToken token)
    {
        var validated = ValidateTargets(targets);
        token.ThrowIfCancellationRequested();
        using var activity = _distributed == null ? _telemetry?.BeginInvalidation(tags ? "tag" : "key",
            keys: tags ? null : validated, tags: tags ? validated : null) : null;
        foreach (var target in validated)
        {
            if (tags) RemoveLocalTag(target);
            else RemoveLocal(target);
        }
        _telemetry?.Invalidated(tags, validated);
        _telemetry?.Invalidations(tags ? "tag" : "key", "local", validated.Length);
        // Once local mutation occurs, storage recovery is owned by the cache, not the caller's token.
        if (_distributed == null) return new(new InvalidationResult { Requested = validated.Length, Local = validated.Length });
        var recovery = _distributed.InvalidateTargetsAsync(validated, tags);
        _ = recovery.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new(recovery.WaitAsync(token));
    }

    internal InvalidationQueues GetInvalidationQueues() => _distributed?.GetInvalidationQueues() ?? new(0, 0);

    internal Task<InvalidationResult> InvalidateMethodAsync(string methodId)
    {
        using var activity = _distributed == null ? _telemetry?.BeginInvalidation("method") : null;
        InvalidateMethodLocally(methodId);
        _telemetry?.Invalidations("method", "local", 1);
        return _distributed?.InvalidateMethodAsync(methodId) ?? Task.FromResult(new InvalidationResult { Requested = 1, Local = 1 });
    }

    /// <summary>
    /// Drops the method's entries on this instance only, for a change another instance has already invalidated on
    /// every instance.
    /// </summary>
    internal void InvalidateMethodHere(string methodId)
    {
        InvalidateMethodLocally(methodId);
        _telemetry?.Invalidations("method", "local", 1);
    }

    /// <summary>
    /// The id of the cached method an entry belongs to, as <see cref="CachedMethodInfo.MethodId"/> gives it; null for a
    /// manual entry, which belongs to no method.
    /// </summary>
    internal static string? MethodIdOf(Core.Runtime.Memory.Node node)
        => node.Policy is EntryPolicy { Source.MethodId: var id } && id != CacheKeyLookup.MethodName ? id : null;

    private void InvalidateMethodLocally(string methodId)
    {
        foreach (var flight in _flights.Values.Concat<Flight>(_syncFlights.Values))
            if (flight.MethodId == methodId) flight.Invalidated = true;
        foreach (var node in _engine.Map.Values)
            if (node.Policy is EntryPolicy { Source: { } policy } && policy.MethodId == methodId) _engine.RemoveNode(node);
    }

    internal static string[] ValidateTargets(IEnumerable<string> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var target in targets) { ValidateTarget(target, nameof(targets)); result.Add(target); }
        return result.ToArray();
    }

    private static void ValidateTarget(string target, string name)
    {
        if (string.IsNullOrWhiteSpace(target)) throw new ArgumentException("A cache target cannot be null or whitespace.", name);
    }
}
