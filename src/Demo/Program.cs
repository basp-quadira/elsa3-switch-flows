using Demo;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management.Extensions;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();

services.AddElsa();

// Example02 defines custom activities. Registering them lets Elsa create descriptors,
// which is also how custom activity outputs get their memory block IDs assigned.
services.AddActivity<Example02.ProduceResult>();
services.AddActivity<Example02.ResultJoin>();

var serviceProvider = services.BuildServiceProvider();
var workflowRunner = serviceProvider.GetRequiredService<IWorkflowRunner>();

await Example01.RunDemoAsync(
    workflowRunner,
    "MatchAny + WaitAny",
    SwitchMode.MatchAny,
    FlowJoinMode.WaitAny);

await Example01.RunDemoAsync(
    workflowRunner,
    "MatchAny + WaitAllActive",
    SwitchMode.MatchAny,
    FlowJoinMode.WaitAllActive);

await Example01.RunDemoAsync(
    workflowRunner,
    "MatchFirst + WaitAllActive",
    SwitchMode.MatchFirst,
    FlowJoinMode.WaitAllActive);

await Example01.RunDemoAsync(
    workflowRunner,
    "MatchAny + WaitAll (join is expected to be skipped)",
    SwitchMode.MatchAny,
    FlowJoinMode.WaitAll);

await Example02.RunDemoAsync(workflowRunner);

await Example03.RunDemoAsync(workflowRunner);
