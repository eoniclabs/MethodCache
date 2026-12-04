using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace MethodCache.Analyzers.Tests.Analyzers
{
    public class LongDurationAnalyzerTests
    {
        private const string Header = @"using System;
using System.Threading.Tasks;
using MethodCache;

public interface IReports { [Cache] Task<int> CountAsync(int id); }

public static class Setup
{
    public static async Task Run(MethodCacheBuilder mc, ICacheManager cache)
    {
";

        private const string Footer = @"
    }
}";

        [Theory]
        [InlineData("await cache.GetOrCreateAsync(\"key\", _ => new ValueTask<int>(1), o => o.WithDuration(TimeSpan.FromDays(8)));", "Duration 8 days", "the call throws when it runs")]
        [InlineData("await cache.SetAsync(\"key\", 1, o => o.WithSlidingExpiration(TimeSpan.FromDays(90)));", "SlidingExpiration 90 days", "the call throws when it runs")]
        [InlineData("mc.Method((IReports r) => r.CountAsync(0)).Configure(o => o.WithDuration(new TimeSpan(8, 0, 0, 0)));", "Duration 8 days", "the call throws when it runs")]
        [InlineData("mc.Defaults(o => o.WithDuration(TimeSpan.FromHours(200)));", "Duration 8.08:00:00", "")]
        [InlineData("var options = new CacheEntryOptions.Builder().WithDuration(TimeSpan.FromDays(7.5)).Build();", "Duration 7.12:00:00", "")]
        public async Task ConstantLongerThanSevenDays_IsReported(string call, string setting, string consequence)
        {
            var diagnostic = Assert.Single(await AnalyzeAsync(Header + call + Footer));

            Assert.Equal("MC0044", diagnostic.Id);
            Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
            Assert.Contains(setting + " is longer than MaxExpiration (7 days)", diagnostic.GetMessage());
            Assert.Contains(consequence, diagnostic.GetMessage());
        }

        [Theory]
        [InlineData("await cache.GetOrCreateAsync(\"key\", _ => new ValueTask<int>(1), o => o.WithDuration(TimeSpan.FromDays(7)));")]
        [InlineData("await cache.GetOrCreateAsync(\"key\", _ => new ValueTask<int>(1), o => o.WithDuration(TimeSpan.FromHours(3)).WithSlidingExpiration(TimeSpan.FromMinutes(30)));")]
        [InlineData("var days = DateTime.Now.Day; await cache.GetOrCreateAsync(\"key\", _ => new ValueTask<int>(1), o => o.WithDuration(TimeSpan.FromDays(days)));")]
        [InlineData("await cache.GetOrCreateAsync(\"key\", _ => new ValueTask<int>(1), o => o.DurationFor<int>(_ => TimeSpan.FromDays(30)));")]
        public async Task WithinSevenDaysOrNotConstant_IsNotReported(string call)
        {
            Assert.Empty(await AnalyzeAsync(Header + call + Footer));
        }

        [Fact]
        public async Task AttributeLongerThanSevenDays_IsReported()
        {
            const string source = @"using System.Threading.Tasks;
using MethodCache;
[assembly: CacheInterface(typeof(IOther), SlidingExpiration = ""10d"")]
public interface IOther { Task<int> GetAsync(int id); }
public interface IReports { [Cache(Duration = ""30d"")] Task<int> CountAsync(int id); [Cache(Duration = ""7d"", SlidingExpiration = ""off"")] Task<int> OtherAsync(int id); }";

            var diagnostics = (await AnalyzeAsync(source)).OrderBy(d => d.GetMessage()).ToArray();

            Assert.Equal(2, diagnostics.Length);
            Assert.Contains("Duration 30 days is longer than MaxExpiration (7 days)", diagnostics[0].GetMessage());
            Assert.Contains("the host fails to start", diagnostics[0].GetMessage());
            Assert.Contains("SlidingExpiration 10 days", diagnostics[1].GetMessage());
        }

        [Fact]
        public async Task AMaxExpirationTheProjectSets_IsTheLimit()
        {
            var source = Header + @"mc.Memory(o => o.MaxExpiration = TimeSpan.FromDays(30));
        await cache.GetOrCreateAsync(""a"", _ => new ValueTask<int>(1), o => o.WithDuration(TimeSpan.FromDays(20)));
        await cache.GetOrCreateAsync(""b"", _ => new ValueTask<int>(1), o => o.WithDuration(TimeSpan.FromDays(31)));" + Footer;

            var diagnostic = Assert.Single(await AnalyzeAsync(source));

            Assert.Contains("Duration 31 days is longer than MaxExpiration (30 days)", diagnostic.GetMessage());
        }

        [Fact]
        public async Task AMaxExpirationThatIsNotConstant_TurnsTheCheckOff()
        {
            var source = Header + @"var days = DateTime.Now.Day;
        mc.Memory(o => o.MaxExpiration = TimeSpan.FromDays(days));
        await cache.GetOrCreateAsync(""a"", _ => new ValueTask<int>(1), o => o.WithDuration(TimeSpan.FromDays(31)));" + Footer;

            Assert.Empty(await AnalyzeAsync(source));
        }

        [Fact]
        public async Task TheEditorConfigOption_IsTheLimit()
        {
            var source = Header + @"await cache.GetOrCreateAsync(""a"", _ => new ValueTask<int>(1), o => o.WithDuration(TimeSpan.FromDays(20)));
        await cache.GetOrCreateAsync(""b"", _ => new ValueTask<int>(1), o => o.WithSlidingExpiration(TimeSpan.FromDays(90)));" + Footer;

            var diagnostic = Assert.Single(await AnalyzeAsync(source, new Dictionary<string, string> { ["methodcache.max_expiration"] = "60d" }));

            Assert.Contains("SlidingExpiration 90 days is longer than MaxExpiration (60 days)", diagnostic.GetMessage());
        }

        private sealed class EditorConfig(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
        {
            private readonly Options _options = new(values);
            public override AnalyzerConfigOptions GlobalOptions => _options;
            public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _options;
            public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _options;

            private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
            {
                public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
            }
        }

        private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, Dictionary<string, string>? editorConfig = null)
        {
            var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
            var references = trusted
                .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll")
                .Select(p => MetadataReference.CreateFromFile(p))
                .Append(MetadataReference.CreateFromFile(typeof(CacheAttribute).Assembly.Location))
                .Append(MetadataReference.CreateFromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection).Assembly.Location));
            var compilation = CSharpCompilation.Create("TestAssembly", [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
            var options = new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty, new EditorConfig(editorConfig ?? new Dictionary<string, string>()));
            return await compilation
                .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new LongDurationAnalyzer()), options)
                .GetAnalyzerDiagnosticsAsync();
        }
    }
}
