### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|------
MC0044 | Usage | Warning | Reports a constant Duration or SlidingExpiration longer than MethodCacheMemoryOptions.MaxExpiration on [Cache], [assembly: CacheInterface], WithDuration or WithSlidingExpiration. The limit is 7 days, the largest constant MaxExpiration the project sets, or the .editorconfig option methodcache.max_expiration.
