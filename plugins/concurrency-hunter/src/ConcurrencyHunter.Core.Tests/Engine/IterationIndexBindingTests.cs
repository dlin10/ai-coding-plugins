using ConcurrencyHunter.Accesses;
using ConcurrencyHunter.Analysis;
using ConcurrencyHunter.Execution;
using Xunit;
using static ConcurrencyHunter.Core.Tests.Engine.EngineFixture;

namespace ConcurrencyHunter.Core.Tests.Engine;

/// <summary>
/// Pins issue 563. A callee's cell selector can bind to the loop's iteration value while its access lacks the
/// TD-068 shortcut's iteration mark and pairs with itself. A write in an async tail runs in another execution.
/// </summary>
public sealed class IterationIndexBindingTests
{
    private const string STATIC_FILL = "private static void Fill(int[] cells, int index) { cells[index] = 1; }";
    private const string ASYNC_PREFIX_FILL =
        "private static async Task FillAsync(int[] cells, int index) { cells[index] = 1; await Task.Yield(); }";
    private const string ASYNC_TAIL_FILL =
        "private static async Task FillAsync(int[] cells, int index) { await Task.Yield(); cells[index] = 1; }";
    private const string CALL_ASYNC_FILL = "_ = FillAsync(_cells, i);";

    [Theory]
    [InlineData("static-callee-method-group")]
    [InlineData("static-callee-lambda")]
    [InlineData("instance-callee-field-array")]
    [InlineData("two-level-callee")]
    [InlineData("async-callee-before-its-await")]
    [InlineData("async-callee-before-await-method-group")]
    public void Callee_write_binds_the_iteration_value(string form)
    {
        var (run, callee) = form switch
        {
            "static-callee-method-group" => (Loop("Fill(_cells, i);", STATIC_FILL, methodGroup: true), "Fill"),
            "static-callee-lambda" => (Loop("Fill(_cells, i);", STATIC_FILL, methodGroup: false), "Fill"),
            "instance-callee-field-array" => (Loop("Fill(i);", "private void Fill(int index) { _cells[index] = 1; }",
                                                   methodGroup: true), "Fill"),
            "two-level-callee" => (Loop("Pass(_cells, i);", STATIC_FILL +
                                       " private static void Pass(int[] cells, int index) => Fill(cells, index);",
                                       methodGroup: true), "Fill"),
            "async-callee-before-its-await" => (Loop(CALL_ASYNC_FILL, ASYNC_PREFIX_FILL, methodGroup: false), "FillAsync"),
            "async-callee-before-await-method-group" => (Loop(CALL_ASYNC_FILL, ASYNC_PREFIX_FILL, methodGroup: true), "FillAsync"),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form, null)
        };

        var control = Control(run);
        foreach (var write in CalleeWrites(run, callee))
        {
            Assert.Equal(control.SelectorTerm, write.SelectorTerm);
            Assert.False(write.IsIterationIndexed);
            Assert.Equal(control.ExecutionId, write.ExecutionId);
        }

        var pairs = run.Pairs.Pairs.Where(pair => pair.Resource.Member.Name == "_cells");
        Assert.Contains(pairs, pair => IsCalleeCellWrite(pair.First, callee) && IsCalleeCellWrite(pair.Second, callee) &&
                                       pair.First.Symbol == pair.Second.Symbol &&
                                       pair.First.OperationId == pair.Second.OperationId &&
                                       pair.First.InstanceId == pair.Second.InstanceId &&
                                       pair.First.ExecutionId == control.ExecutionId && pair.Second.ExecutionId == control.ExecutionId);
    }

    [Theory]
    [InlineData("async-callee-after-its-await-lambda")]
    [InlineData("async-callee-after-its-await-method-group")]
    public void Write_after_the_callees_await_stands_in_its_tail(string form)
    {
        var run = Loop(CALL_ASYNC_FILL, ASYNC_TAIL_FILL, methodGroup: form == "async-callee-after-its-await-method-group");
        var control = Control(run);
        var analysis = run.Execution.Analysis;
        foreach (var write in CalleeWrites(run, "FillAsync"))
        {
            Assert.False(write.IsIterationIndexed);
            Assert.NotEqual(control.ExecutionId, write.ExecutionId);
            Assert.Equal(write.InstanceId, analysis.Entries[write.ExecutionId][0].InstanceId);
            Assert.Contains(analysis.TailStarts[(write.ExecutionId, write.InstanceId)],
                            start => start.CallerExecution == control.ExecutionId);
        }
    }

    private static Access Control(EngineRun run)
    {
        var control = Assert.Single(run.Of("_probe"), access => access.Operation == AccessOperation.Write);
        Assert.NotNull(control.Resource.Selector);

        var analysis = run.Execution.Analysis;
        var execution = analysis.Execution(control.ExecutionId);
        Assert.Equal(ExecutionKind.Spawn, execution.Kind);
        var origin = execution.Origin;
        Assert.NotNull(origin);
        Assert.Equal("Parallel.For", origin.Api);
        Assert.False(origin.IsTail);
        Assert.Equal(control.InstanceId, analysis.Entries[control.ExecutionId][0].InstanceId);

        var selector = Assert.IsType<VariableTerm>(control.SelectorTerm);
        var iteration = Assert.Single(run.Execution.Heap.Program.Result.Bodies[control.BodyId].Parameters,
                                      parameter => parameter.Ordinal == 0);
        Assert.Equal(32, selector.Width);
        Assert.Equal($"local|{control.InstanceId}|{control.BodyId}:{iteration.Value}", selector.Identity);
        Assert.True(control.IsIterationIndexed);
        return control;
    }

    private static IEnumerable<Access> CalleeWrites(EngineRun run, string callee)
    {
        var accesses = run.Of("_cells");
        Assert.Contains(accesses, access => IsCalleeCellWrite(access, callee));
        return accesses.Where(access => IsCalleeCellWrite(access, callee));
    }

    private static bool IsCalleeCellWrite(Access access, string callee) =>
        access.Resource.Member.Name == "_cells" && access.Resource.Selector is not null &&
        access.Operation == AccessOperation.Write && access.Symbol.StartsWith($"Sender.{callee}(", StringComparison.Ordinal);

    private static EngineRun Loop(string call, string members, bool methodGroup)
    {
        var body = $"{{ _probe[i] = 1; {call} }}";
        var action = methodGroup ? "Body" : $"i => {body}";
        return Analyze(Usings + $$"""
            public sealed class Sender
            {
                private readonly int[] _cells = new int[2];
                private readonly int[] _probe = new int[2];

                public void Run() { Parallel.For(0, 2, {{action}}); }
                {{(methodGroup ? $"private void Body(int i) {body}" : string.Empty)}}
                {{members}}
            }

            public sealed class LoopWorker : BackgroundService
            {
                private readonly Sender _sender;
                public LoopWorker(Sender sender) => _sender = sender;

                protected override Task ExecuteAsync(CancellationToken stoppingToken)
                {
                    _sender.Run();
                    return Task.CompletedTask;
                }
            }
            """ + Startup("services.AddSingleton<Sender>(); services.AddHostedService<LoopWorker>();"));
    }
}
