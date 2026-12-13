namespace Demo.Web.Cases.DispatchReceiverResolvedInPart;

public sealed class Tally
{
    public int Hits;
}

public interface IStep
{
    void Apply(Tally tally);
}

public sealed class QuietStep : IStep
{
    public void Apply(Tally tally)
    {
    }
}

public sealed class CountingStep : IStep
{
    public void Apply(Tally tally) => tally.Hits = 1;
}

/// <summary>One worker resets the tally. The other applies a step that is either the quiet step the board holds or one reflection makes,
/// a counting step whose <c>Apply</c> writes the tally. The analysis names the quiet step and cannot name what reflection makes, so the
/// call runs the quiet step's body and is besides a call it cannot resolve: the counting step's write races with the reset.</summary>
public sealed class Board
{
    private readonly Tally _tally = new();
    private readonly IStep _quiet = new QuietStep();

    private IStep Step() => Environment.TickCount % 2 == 0 ? _quiet : (IStep)Activator.CreateInstance(typeof(CountingStep))!;

    public void Reset() => _tally.Hits = 0;

    public void Advance() => Step().Apply(_tally);
}

public sealed class ResetWorker : BackgroundService
{
    private readonly Board _board;

    public ResetWorker(Board board) => _board = board;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _board.Reset();
        return Task.CompletedTask;
    }
}

public sealed class AdvanceWorker : BackgroundService
{
    private readonly Board _board;

    public AdvanceWorker(Board board) => _board = board;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _board.Advance();
        return Task.CompletedTask;
    }
}

public static class DispatchReceiverResolvedInPartCase
{
    public static IServiceCollection AddDispatchReceiverResolvedInPart(this IServiceCollection services) =>
        services.AddSingleton<Board>()
                .AddHostedService<ResetWorker>()
                .AddHostedService<AdvanceWorker>();
}
