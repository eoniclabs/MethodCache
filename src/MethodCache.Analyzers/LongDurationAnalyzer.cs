using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace MethodCache.Analyzers
{
    /// <summary>
    /// Reports MC0044: a constant <c>Duration</c> or <c>SlidingExpiration</c> longer than
    /// <c>MethodCacheMemoryOptions.MaxExpiration</c>, which MethodCache rejects only when the call runs or the host
    /// starts. The limit is 7 days, the largest constant <c>MaxExpiration</c> the project sets, or the .editorconfig
    /// option <c>methodcache.max_expiration</c>.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class LongDurationAnalyzer : DiagnosticAnalyzer
    {
        /// <summary>The .editorconfig option that gives the <c>MaxExpiration</c> another project sets, such as <c>30d</c>.</summary>
        internal const string Option = "methodcache.max_expiration";

        private static readonly TimeSpan DefaultMaxExpiration = TimeSpan.FromDays(7);

        private static string HelpLink(string id) => "https://github.com/eoniclabs/MethodCache/blob/main/docs/user-guide/DIAGNOSTICS.md#" + id.ToLowerInvariant();

        internal static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
            "MC0044",
            "Duration or SlidingExpiration is longer than MaxExpiration",
            "{0} {1} is longer than MaxExpiration ({2}), the longest MethodCache keeps an entry, so {3}. Shorten it, or raise MaxExpiration with mc.Memory(o => o.MaxExpiration = ...); when another project raises it, set " + Option + " in .editorconfig.",
            "Usage",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: "No entry lives longer than MethodCacheMemoryOptions.MaxExpiration, 7 days unless mc.Memory raises it. A longer Duration or SlidingExpiration on [Cache] fails at startup, and in WithDuration or WithSlidingExpiration it fails when the call runs, which a test that turns caching off with a cache manager of its own never reaches. The limit is 7 days, the largest MaxExpiration the project sets to a constant, or the .editorconfig option methodcache.max_expiration (such as 30d) when another project sets it. A MaxExpiration set to a value that isn't a constant turns the check off.",
            helpLinkUri: HelpLink("MC0044"),
            customTags: WellKnownDiagnosticTags.CompilationEnd);

        /// <inheritdoc />
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

        /// <inheritdoc />
        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(start =>
            {
                var builder = start.Compilation.GetTypeByMetadataName("MethodCache.CacheEntryOptions+Builder");
                var memoryOptions = start.Compilation.GetTypeByMetadataName("MethodCache.MethodCacheMemoryOptions");
                var timeSpan = start.Compilation.GetTypeByMetadataName("System.TimeSpan");
                if (builder == null || memoryOptions == null || timeSpan == null) return;

                var state = new State();
                start.RegisterOperationAction(operation => AnalyzeCall(operation, builder, timeSpan, state), OperationKind.Invocation);
                start.RegisterOperationAction(operation => AnalyzeAssignment(operation, memoryOptions, timeSpan, state), OperationKind.SimpleAssignment);
                start.RegisterSymbolAction(symbol => AnalyzeMethod(symbol, state), SymbolKind.Method);
                start.RegisterCompilationEndAction(end => Report(end, state));
            });
        }

        private sealed class State
        {
            public readonly ConcurrentBag<(string Setting, TimeSpan Value, Location Location, bool Attribute)> Candidates = new();
            public readonly ConcurrentBag<TimeSpan> Assigned = new();
            public volatile bool Unknown;
        }

        private static void AnalyzeCall(OperationAnalysisContext context, INamedTypeSymbol builder, INamedTypeSymbol timeSpan, State state)
        {
            var invocation = (IInvocationOperation)context.Operation;
            var method = invocation.TargetMethod;
            if (method.Name is not ("WithDuration" or "WithSlidingExpiration") || invocation.Arguments.Length != 1
                || !SymbolEqualityComparer.Default.Equals(method.ContainingType, builder)) return;
            if (Constant(invocation.Arguments[0].Value, timeSpan) is not { } value || value <= DefaultMaxExpiration) return;
            var setting = method.Name == "WithDuration" ? "Duration" : "SlidingExpiration";
            state.Candidates.Add((setting, value, invocation.Arguments[0].Syntax.GetLocation(), false));
        }

        private static void AnalyzeAssignment(OperationAnalysisContext context, INamedTypeSymbol memoryOptions, INamedTypeSymbol timeSpan, State state)
        {
            var assignment = (ISimpleAssignmentOperation)context.Operation;
            if (assignment.Target is not IPropertyReferenceOperation { Property.Name: "MaxExpiration" } property
                || !SymbolEqualityComparer.Default.Equals(property.Property.ContainingType, memoryOptions)) return;
            if (Constant(assignment.Value, timeSpan) is { } value) state.Assigned.Add(value);
            else state.Unknown = true;
        }

        private static void AnalyzeMethod(SymbolAnalysisContext context, State state)
        {
            var method = (IMethodSymbol)context.Symbol;
            if (method.ContainingType?.TypeKind != TypeKind.Interface) return;
            foreach (var attribute in method.GetAttributes())
            {
                if (attribute.AttributeClass is not { Name: "CacheAttribute", ContainingNamespace: { Name: "MethodCache", ContainingNamespace.IsGlobalNamespace: true } }) continue;
                AddAttribute(attribute, state, context.CancellationToken);
            }
        }

        private static void AddAttribute(AttributeData attribute, State state, System.Threading.CancellationToken token)
        {
            if (attribute.ApplicationSyntaxReference is not { } reference) return;
            foreach (var argument in attribute.NamedArguments)
            {
                if (argument.Key is not ("Duration" or "SlidingExpiration")) continue;
                if (!MethodCache.Internal.DurationParser.TryParse(argument.Value.Value as string, argument.Key == "SlidingExpiration", out var value)
                    || value <= DefaultMaxExpiration) continue;
                state.Candidates.Add((argument.Key, value, reference.GetSyntax(token).GetLocation(), true));
            }
        }

        private static void Report(CompilationAnalysisContext context, State state)
        {
            foreach (var attribute in context.Compilation.Assembly.GetAttributes())
            {
                if (attribute.AttributeClass is { Name: "CacheInterfaceAttribute", ContainingNamespace: { Name: "MethodCache", ContainingNamespace.IsGlobalNamespace: true } })
                    AddAttribute(attribute, state, context.CancellationToken);
            }

            if (state.Candidates.IsEmpty) return;
            TimeSpan? projectLimit = null;
            if (!state.Unknown)
            {
                projectLimit = DefaultMaxExpiration;
                foreach (var assigned in state.Assigned) projectLimit = assigned > projectLimit ? assigned : projectLimit;
            }

            foreach (var (setting, value, location, isAttribute) in state.Candidates)
            {
                var limit = projectLimit;
                if (location.SourceTree is { } tree
                    && context.Options.AnalyzerConfigOptionsProvider.GetOptions(tree).TryGetValue(Option, out var configured)
                    && MethodCache.Internal.DurationParser.TryParse(configured, false, out var fromConfig))
                {
                    limit = fromConfig;
                }

                if (limit is not { } max || value <= max) continue;
                context.ReportDiagnostic(Diagnostic.Create(Rule, location, setting, Format(value), Format(max),
                    isAttribute ? "the host fails to start" : "the call throws when it runs"));
            }
        }

        private static string Format(TimeSpan value)
            => value.Ticks % TimeSpan.TicksPerDay == 0
                ? (value.Ticks / TimeSpan.TicksPerDay).ToString(CultureInfo.InvariantCulture) + (value.Ticks == TimeSpan.TicksPerDay ? " day" : " days")
                : value.ToString("c", CultureInfo.InvariantCulture);

        /// <summary>
        /// The value of a <c>TimeSpan</c> written with constants: <c>TimeSpan.FromDays(8)</c> and the other <c>From</c>
        /// methods, or <c>new TimeSpan(8, 0, 0, 0)</c>. Null for anything else, such as a variable.
        /// </summary>
        internal static TimeSpan? Constant(IOperation operation, INamedTypeSymbol timeSpan)
        {
            while (operation is IConversionOperation { IsImplicit: true } conversion) operation = conversion.Operand;
            ImmutableArray<IArgumentOperation> arguments;
            string? unit = null;
            switch (operation)
            {
                case IInvocationOperation { TargetMethod: { IsStatic: true } method } invocation
                    when SymbolEqualityComparer.Default.Equals(method.ContainingType, timeSpan) && method.Name.StartsWith("From", StringComparison.Ordinal):
                    arguments = invocation.Arguments;
                    unit = method.Name.Substring(4).ToLowerInvariant();
                    break;
                case IObjectCreationOperation creation when SymbolEqualityComparer.Default.Equals(creation.Type, timeSpan):
                    arguments = creation.Arguments;
                    break;
                default:
                    return null;
            }

            double ticks = 0;
            foreach (var argument in arguments)
            {
                if (!argument.Value.ConstantValue.HasValue || argument.Value.ConstantValue.Value is not { } constant) return null;
                double number;
                try { number = Convert.ToDouble(constant, CultureInfo.InvariantCulture); }
                catch (Exception e) when (e is InvalidCastException or FormatException or OverflowException) { return null; }
                var name = argument.Parameter?.Name;
                // FromDays(double value) and the other one-value From methods name the unit in the method
                if (name == "value" && unit != null) name = unit;
                var perUnit = name switch
                {
                    "days" => TimeSpan.TicksPerDay,
                    "hours" => TimeSpan.TicksPerHour,
                    "minutes" => TimeSpan.TicksPerMinute,
                    "seconds" => TimeSpan.TicksPerSecond,
                    "milliseconds" => TimeSpan.TicksPerMillisecond,
                    "microseconds" => TimeSpan.TicksPerMillisecond / 1000,
                    "ticks" => 1L,
                    _ => 0L,
                };
                if (perUnit == 0) return null;
                ticks += number * perUnit;
            }

            return ticks is > long.MaxValue or < long.MinValue ? null : TimeSpan.FromTicks((long)ticks);
        }
    }
}
