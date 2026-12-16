#nullable enable

using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Messages;
using neo_bpsys_wpf.Services;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using System.Threading;
using Wpf.Ui;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

public class GameGuidanceEventPayloadTest
{
    /// <summary>
    /// 验证 step 与 highlight 事件负载的稳定括号索引文本。
    /// </summary>
    [Fact]
    public void IndexesText_UsesStableBracketedFormatting()
    {
        Assert.Equal("[]", CreateStepArgs(null).IndexesText);
        Assert.Equal("[]", CreateStepArgs([]).IndexesText);
        Assert.Equal("[1]", CreateStepArgs([1]).IndexesText);
        Assert.Equal("[1, 2]", CreateStepArgs([1, 2]).IndexesText);
        Assert.Equal("[1, 2]", new GameGuidanceHighlightChangedEventArgs(GameAction.PickSur, [1, 2]).IndexesText);
    }

    /// <summary>
    /// 验证 step changed 参数可以在不带本地化动作显示名的情况下构造。
    /// </summary>
    [Fact]
    public void StepChangedArgs_CarryStableActionsAndIndexes()
    {
        var args = new GameGuidanceStepChangedEventArgs(
            stepIndex: 1,
            action: GameAction.PickSur,
            index: [0],
            time: 30,
            previousStepIndex: 0,
            previousAction: GameAction.BanSur,
            previousIndex: [1, 2],
            previousTime: 40);

        Assert.Equal(GameAction.PickSur, args.Action);
        Assert.Equal("[0]", args.IndexesText);
        Assert.Equal(GameAction.BanSur, args.PreviousAction);
        Assert.Equal("[1, 2]", args.PreviousIndexesText);
    }

    /// <summary>
    /// 验证首个引导步骤不会上报前一个步骤。
    /// </summary>
    [Fact]
    public async Task NextStepAsync_FirstStep_HasNoPreviousStep()
    {
        var service = CreateService(
        [
            new GameGuidanceService.Step { Action = GameAction.PickSur, Index = [1] }
        ]);
        GameGuidanceStepChangedEventArgs? received = null;
        service.GuidanceStepChanged += (_, args) => received = args;

        await service.NextStepAsync();

        Assert.NotNull(received);
        Assert.Equal(0, received.StepIndex);
        Assert.Null(received.PreviousStepIndex);
        Assert.Null(received.PreviousAction);
        Assert.Null(received.PreviousIndexes);
        Assert.Equal("[]", received.PreviousIndexesText);
    }

    /// <summary>
    /// 验证向前导航时会上报导航前处于活动状态的步骤。
    /// </summary>
    [Fact]
    public async Task NextStepAsync_ReportsPreviousStep()
    {
        var service = CreateService(
        [
            new GameGuidanceService.Step { Action = GameAction.PickSur, Index = [1] },
            new GameGuidanceService.Step { Action = GameAction.PickHun, Index = [0] }
        ]);
        GameGuidanceStepChangedEventArgs? received = null;
        service.GuidanceStepChanged += (_, args) => received = args;

        await service.NextStepAsync();
        await service.NextStepAsync();

        Assert.NotNull(received);
        Assert.Equal(GameAction.PickHun, received.Action);
        Assert.Equal("[0]", received.IndexesText);
        Assert.Equal(0, received.PreviousStepIndex);
        Assert.Equal(GameAction.PickSur, received.PreviousAction);
        Assert.Equal("[1]", received.PreviousIndexesText);
        Assert.Equal(1, received.PreviousFirstIndex);
    }

    /// <summary>
    /// 验证向后导航时会上报导航前处于活动状态的步骤。
    /// </summary>
    [Fact]
    public async Task PrevStepAsync_ReportsStepBeforeMovingBackward()
    {
        var service = CreateService(
        [
            new GameGuidanceService.Step { Action = GameAction.PickSur, Index = [1] },
            new GameGuidanceService.Step { Action = GameAction.PickHun, Index = [0] },
            new GameGuidanceService.Step { Action = GameAction.BanSur, Index = [2] }
        ]);
        GameGuidanceStepChangedEventArgs? received = null;
        service.GuidanceStepChanged += (_, args) => received = args;

        await service.NextStepAsync();
        await service.NextStepAsync();
        await service.NextStepAsync();
        await service.PrevStepAsync();

        Assert.NotNull(received);
        Assert.Equal(1, received.StepIndex);
        Assert.Equal(2, received.PreviousStepIndex);
        Assert.Equal(GameAction.BanSur, received.PreviousAction);
        Assert.Equal("[2]", received.PreviousIndexesText);
    }

    /// <summary>
    /// 验证权威步骤事件先于后台高亮消息发布。
    /// </summary>
    [Fact]
    public async Task MoveToStepAsync_PublishesStepChangedBeforeHighlightMessage()
    {
        WeakReferenceMessenger.Default.Reset();
        try
        {
            var service = CreateService(
            [
                new GameGuidanceService.Step { Action = GameAction.BanHun, Index = [0, 1] },
                new GameGuidanceService.Step { Action = GameAction.PickSur, Index = [0, 1] }
            ]);
            SetCurrentStep(service, 0);
            var order = new List<string>();
            service.GuidanceStepChanged += (_, args) =>
            {
                Assert.Equal(GameAction.PickSur, args.Action);
                order.Add("step");
            };
            WeakReferenceMessenger.Default.Register<HighlightMessage>(
                new HighlightRecorder(order),
                static (recipient, message) => ((HighlightRecorder)recipient).Receive(message));

            var error = await service.MoveToStepAsync(1);

            Assert.Null(error);
            Assert.Equal(["step", "highlight"], order);
        }
        finally
        {
            WeakReferenceMessenger.Default.Reset();
        }
    }

    /// <summary>
    /// 验证失败的权威步骤事件不会让后台高亮超前于它。
    /// </summary>
    [Fact]
    public async Task MoveToStepAsync_WhenStepChangedThrows_DoesNotSendHighlightMessage()
    {
        WeakReferenceMessenger.Default.Reset();
        try
        {
            var service = CreateService(
            [
                new GameGuidanceService.Step { Action = GameAction.BanHun, Index = [0] },
                new GameGuidanceService.Step { Action = GameAction.PickSur, Index = [1] }
            ]);
            SetCurrentStep(service, 0);
            var highlightSent = false;
            service.GuidanceStepChanged += (_, _) => throw new InvalidOperationException("bridge failed");
            WeakReferenceMessenger.Default.Register<HighlightMessage>(
                new HighlightFlag(() => highlightSent = true),
                static (recipient, message) => ((HighlightFlag)recipient).Receive(message));

            var error = await service.MoveToStepAsync(1);

            Assert.Contains("bridge failed", error);
            Assert.False(highlightSent);
            Assert.Equal(0, service.GetRuntimeSnapshot().CurrentStepIndex);
        }
        finally
        {
            WeakReferenceMessenger.Default.Reset();
        }
    }

    private static GameGuidanceStepChangedEventArgs CreateStepArgs(List<int>? indexes) =>
        new(0, GameAction.PickSur, indexes, null);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task NavigationReadinessControlsHighlightAndStoppedGuidanceCannotResume(bool ready, bool stop)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigation = new Mock<IBackendNavigationService>();
        navigation.SetupGet(service => service.IsNavigationEnabled).Returns(true);
        navigation.Setup(service => service.NavigateAsync(It.IsAny<Type>(), It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .Returns(completion.Task);
        var service = CreateService([new GameGuidanceService.Step { Action = GameAction.PickSur, Index = [1] }], navigation.Object);
        var highlights = 0;
        service.GuidanceHighlightChanged += (_, args) => { if (args.Action is not null) highlights++; };
        var moving = service.NextStepAsync();
        Assert.False(moving.IsCompleted);
        Assert.Equal(0, highlights);
        if (stop) service.StopGuidance();
        completion.SetResult(ready);
        await moving;
        Assert.Equal(ready && !stop ? 1 : 0, highlights);
        Assert.Equal(!stop, service.IsGuidanceStarted);
    }

    private static GameGuidanceService CreateService(List<GameGuidanceService.Step> workflow, IBackendNavigationService? navigation = null)
    {
        var service = new GameGuidanceService(
            new Mock<ISharedDataService>().Object,
            navigation ?? new Mock<IBackendNavigationService>().Object,
            new Mock<IInfoBarService>().Object,
            NullLogger<GameGuidanceService>.Instance)
        {
            IsGuidanceStarted = true
        };
        var gamePropertyField = typeof(GameGuidanceService).GetField(
            "_currentGameProperty",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(gamePropertyField);
        gamePropertyField.SetValue(service, new GameGuidanceService.GameProperty { WorkFlow = workflow });
        return service;
    }

    private static void SetCurrentStep(GameGuidanceService service, int stepIndex)
    {
        var currentStepField = typeof(GameGuidanceService).GetField(
            "_currentStep",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(currentStepField);
        currentStepField.SetValue(service, stepIndex);
    }

    private sealed class HighlightRecorder(List<string> order)
    {
        public void Receive(HighlightMessage message)
        {
            if (message.GameAction == GameAction.PickSur)
            {
                order.Add("highlight");
            }
        }
    }

    private sealed class HighlightFlag(Action set)
    {
        public void Receive(HighlightMessage message)
        {
            if (message.GameAction == GameAction.PickSur)
            {
                set();
            }
        }
    }
}
