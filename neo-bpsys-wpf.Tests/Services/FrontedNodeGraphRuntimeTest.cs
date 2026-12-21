using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

public class FrontedNodeGraphRuntimeTest
{
    private readonly FrontedNodeCatalog _catalog = new();

    [Fact]
    public async Task Runtime_Cancellation_CancelsDelay()
    {
        var delayProvider = new FakeDelayProvider { CancelInsideDelay = true };
        var graph = Connect(_catalog.CreateNode("flow.start"), _catalog.CreateNode("flow.delay"), _catalog.CreateNode("flow.end"));
        using var cts = new CancellationTokenSource();

        var result = await CreateRuntime(delayProvider).ExecuteAsync(graph, new FrontedGraphExecutionContext(), cts.Token);

        Assert.Equal(FrontedGraphExecutionStatus.Cancelled, result.Status);
    }

    [Fact]
    public async Task Chain_AnimateWaitTrue_BlocksOut()
    {
        var start = _catalog.CreateNode("flow.start");
        var animate = _catalog.CreateNode("action.animateProperty");
        animate.Properties["PropertyName"] = JsonSerializer.SerializeToElement("Opacity");
        animate.Properties["WaitForCompletion"] = JsonSerializer.SerializeToElement(true);
        var logB = LogNode("B");
        var end = _catalog.CreateNode("flow.end");
        var graph = new FrontedNodeGraph
        {
            Nodes = [start, animate, logB, end],
            Connections =
            [
                Link(start, "Out", animate, "In"),
                Link(animate, "Out", logB, "In"),
                Link(logB, "Out", end, "In")
            ]
        };

        var blockingExecutor = new BlockingActionExecutor();
        var resultTask = CreateRuntime().ExecuteAsync(
            graph,
            new FrontedGraphExecutionContext { ActionExecutor = blockingExecutor },
            TestContext.Current.CancellationToken);

        // B should not execute while animation is blocked
        await blockingExecutor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(resultTask.IsCompleted);
        Assert.DoesNotContain(blockingExecutor.CompletedRequests, r => r.RequestType == FrontedGraphActionRequestType.AnimateProperty);

        // Signal completion
        blockingExecutor.Complete();
        var result = await resultTask;

        Assert.Equal(FrontedGraphExecutionStatus.Success, result.Status);
    }

    [Fact]
    public async Task Parallel_OutRunsAfterAllBranches()
    {
        var start = _catalog.CreateNode("flow.start");
        var parallel = _catalog.CreateNode("flow.parallel");
        var logA = LogNode("A");
        var logB = LogNode("B");
        var logC = LogNode("C");
        var end = _catalog.CreateNode("flow.end");
        var graph = new FrontedNodeGraph
        {
            Nodes = [start, parallel, logA, logB, logC, end],
            Connections =
            [
                Link(start, "Out", parallel, "In"),
                Link(parallel, "Branch1", logA, "In"),
                Link(parallel, "Branch2", logB, "In"),
                Link(parallel, "Out", logC, "In"),
                Link(logC, "Out", end, "In")
            ]
        };

        var result = await CreateRuntime().ExecuteAsync(graph, new FrontedGraphExecutionContext(), TestContext.Current.CancellationToken);

        // Verify execution order: A and B appear before C (Out)
        var logItems = result.LogItems.Where(item => item.Level == FrontedGraphExecutionLogLevel.Information).ToArray();
        var aIndex = Array.FindIndex(logItems, item => item.Message == "A");
        var bIndex = Array.FindIndex(logItems, item => item.Message == "B");
        var cIndex = Array.FindIndex(logItems, item => item.Message == "C");
        Assert.True(aIndex >= 0 && bIndex >= 0 && cIndex >= 0);
        Assert.True(cIndex > aIndex, "Out (C) should execute after Branch1 (A)");
        Assert.True(cIndex > bIndex, "Out (C) should execute after Branch2 (B)");
    }

    private FrontedNodeGraphRuntime CreateRuntime(IFrontedGraphDelayProvider? delayProvider = null) =>
        new(_catalog, new FrontedNodeGraphValidator(_catalog), delayProvider);

    private FrontedNode LogNode(string message)
    {
        var node = _catalog.CreateNode("action.log");
        node.Properties["Message"] = JsonSerializer.SerializeToElement(message);
        return node;
    }

    private static FrontedNodeGraph Connect(FrontedNode first, FrontedNode second, FrontedNode third) =>
        new()
        {
            Nodes = [first, second, third],
            Connections = [Link(first, "Out", second, "In"), Link(second, "Out", third, "In")]
        };

    private static FrontedNodeConnection Link(FrontedNode source, string sourcePort, FrontedNode target, string targetPort) =>
        new() { SourceNodeId = source.NodeId, SourcePort = sourcePort, TargetNodeId = target.NodeId, TargetPort = targetPort };

    private sealed class FakeDelayProvider : IFrontedGraphDelayProvider
    {
        public bool CancelInsideDelay { get; init; }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (CancelInsideDelay)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class BlockingActionExecutor(bool completeImmediately = false) : IFrontedGraphActionExecutor
    {
        private readonly TaskCompletionSource _completion = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<FrontedGraphActionRequest> CompletedRequests { get; } = [];

        public void Complete() => _completion.TrySetResult();

        public async Task ExecuteAsync(FrontedGraphActionRequest request, CancellationToken cancellationToken)
        {
            if (completeImmediately)
            {
                CompletedRequests.Add(request);
                return;
            }

            Started.TrySetResult();
            await _completion.Task.WaitAsync(cancellationToken);
            CompletedRequests.Add(request);
        }
    }
}
