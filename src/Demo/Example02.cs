namespace Demo;

using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Memory;

/// <summary>
/// Shows where the data produced by the branches of a FlowSwitch lives by the time a FlowJoin runs.
///
/// Connections in a Flowchart only carry control flow (tokens/outcomes); they do not carry a payload.
/// Branch results are instead stored in the workflow execution:
///   1. In variables declared on the Flowchart (shared memory scope, persisted with the workflow).
///   2. In each activity's output (recorded in the workflow's activity output register).
///
/// Because the join is part of the same Flowchart, it can read both by name/activity ID.
/// </summary>
public static class Example02
{
    public static async Task RunDemoAsync(IWorkflowRunner workflowRunner)
    {
        Console.WriteLine();
        Console.WriteLine("=== Example 02: branch results at the join ===");

        // Variables declared on the Flowchart are stored in the Flowchart's memory scope.
        // Every branch activity and the join have the Flowchart as an ancestor scope,
        // so they all read and write the same variable blocks.
        var resultA = new Variable<string>("resultA", "(not produced)");
        var resultB = new Variable<string>("resultB", "(not produced)");
        var resultC = new Variable<string>("resultC", "(not produced)");

        var start = new WriteLine("Start");

        var flowSwitch = new FlowSwitch
        {
            Mode = new(SwitchMode.MatchAny), // All cases are true, so all three branches run.
            Cases =
            {
                new FlowSwitchCase("A", () => true),
                new FlowSwitchCase("B", () => true),
                new FlowSwitchCase("C", () => true),
            }
        };

        // Each branch writes its result to two different places:
        //   1. A Flowchart-scoped variable (shared workflow memory).
        //   2. Its own Result output (recorded in the activity output register).
        var branchA = new ProduceResult("A", resultA);
        var branchB = new ProduceResult("B", resultB);
        var branchC = new ProduceResult("C", resultC);

        // WaitAllActive makes the join wait until every branch that was activated has completed,
        // so all three results are available when the join executes.
        //
        // With FlowJoinMode.WaitAny the join runs as soon as the first branch completes and cancels
        // the remaining branches. In that case only part of the data has been produced by the time
        // the join runs. The join mode therefore determines how complete the data at the join is.
        var join = new ResultJoin(
            [resultA, resultB, resultC],
            [branchA, branchB, branchC])
        {
            Mode = new(FlowJoinMode.WaitAllActive)
        };

        var end = new WriteLine("End");

        var flowchart = new Flowchart
        {
            Start = start,
            Variables = { resultA, resultB, resultC },
            Activities =
            {
                start,
                flowSwitch,
                branchA,
                branchB,
                branchC,
                join,
                end
            },
            Connections =
            {
                new(start, flowSwitch),
                new Connection(
                    new Endpoint(flowSwitch, "A"),
                    new Endpoint(branchA)),
                new Connection(
                    new Endpoint(flowSwitch, "B"),
                    new Endpoint(branchB)),
                new Connection(
                    new Endpoint(flowSwitch, "C"),
                    new Endpoint(branchC)),
                new(branchA, join),
                new(branchB, join),
                new(branchC, join),
                new(join, end)
            }
        };

        var result = await workflowRunner.RunAsync(flowchart);
        Console.WriteLine($"Workflow status: {result.WorkflowState.Status}");
    }

    /// <summary>
    /// Writes a value to a shared variable and to its own Result output.
    /// </summary>
    public sealed class ProduceResult : CodeActivity<string>
    {
        public ProduceResult()
        {
            Result = new();
        }

        public ProduceResult(string label, Variable<string> target) : this()
        {
            Label = label;
            Target = target;
        }

        public string Label { get; set; } = "";
        public Variable<string> Target { get; set; } = null!;

        protected override void Execute(ActivityExecutionContext context)
        {
            var value = $"result-from-{Label}";
            Console.WriteLine($"  Branch {Label}: producing '{value}'");

            // Shared Flowchart memory, available to every other activity in the scope.
            Target.Set(context, value);

            // This activity's own output, recorded in the workflow's activity output register.
            context.Set(Result, value);
        }
    }

    /// <summary>
    /// A FlowJoin that reads the data produced by the branches before it completes.
    /// </summary>
    public sealed class ResultJoin : FlowJoin
    {
        public ResultJoin()
        {
        }

        public ResultJoin(ICollection<Variable<string>> trackedVariables, ICollection<IActivity> producers)
        {
            TrackedVariables = trackedVariables;
            Producers = producers;
        }

        public ICollection<Variable<string>> TrackedVariables { get; set; } = [];
        public ICollection<IActivity> Producers { get; set; } = [];

        protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
        {
            Console.WriteLine("  Join: reading branch results");

            foreach (var variable in TrackedVariables)
                Console.WriteLine($"    variable.{variable.Name} = '{variable.Get(context)}'");

            foreach (var producer in Producers)
                Console.WriteLine($"    {producer.Id}.Result = '{producer.GetOutput<string>(context, "Result")}'");

            await base.ExecuteAsync(context);
        }
    }
}
