namespace Demo;

using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Extensions;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Options;

/// <summary>
/// Demonstrates token-based flowchart execution and the five <see cref="MergeMode"/> values.
///
/// Every workflow in this example is executed with <c>WithTokenBasedFlowchart()</c>, so the
/// behaviour shown here is the token-based behaviour, not the legacy counter-based behaviour.
///
/// The merge-mode examples deliberately use a plain <see cref="Sequence"/> as the join target
/// instead of <see cref="FlowJoin"/>. In token-based mode, any activity can be a join; its merge
/// behaviour is configured with <c>SetMergeMode(...)</c>. <see cref="FlowJoin"/> is deprecated for
/// token-based flow because its three join modes are mapped onto only two merge modes.
/// </summary>
public static class Example03
{
    public static async Task RunDemoAsync(IWorkflowRunner workflowRunner)
    {
        Console.WriteLine();
        Console.WriteLine("=== Example 03: token-based flow and merge modes ===");
        Console.WriteLine("All workflows run with RunWorkflowOptions.WithTokenBasedFlowchart().");

        // The same fork/join graph is executed once per merge mode. This makes it easy to compare
        // how often the join runs and whether it waits for all branches.
        foreach (var mode in new[]
                 {
                     MergeMode.Stream,
                     MergeMode.Merge,
                     MergeMode.Converge,
                     MergeMode.Race,
                     MergeMode.Cascade
                 })
        {
            await RunThreeBranchJoinAsync(workflowRunner, mode);
        }

        // A conditional switch where only branch A is taken. Stream tolerates the untaken
        // branches; Merge and Converge do not, because their missing tokens are never emitted.
        await RunDeadBranchAsync(workflowRunner, MergeMode.Stream);
        await RunDeadBranchAsync(workflowRunner, MergeMode.Merge);
        await RunDeadBranchAsync(workflowRunner, MergeMode.Converge);

        // Merge ignores backward (loop) connections. Converge includes them, so a loop entry
        // that also has a backward inbound connection cannot start on the first pass.
        await RunLoopAsync(workflowRunner, MergeMode.Merge);
        await RunLoopAsync(workflowRunner, MergeMode.Converge);

        // FlowJoin is still supported, but in token mode it is translated to a MergeMode:
        // WaitAny -> Race, WaitAll/WaitAllActive -> Merge.
        await RunFlowJoinMappingAsync(workflowRunner, FlowJoinMode.WaitAny);
        await RunFlowJoinMappingAsync(workflowRunner, FlowJoinMode.WaitAllActive);

        Console.WriteLine();
        Console.WriteLine("Example 03 finished.");
    }

    /// <summary>
    /// Runs a three-branch fork/join with the specified merge mode.
    ///
    /// Branch A has one step; branches B and C have two steps. The join is a two-step sequence,
    /// so it takes more than one scheduler turn. That makes the difference between Stream and the
    /// blocking modes visible: Stream can schedule the join again when a later branch arrives,
    /// while Merge/Converge/Race/Cascade normally run the join once per activation wave.
    /// </summary>
    private static async Task RunThreeBranchJoinAsync(IWorkflowRunner workflowRunner, MergeMode mode)
    {
        Console.WriteLine();
        Console.WriteLine($"--- MergeMode.{mode}: three active branches ---");

        var start = new WriteLine("Start");
        var flowSwitch = new FlowSwitch
        {
            Mode = new(SwitchMode.MatchAny),
            Cases =
            {
                new FlowSwitchCase("A", () => true),
                new FlowSwitchCase("B", () => true),
                new FlowSwitchCase("C", () => true),
            }
        };

        var a1 = new WriteLine("  A1");
        var b1 = new WriteLine("  B1");
        var b2 = new WriteLine("  B2");
        var c1 = new WriteLine("  C1");
        var c2 = new WriteLine("  C2");

        // Any activity with multiple inbound connections is an implicit join. Here the join is a
        // Sequence, which also makes the join itself take multiple scheduler turns.
        var join = new Sequence
        {
            Activities =
            {
                new WriteLine("  JOIN 1"),
                new WriteLine("  JOIN 2")
            }
        };
        join.SetMergeMode(mode);

        var end = new WriteLine("End");

        var flowchart = new Flowchart
        {
            Start = start,
            Activities = { start, flowSwitch, a1, b1, b2, c1, c2, join, end },
            Connections =
            {
                new(start, flowSwitch),
                new Connection(new Endpoint(flowSwitch, "A"), new Endpoint(a1)),
                new Connection(new Endpoint(flowSwitch, "B"), new Endpoint(b1)),
                new Connection(new Endpoint(flowSwitch, "C"), new Endpoint(c1)),
                new(a1, join),
                new(b1, b2),
                new(b2, join),
                new(c1, c2),
                new(c2, join),
                new(join, end)
            }
        };

        var result = await workflowRunner.RunAsync(
            flowchart,
            new RunWorkflowOptions().WithTokenBasedFlowchart());

        Console.WriteLine($"  status: {result.WorkflowState.Status}");

        if (mode == MergeMode.Stream)
            Console.WriteLine("  note: Stream can run the join again when a later branch arrives.");
    }

    /// <summary>
    /// Runs a conditional switch where only branch A is taken. Branches B and C never run and
    /// therefore never emit tokens.
    /// </summary>
    private static async Task RunDeadBranchAsync(IWorkflowRunner workflowRunner, MergeMode mode)
    {
        Console.WriteLine();
        Console.WriteLine($"--- MergeMode.{mode}: only branch A is taken ---");

        var start = new WriteLine("Start");
        var flowSwitch = new FlowSwitch
        {
            Mode = new(SwitchMode.MatchAny),
            Cases =
            {
                new FlowSwitchCase("A", () => true),
                new FlowSwitchCase("B", () => false),
                new FlowSwitchCase("C", () => false),
            }
        };

        var a1 = new WriteLine("  A1");
        var b1 = new WriteLine("  B1 (not taken)");
        var c1 = new WriteLine("  C1 (not taken)");

        var join = new WriteLine("  JOIN");
        join.SetMergeMode(mode);

        var end = new WriteLine("End");

        var flowchart = new Flowchart
        {
            Start = start,
            Activities = { start, flowSwitch, a1, b1, c1, join, end },
            Connections =
            {
                new(start, flowSwitch),
                new Connection(new Endpoint(flowSwitch, "A"), new Endpoint(a1)),
                new Connection(new Endpoint(flowSwitch, "B"), new Endpoint(b1)),
                new Connection(new Endpoint(flowSwitch, "C"), new Endpoint(c1)),
                new(a1, join),
                new(b1, join),
                new(c1, join),
                new(join, end)
            }
        };

        var result = await workflowRunner.RunAsync(
            flowchart,
            new RunWorkflowOptions().WithTokenBasedFlowchart());

        Console.WriteLine($"  status: {result.WorkflowState.Status} / {result.WorkflowState.SubStatus}");

        if (mode is MergeMode.Merge or MergeMode.Converge)
            Console.WriteLine("  note: B and C never emitted tokens, so the join is never scheduled.");
    }

    /// <summary>
    /// Runs a small counted loop. The loop entry has one forward inbound connection (from Start)
    /// and one backward inbound connection (from the decision).
    ///
    /// Merge only considers forward connections, so it schedules the loop entry on every pass.
    /// Converge considers all connections, so it waits for the backward connection on the first
    /// pass as well and never gets started.
    /// </summary>
    private static async Task RunLoopAsync(IWorkflowRunner workflowRunner, MergeMode mode)
    {
        Console.WriteLine();
        Console.WriteLine($"--- Loop with MergeMode.{mode} ---");

        var counter = new Variable<int>("counter", 0);
        var start = new WriteLine("Start");

        var loopJoin = new WriteLine("  Loop join");
        loopJoin.SetMergeMode(mode);

        var body = new Sequence
        {
            Activities =
            {
                new SetVariable<int>(counter, ctx => counter.Get(ctx) + 1),
                new WriteLine(ctx => $"  Body: counter={counter.Get(ctx)}")
            }
        };

        var decision = new FlowDecision(ctx => counter.Get(ctx) < 2);
        var end = new WriteLine("End");

        var flowchart = new Flowchart
        {
            Start = start,
            Variables = { counter },
            Activities = { start, loopJoin, body, decision, end },
            Connections =
            {
                new(start, loopJoin),
                new(loopJoin, body),
                new(body, decision),
                new Connection(new Endpoint(decision, "True"), new Endpoint(loopJoin)),
                new Connection(new Endpoint(decision, "False"), new Endpoint(end))
            }
        };

        var result = await workflowRunner.RunAsync(
            flowchart,
            new RunWorkflowOptions().WithTokenBasedFlowchart());

        Console.WriteLine($"  status: {result.WorkflowState.Status} / {result.WorkflowState.SubStatus}");

        if (mode == MergeMode.Converge)
            Console.WriteLine("  note: Converge waits for the backward edge, so the loop cannot start.");
    }

    /// <summary>
    /// Shows how the deprecated FlowJoin modes are translated in token-based mode:
    /// WaitAny becomes Race, and WaitAll/WaitAllActive become Merge.
    /// </summary>
    private static async Task RunFlowJoinMappingAsync(IWorkflowRunner workflowRunner, FlowJoinMode joinMode)
    {
        Console.WriteLine();
        Console.WriteLine($"--- FlowJoinMode.{joinMode}: only branch A is taken ---");

        var start = new WriteLine("Start");
        var flowSwitch = new FlowSwitch
        {
            Mode = new(SwitchMode.MatchAny),
            Cases =
            {
                new FlowSwitchCase("A", () => true),
                new FlowSwitchCase("B", () => false),
                new FlowSwitchCase("C", () => false),
            }
        };

        var a1 = new WriteLine("  A1");
        var b1 = new WriteLine("  B1 (not taken)");
        var c1 = new WriteLine("  C1 (not taken)");

        var join = new FlowJoin
        {
            Mode = new(joinMode)
        };

        var end = new WriteLine("End");

        var flowchart = new Flowchart
        {
            Start = start,
            Activities = { start, flowSwitch, a1, b1, c1, join, end },
            Connections =
            {
                new(start, flowSwitch),
                new Connection(new Endpoint(flowSwitch, "A"), new Endpoint(a1)),
                new Connection(new Endpoint(flowSwitch, "B"), new Endpoint(b1)),
                new Connection(new Endpoint(flowSwitch, "C"), new Endpoint(c1)),
                new(a1, join),
                new(b1, join),
                new(c1, join),
                new(join, end)
            }
        };

        var result = await workflowRunner.RunAsync(
            flowchart,
            new RunWorkflowOptions().WithTokenBasedFlowchart());

        Console.WriteLine($"  status: {result.WorkflowState.Status} / {result.WorkflowState.SubStatus}");

        if (joinMode == FlowJoinMode.WaitAllActive)
            Console.WriteLine("  note: WaitAllActive maps to Merge, which blocks on the untaken branches.");
    }
}
