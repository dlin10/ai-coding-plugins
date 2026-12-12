using Common.Roslyn;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Core.Tests.Fixtures;
using ConcurrencyHunter.Frontend;
using ConcurrencyHunter.Heap;
using ConcurrencyHunter.Ir;
using ConcurrencyHunter.Providers;
using ConcurrencyHunter.Providers.LibraryModels;
using Microsoft.CodeAnalysis;
using Xunit;
using Xunit.Abstractions;

namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>On every body the analysis reaches in the demo and in eShop, the type the frontend puts beside a type string of the IR
/// (ADR 0046) writes that string: the display name of a value and of a created object, the key of the object a value refers to, of
/// the struct it holds, of the created object and of the type that declares a called member. So no fingerprint moves when a
/// decision starts asking the type instead of the string.</summary>
public sealed class TypeRefCorpusTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Every_type_of_the_demos_IR_writes_the_strings_beside_it()
    {
        await DemoWorkspace.EnsureRestoredAsync();
        await AssertSolution(RepositoryFiles.FindRepositoryFile("plugins", "concurrency-hunter", "demo", "Demo.slnx"));
    }

    [RequiresEShopFact]
    public async Task Every_type_of_the_eShop_IR_writes_the_strings_beside_it()
    {
        await AssertSolution(Path.Combine(Environment.GetEnvironmentVariable(RequiresEShopFactAttribute.VARIABLE)!, "src",
                                          "eShopOnContainers-ServicesAndWebApps.sln"));
    }

    private async Task AssertSolution(string path)
    {
        using var loaded = await new MsBuildSolutionLoader().LoadAsync(path);
        Assert.True(loaded.Coverage.LoadComplete, string.Join(", ", loaded.Coverage.MissingProjects));
        var rootDirectory = Path.GetDirectoryName(path)!;
        var repository = RepositoryRoot.Find(rootDirectory);
        var projectModels = ProjectModelFiles.Read(repository);
        var modelLock = ModelLock.Read(repository, projectModels);
        var cache = new Dictionary<LoweringKey, IrLoweredMethod?>();
        var scopes = ProcessScopes.Discover(loaded.Solution, rootDirectory).Scopes;
        Assert.NotEmpty(scopes);
        var tally = new Tally();
        foreach (var scoped in scopes)
        {
            var compiled = new List<(Compilation Compilation, string? ProjectFilePath)>();
            foreach (var project in scoped.Projects)
                compiled.Add(((await project.GetCompilationAsync())!, project.FilePath));
            var compilations = compiled.Select(item => item.Compilation).ToArray();
            var (models, _) = ProjectModelResolver.Resolve(projectModels, compilations, modelLock);
            var run = ScopePipeline.Run(scoped.Scope.Id, compilations, compiled, rootDirectory, ProviderRegistry.BuiltIn, models,
                                        AnalysisLimits.Default, cache, null, CancellationToken.None);
            foreach (var body in run.Reachable.Bodies.Values)
                Check(body, tally);
        }

        output.WriteLine($"{tally.Bodies} bodies: {tally.Values} values ({tally.ObjectKeys} object keys, {tally.StructKeys} struct keys, " +
                         $"{tally.Untyped} untyped), {tally.Allocations} allocations, {tally.Calls} calls with a containing type, " +
                         $"{tally.NestedCalls} calls of nested bodies; {tally.Differences.Count} differences");
        Assert.True(tally.Differences.Count == 0, string.Join(Environment.NewLine, tally.Differences.Take(50)));
        Assert.NotEqual(0, tally.Values);
    }

    private static void Check(IrBody body, Tally tally)
    {
        tally.Bodies++;
        foreach (var value in body.Values)
        {
            tally.Values++;
            if (value.TypeRef is not { } type)
            {
                tally.Untyped++;
                Differ(tally, value.Type == "?", body, $"value {value.Id}", "an untyped value", value.Type);
                continue;
            }

            Differ(tally, type.Display == value.Type, body, $"value {value.Id} display", value.Type, type.Display);
            if (value.ObjectTypeKey is { } objectKey)
            {
                tally.ObjectKeys++;
                Differ(tally, type.Key == objectKey, body, $"value {value.Id} object key", objectKey, type.Key);
            }

            if (value.StructTypeKey is { } structKey)
            {
                tally.StructKeys++;
                var held = type.IsNullable ? type.Arguments[0] : type;
                Differ(tally, held.Key == structKey, body, $"value {value.Id} struct key", structKey, held.Key);
            }
        }

        foreach (var operation in body.Blocks.SelectMany(block => block.Operations))
        {
            switch (operation)
            {
                case IrAllocateOperation allocation:
                    tally.Allocations++;
                    Differ(tally, allocation.AllocatedTypeRef is { } created ? created.Display == allocation.AllocatedType : allocation.AllocatedType == "?",
                           body, $"allocation {allocation.Id} display", allocation.AllocatedType, allocation.AllocatedTypeRef?.Display);
                    Differ(tally, allocation.AllocatedTypeRef?.Key == allocation.AllocatedTypeKey, body, $"allocation {allocation.Id} key",
                           allocation.AllocatedTypeKey, allocation.AllocatedTypeRef?.Key);
                    break;
                case IrCallOperation call:
                    if (call.TargetContainingTypeKey is null)
                        tally.NestedCalls++;
                    else
                        tally.Calls++;
                    Differ(tally, call.TargetContainingTypeRef?.Key == call.TargetContainingTypeKey, body, $"call {call.Id} key",
                           call.TargetContainingTypeKey, call.TargetContainingTypeRef?.Key);
                    break;
            }
        }
    }

    private static void Differ(Tally tally, bool same, IrBody body, string what, string? expected, string? actual)
    {
        if (!same)
            tally.Differences.Add($"{body.BodyId} | {what}: expected '{expected ?? "null"}', written '{actual ?? "null"}'");
    }

    private sealed class Tally
    {
        public int Bodies { get; set; }
        public int Values { get; set; }
        public int ObjectKeys { get; set; }
        public int StructKeys { get; set; }
        public int Untyped { get; set; }
        public int Allocations { get; set; }
        public int Calls { get; set; }
        public int NestedCalls { get; set; }
        public List<string> Differences { get; } = [];
    }
}
