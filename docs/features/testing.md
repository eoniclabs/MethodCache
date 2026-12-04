[← MethodCache documentation](../README.md)

# Testing

The implementation of a cached interface is a plain class: create it directly in unit tests and no caching is
involved.

## Testing with caching

To test the caching itself, such as invalidation tags, build a service provider the way the application does:

<!-- snippet: testing-with-caching -->
```cs
var services = new ServiceCollection();
services.AddSingleton<Database>();
services.AddScoped<IProductService, ProductService>();
services.AddMethodCache();
var provider = services.BuildServiceProvider();

// Resolved through the generated decorator, exactly as in the application
var products = provider.CreateScope().ServiceProvider.GetRequiredService<IProductService>();
```
<!-- endSnippet -->

`ICacheAdministrator` from the same provider lists the entries and their keys, which helps when a test needs to check
what was cached ([Monitoring](monitoring.md)).

## Replacing a cached service with a fake

A `WebApplicationFactory` that swaps a cached service for a fake registers the fake after the application's
`AddMethodCache()`. Call `AddMethodCache()` again after it, so the fake gets a decorator like the service it replaces:

<!-- snippet: testing-replace-cached-service -->
```cs
// In a WebApplicationFactory: ConfigureTestServices runs after the app's AddMethodCache()
builder.ConfigureTestServices(services =>
{
    services.AddScoped<IProductService, FakeProductService>();
    services.AddMethodCache();   // again, so the fake gets a decorator like the service it replaces
});
```
<!-- endSnippet -->

Without the second call, the first cached service the test resolves fails with an error that says to register the
service before `AddMethodCache()` or call it again. The fake's results are cached like the real service's; when a test
changes what the fake returns, also register `NoOpCacheManager` ([Turning method caching off](#turning-method-caching-off)).

## Counting loads and invalidations

The `MethodCache.Testing` package records what the cache does. Add it to the test project at the same version as
`MethodCache`, and call `AddMethodCacheTesting()`: it registers a `CacheRecorder` and a `FakeTimeProvider` as the
container's clock.

<!-- snippet: testing-recorder -->
```cs
var services = new ServiceCollection();
services.AddSingleton<Database>();
services.AddScoped<IProductService, ProductService>();
services.AddMethodCache();
services.AddMethodCacheTesting();   // a fake clock and a recorder
await using var provider = services.BuildServiceProvider();
var recorder = provider.GetRequiredService<CacheRecorder>();
var time = provider.GetRequiredService<FakeTimeProvider>();
var products = provider.CreateScope().ServiceProvider.GetRequiredService<IProductService>();

await products.GetAsync(42);
await products.GetAsync(42);
Assert.Equal(1, recorder.Loads<IProductService>(p => p.GetAsync(42, default)));   // the second call was a hit

await products.UpdateAsync(42, new Product(42, "Green tea", 5m));
Assert.Contains("product:42", recorder.InvalidatedTags);
await products.GetAsync(42);
Assert.Equal(2, recorder.Loads<IProductService>(p => p.GetAsync(42, default)));

time.Advance(TimeSpan.FromMinutes(11));   // past the Duration of 10 minutes
await products.GetAsync(42);
Assert.Equal(3, recorder.Loads<IProductService>(p => p.GetAsync(42, default)));
```
<!-- endSnippet -->

`Loads` counts how many times one call, with these arguments, ran your implementation: its misses, refreshes and
reloads after an invalidation. `InvalidatedTags` and `InvalidatedKeys` list what was invalidated, in order, by
`[CacheInvalidate]` methods, `ICacheManager` calls and `MethodCache.EntityFrameworkCore`. `Clear()` forgets what the
test's setup recorded. The recorder sees the built-in cache manager only: with `NoOpCacheManager` or your own
`ICacheManager`, it records nothing.

## When a test writes to the database directly

A test that changes data without going through a `[CacheInvalidate]` method, such as seeding rows or calling a
repository, leaves the cached results as they were. Clear the cache after the write, or invalidate what it changed:

<!-- snippet: testing-direct-write -->
```cs
await database.SaveAsync(changed);   // the test changes the data behind the cache's back

// Remove everything cached...
await provider.GetRequiredService<ICacheAdministrator>().ClearAsync();

// ...or only what the write changed
var cache = provider.GetRequiredService<ICacheManager>();
var keys = provider.GetRequiredService<IMethodCacheKeys>();
await cache.InvalidateTagAsync(keys.Tag<IProductService>(p => p.GetAsync(changed.Id, default), "product:{id}"));
```
<!-- endSnippet -->

`ClearAsync` also removes the entries from a distributed cache and the other instances, so use a cache of the test's
own (a new service provider, or its own `KeyPrefix`) when tests run in parallel against a shared Redis or database.

## Proving that a result is cached

A test that changes a row and reads it again proves caching only when the change doesn't invalidate. With
`MethodCache.EntityFrameworkCore`, a save through the connected context invalidates, so the second read is fresh
whether or not it is cached. Count the runs of your implementation with `recorder.Loads` instead, as above. To test
the stale value itself, change the row past MethodCache: with SQL, or through a context type that isn't connected to
MethodCache, over the same database. With EF Core's in-memory provider, give both contexts the same
`InMemoryDatabaseRoot`.

## Every cached service resolves

A service registered after `AddMethodCache`, or one with a dependency the container lacks, fails when the application
starts or on its first call. `CachedServices.ProblemsAsync` finds it in a test: it resolves each registered service with
cached methods, in a scope of its own, and checks that it is the generated caching decorator:

<!-- snippet: testing-cached-services -->
```cs
// Every service with cached methods resolves, and to its generated caching decorator
Assert.Empty(await CachedServices.ProblemsAsync(provider));
```
<!-- endSnippet -->

Each problem names the service, its key for a keyed registration, and what is wrong: registered after
`AddMethodCache`, an exception when it is resolved, or an instance that isn't the decorator, so its calls aren't
cached. Build the provider as the application does, with its own registrations, so the test resolves what the
application resolves. A service registered with an open generic type, such as `typeof(IRepository<>)`, is skipped.
When the provider has no service with cached methods, such as the wrong provider, it throws
`InvalidOperationException` instead of returning an empty list, so the test can't pass without checking anything.

When resolving the services needs a database, a key vault or other infrastructure the test doesn't have,
`CachedServices.RegistrationProblems` checks the registrations only and resolves nothing:

<!-- snippet: testing-cached-service-registrations -->
```cs
// Every service with cached methods is registered before AddMethodCache; resolves none of them
Assert.Empty(CachedServices.RegistrationProblems(provider));
```
<!-- endSnippet -->

It finds a service registered after `AddMethodCache`, the most common mistake, but not a dependency the container
lacks. Both methods take the provider the application builds, so whatever its registration code does still runs: a
client that connects to its database while it is registered needs that database in the test too.

Neither method can see a service that is never registered: it has no registration to check. `CachedServices.Registered`
lists the services with cached methods that the provider registers, each once and ordered by full name, so a test
can compare it with the services the application should have:

<!-- snippet: testing-cached-services-registered -->
```cs
// The application registers exactly these services with cached methods, none forgotten
Assert.Equal([typeof(IProductService)], CachedServices.Registered(provider));
```
<!-- endSnippet -->

A list written by hand goes stale when someone adds a cached interface and forgets to register it, which is the
mistake the test is there for. `CachedServices.Declared` lists the interfaces with cached methods in the assemblies you
pass, in the same order, so the test covers a new interface without a change:

<!-- snippet: testing-cached-services-declared -->
```cs
// Every interface with cached methods in the application's project is registered
Assert.Equal(CachedServices.Declared(typeof(IProductService).Assembly), CachedServices.Registered(provider));
```
<!-- endSnippet -->

When the cached interfaces are in several projects, such as the modules of a modular monolith, pass the assembly of each
project the application is built from:

<!-- snippet: testing-cached-services-modules -->
```cs
// The cached interfaces are in the modules the application is built from: pass each module's assembly
Assert.Equal(
    CachedServices.Declared(typeof(TenancyModule).Assembly, typeof(BillingModule).Assembly),
    CachedServices.Registered(provider));
```
<!-- endSnippet -->

`Declared` lists every interface with cached methods in an assembly, also those another application registers. When
the application uses a few interfaces from a shared library that declares others, pass its own assemblies and add the
interfaces it uses from the library:

<!-- snippet: testing-cached-services-shared -->
```cs
// The application's own cached interfaces, and the one it uses from a shared library that declares others
var expected = CachedServices.Declared(typeof(IProductService).Assembly)
    .Append(typeof(ICurrencyRates))
    .OrderBy(type => type.FullName, StringComparer.Ordinal);
Assert.Equal(expected, CachedServices.Registered(provider));
```
<!-- endSnippet -->

What a host already checks: when a host built with `WebApplicationFactory` or `Host.CreateApplicationBuilder` starts,
`AddMethodCache` fails it for a service registered after `AddMethodCache`, so a test that starts the host finds that
mistake without these methods. `ProblemsAsync` adds what starting the host doesn't check: it resolves every cached
service, keyed ones too, so a missing dependency fails the test, and it works on a provider built without a host. A
minimal API endpoint that takes a cached interface as a parameter fails the host first when that interface isn't
registered ("Body was inferred but the method does not allow inferred body parameters"), so a test that starts the host
fails with that error before it reaches `Registered`.

## Settings that conflict

Some settings are allowed on their own but conflict with a setting from another place, and the host logs a warning
when it starts instead of failing: a `RefreshAhead` or sliding window not shorter than the `Duration` it ends up with,
such as `RefreshAhead` on the method and `Duration` in `Defaults`, or a group with settings that no cached method is
in, usually a misspelt name. `CachedServices.Warnings` returns the same warnings, so a test fails on them instead of a
log line nobody reads:

<!-- snippet: testing-cached-services-warnings -->
```cs
// No setting conflicts with another, so the host logs no MethodCache warning when it starts
Assert.Empty(CachedServices.Warnings(provider));
```
<!-- endSnippet -->

Each warning is the message the host logs, with the method id or group filled in. Build the provider with the
application's configuration, `appsettings.json` too, since the conflicts are between layers. It throws
`InvalidOperationException` when the provider has no `AddMethodCache`.

## Every tag has an invalidation

A tag that nothing invalidates keeps its entries until they expire. `TagCoverage.Uninvalidated` lists the tags of the
cached methods, from attributes, startup code and configuration, that nothing invalidates. It counts the
`[CacheInvalidate]` methods of the registered services, the entity mapping of
[`MethodCache.EntityFrameworkCore`](entity-framework-core.md), and the invalidations in the projects the test project
references:

<!-- snippet: testing-tag-coverage -->
```cs
// Every tag of a cached method has a [CacheInvalidate] method, an EF Core mapping or an invalidation in a referenced project
Assert.Empty(TagCoverage.Uninvalidated(provider));
```
<!-- endSnippet -->

When MethodCache builds a project, it writes the tags the project invalidates into its assembly: `[CacheInvalidate]`
tags, and the tags its code passes to `InvalidateTagAsync`, `InvalidateTagsAsync`, `InvalidateAfterCommit`, the entity
mapping or a helper marked `[InvalidatesCache]`, as constants, interpolated strings or `Tag(...)` calls. `TagCoverage`
reads them from the assemblies next to the tests, so a tag the API caches and a worker invalidates is covered when the
test project references the worker. The test project's own invalidations don't count.

A tag marked `InvalidatedElsewhere` ([In another application](invalidation.md#in-another-application)) is covered only
when a referenced project invalidates it. Otherwise it is reported, with `MarkedInvalidatedElsewhere` set, so the mark
can't hide a tag that nothing invalidates any more. Reference the project that invalidates it, or, when it is
invalidated outside the solution, such as by another team's application or a database trigger, name it in
`alsoInvalidatedBy`.

A tag marked `InvalidatedManually` ([Cleared by hand](invalidation.md#cleared-by-hand)) is covered without a check:
an operator clears it, so there is no invalidation to find. Mark it on `[Cache]` rather than listing it in
`alsoInvalidatedBy`, so analyzer MC0028 and the test read the same mark.

Name the tags your code invalidates in ways no project shows, such as a tag built in a variable:
`TagCoverage.Uninvalidated(provider, alsoInvalidatedBy: ["price:{provider}:{model}"])`. A placeholder matches any
value, so `"product:{id}"` covers `"product:{Id}"` and `"product:42"`.

Analyzer [MC0028](../user-guide/DIAGNOSTICS.md#mc0028) checks the same within one project while you build; this
check sees the whole application, including the tags in configuration.

## How each method is cached

`CachedServices.Method` returns how one method is cached: what `GetMethods()` reports for it
([What applies on this instance](configuration.md#what-applies-on-this-instance)), found by a call instead of a
`MethodId` string, so a renamed method or service still finds it. Assert on it, so a change to its duration, its key
or where its values are kept fails a test:

<!-- snippet: testing-method-policy -->
```cs
// How ListAsync is cached, from its attribute, startup code and configuration together
var list = CachedServices.Method<IProjects>(provider, p => p.ListAsync(Guid.Empty));
Assert.Equal(TimeSpan.FromMinutes(5), list.Lifetime.Duration);
Assert.Equal(["tenantId"], list.KeyParameters);
Assert.Empty(list.ReplacedSources);   // no source replaces what another one sets for it
```
<!-- endSnippet -->

The call runs on a stand-in, so the method never runs and the arguments don't matter: pass `""`, `0`, `Guid.Empty` or
`default`. `ReplacedSources` is empty when no source replaces a setting another one sets for the method. When startup
code replaces one on purpose, assert which source applies and which one it replaces, so a test fails when either
changes. Here a `DurationFor` gives each result its own duration in place of the `Duration` of its `[Cache]`:

<!-- snippet: testing-replaced-source-setup -->
```cs
// An archived project changes rarely: its own duration, in place of the 10 minutes of its [Cache]
mc.Method((IProjects p) => p.GetAsync(Any<Guid>.Value, Any<int>.Value, default))
    .DurationFor(project => project.Archived ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(10));
```
<!-- endSnippet -->

The test:

<!-- snippet: testing-replaced-source -->
```cs
// GetAsync's duration comes from startup code, which replaces the Duration of its [Cache] on purpose
var get = CachedServices.Method<IProjects>(provider, p => p.GetAsync(Guid.Empty, 0, default));
Assert.Equal(CacheSettingSource.Code, get.SettingSources["Duration"]);
Assert.Equal([CacheSettingSource.Attribute], get.ReplacedSources["Duration"]);
```
<!-- endSnippet -->

`SettingSources` and `ReplacedSources` name each source with `CacheSettingSource`: `Attribute`, `Code`,
`Configuration` or `RuntimeOverride`. The attribute's `Duration` then caps nothing: a cap belongs in the function.

To see every change to how the application caches in review, write all the policies as JSON and compare them with a
file kept in the repository, with a library such as Verify that compares output with an approved file, or by hand:

<!-- snippet: testing-methods-json -->
```cs
// Every method's policy as JSON: compare it with a file in the repository, so a change shows up in review
var policies = JsonSerializer.Serialize(provider.GetRequiredService<ICacheAdministrator>().GetMethods(),
    new JsonSerializerOptions { WriteIndented = true });
```
<!-- endSnippet -->

`NotShared` counts the values this instance kept in memory while it ran, so write the JSON before the test calls any
cached method.

## A load for another tenant fails

A cached method that takes the tenant as a parameter and checks it against the request's tenant with a
`[ChecksRequestState]` method ([MC0026](../user-guide/DIAGNOSTICS.md#mc0026)) should fail for another tenant's id.
Test it with the request set to one tenant and a call for another:

<!-- snippet: testing-other-tenant -->
```cs
await using var scope = provider.CreateAsyncScope();
scope.ServiceProvider.GetRequiredService<RequestTenant>().Id = tenantA;   // the request is tenant A's
var projects = scope.ServiceProvider.GetRequiredService<IProjects>();

// A load for tenant B fails in the check, so nothing is cached under B's key
await Assert.ThrowsAsync<UnauthorizedAccessException>(() => projects.ListAsync(tenantB));
```
<!-- endSnippet -->

The check runs when the method loads a value, not on a hit, so this test proves that nothing wrong is cached under
another tenant's key. That a caller takes the id from the request is the caller's part; test it where the id is taken,
such as in the endpoint.

Values of one tenant are kept apart from another's only when the tenant is part of the key. Check that for every cached
method with `KeyParameters`, leaving out the few that serve every tenant, found by a call as above:

<!-- snippet: testing-tenant-keys -->
```cs
// The methods that serve every tenant, such as the API key lookup, found by a call
string[] everyTenant = [CachedServices.Method<IApiKeys>(provider, k => k.FindAsync("", default)).MethodId];
foreach (var method in provider.GetRequiredService<ICacheAdministrator>().GetMethods())
{
    if (everyTenant.Contains(method.MethodId)) continue;
    Assert.True(method.KeyParameters is ["tenantId", ..], $"{method.MethodId} doesn't key on the tenant first.");
}
```
<!-- endSnippet -->

A method added later without the tenant fails the test, and so does a parameter renamed from `tenantId`: rename it in
the test too.

## Turning method caching off

Register `NoOpCacheManager` after `AddMethodCache()` and every call reaches your implementation:

<!-- snippet: testing-without-caching -->
```cs
var services = new ServiceCollection();
services.AddSingleton<Database>();
services.AddScoped<IProductService, ProductService>();
services.AddMethodCache();
services.AddSingleton<ICacheManager, NoOpCacheManager>();   // after AddMethodCache: every call reaches ProductService
```
<!-- endSnippet -->

For code that uses [manual caching](manual-caching.md), pass a `NoOpCacheManager` directly, or mock the four
operations on `ICacheManager` (the short forms are extension methods that call them):

<!-- snippet: manual-testing -->
```cs
ICacheManager cache = new NoOpCacheManager();   // never caches: the factory runs on every call
var reader = new OrderReader(cache, repository);
```
<!-- endSnippet -->

`NoOpCacheManager` is in the `MethodCache` namespace. It turns off method caching only; responses of an `HttpClient`
with `AddHttpCaching` are still cached.

It rejects what the built-in cache rejects, so a test without caching fails where production would: a `CacheWhen<T>`
or `DurationFor<T>` for another result type, and a `Duration` or `SlidingExpiration` longer than `MaxExpiration`, on
`[Cache]` and in code at startup and in a manual call when it runs. Registered after `AddMethodCache()`, it takes the
`MaxExpiration` that `mc.Memory(...)` sets; `new NoOpCacheManager()` uses the default, 7 days. Pass the options to
check against a raised limit: `new NoOpCacheManager(Options.Create(new MethodCacheMemoryOptions { MaxExpiration =
TimeSpan.FromDays(30) }))`.

## Time

> [!TIP]
> The cache reads the time from the `TimeProvider` registered in the container, if there is one. Register a fake
> `TimeProvider`, such as the `FakeTimeProvider` that `AddMethodCacheTesting()` registers, to test expiration without
> waiting.
> This includes the background cleanup of the memory cache and, with `MethodCache.HttpCaching`, response freshness,
> eviction and the background revalidation timeout.

