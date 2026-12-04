using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Oagents.Generators.Tests;

/// <summary>Compiles test sources, and runs the generator, or the analyzers, on them.</summary>
internal static class Generation
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    // The test's own assemblies, which are the framework's, and the runtime's with the abstractions and Orleans.
    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Order(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path)),
    ]);

    /// <summary>Compiles sources that reference the runtime, and other assemblies.</summary>
    public static CSharpCompilation Compile(string assemblyName, string source, params MetadataReference[] references) =>
        Create(assemblyName, source, References.Value.AddRange(references));

    /// <summary>Compiles sources that reference the abstractions, but not the runtime.</summary>
    public static CSharpCompilation CompileWithoutRuntime(string assemblyName, string source) =>
        Create(assemblyName, source, [.. References.Value.Where(reference => Path.GetFileName(reference.Display) != "Oagents.Runtime.dll")]);

    /// <summary>Compiles an assembly that another references, such as one with payloads.</summary>
    public static MetadataReference Reference(CSharpCompilation compilation)
    {
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    /// <summary>Runs the generator on a compilation, tracking its steps.</summary>
    public static Generated Run(CSharpCompilation compilation)
    {
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new RegistrationsGenerator().AsSourceGenerator()],
            parseOptions: ParseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var reported, TestContext.Current.CancellationToken);
        return new Generated(driver, output, reported);
    }

    /// <summary>Runs the analyzers on a compilation, and gets what they report, in the order of the source.</summary>
    public static async Task<Diagnostic[]> AnalyzeAsync(Compilation compilation)
    {
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var reported = await compilation
            .WithAnalyzers([new NamesAnalyzer(), new AgentsAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
        return
        [
            .. reported
                .OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath, StringComparer.Ordinal)
                .ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
                .ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal),
        ];
    }

    /// <summary>Gets diagnostics' ids, each with the source text where it is.</summary>
    public static (string Id, string At)[] At(IEnumerable<Diagnostic> diagnostics) =>
        [.. diagnostics.Select(diagnostic => (diagnostic.Id, diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan)))];

    public static SyntaxTree Parse(string source, string path) => CSharpSyntaxTree.ParseText(source, ParseOptions, path);

    private static CSharpCompilation Create(string assemblyName, string source, ImmutableArray<MetadataReference> references) =>
        CSharpCompilation.Create(
            assemblyName,
            [Parse(source, $"{assemblyName}/Source.cs")],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
}

/// <summary>
/// What the generator generated for a compilation, the compilation with it, and the diagnostics the compiler reports of it,
/// which its <c>#pragma</c> directives can suppress.
/// </summary>
internal sealed record Generated(GeneratorDriver Driver, Compilation Output, ImmutableArray<Diagnostic> Reported)
{
    public GeneratorRunResult Result => Driver.GetRunResult().Results.Single();

    /// <summary>Gets the generated source, or <see langword="null"/> if the generator generated none.</summary>
    public string? Source => Result.GeneratedSources.Select(source => source.SourceText.ToString()).SingleOrDefault();

    /// <summary>Gets the generator's diagnostics, each with its id and the source text where it is.</summary>
    public (string Id, string At)[] Diagnostics => Generation.At(Result.Diagnostics);

    /// <summary>Gets the errors of the compilation with the generated source.</summary>
    public Diagnostic[] Errors => [.. Output.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];
}

/// <summary>Compares generated sources with the snapshots that the repository keeps of them.</summary>
internal static class Snapshot
{
    // The test project's Snapshots folder, above the test's output: CI builds map source paths to /_/, so the test's own
    // [CallerFilePath] can't locate it there.
    private static readonly Lazy<string> Folder = new(() =>
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Oagents.Generators.Tests.csproj")))
            {
                return Path.Combine(directory.FullName, "Snapshots");
            }
        }

        throw new InvalidOperationException($"No directory above {AppContext.BaseDirectory} has the test project.");
    });

    /// <summary>Asserts that a generated source matches the test's snapshot, or with OAGENTS_UPDATE_SNAPSHOTS=1 writes it.</summary>
    public static void Match(string? generated, [CallerMemberName] string test = "")
    {
        Assert.NotNull(generated);
        var path = Path.Combine(Folder.Value, $"{test}.g.cs");
        generated = generated.ReplaceLineEndings("\n");
        if (Environment.GetEnvironmentVariable("OAGENTS_UPDATE_SNAPSHOTS") == "1")
        {
            File.WriteAllText(path, generated);
            return;
        }

        Assert.True(File.Exists(path), $"{path} doesn't exist: run the test with OAGENTS_UPDATE_SNAPSHOTS=1 to write it, then review it.");
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), generated);
    }
}
