namespace Demo;

using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;

public static class Example01
{
    public static async Task RunDemoAsync(
        IWorkflowRunner workflowRunner,
        string title,
        SwitchMode switchMode,
        FlowJoinMode joinMode)
    {
        Console.WriteLine();
        Console.WriteLine($"=== {title} ===");

        var start = new WriteLine("Start");
        var flowSwitch = new FlowSwitch
        {
            Mode = new(switchMode),
            Cases =
            {
                new FlowSwitchCase("A", () => true),
                new FlowSwitchCase("B", () => false),
                new FlowSwitchCase("C", () => false),
            }
        };

        // Branch A intentionally has two steps so that the join has to wait for
        // more than just the first branch to finish.
        var branchA1 = new WriteLine("  Branch A - step 1");
        var branchA2 = new WriteLine("  Branch A - step 2");
        var branchB = new WriteLine("  Branch B");
        var branchC = new WriteLine("  Branch C (should not run)");

        var join = new FlowJoin
        {
            Mode = new(joinMode)
        };
        
        var afterJoin = new WriteLine("Join complete - running after the join");
        var end = new WriteLine("End");

        var flowchart = new Flowchart
        {
            Start = start,
            Activities =
            {
                start,
                flowSwitch,
                branchA1,
                branchA2,
                branchB,
                branchC,
                join,
                afterJoin,
                end
            },
            Connections =
            {
                new(start, flowSwitch),
                new Connection(
                    new Endpoint(flowSwitch, "A"), 
                    new Endpoint(branchA1)),
                new Connection(
                    new Endpoint(flowSwitch, "B"), 
                    new Endpoint(branchB)),
                new Connection(
                    new Endpoint(flowSwitch, "C"), 
                    new Endpoint(branchC)),
                new(branchA1, branchA2),
                new(branchA2, join),
                new(branchB, join),
                new(branchC, join),
                new(join, afterJoin),
                new(afterJoin, end)
            }
        };

        var result = await workflowRunner.RunAsync(flowchart);
        Console.WriteLine($"Workflow status: {result.WorkflowState.Status}");
    }
}