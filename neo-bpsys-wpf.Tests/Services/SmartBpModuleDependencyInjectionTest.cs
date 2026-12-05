extern alias smartbp;

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.ProductTour;
using Xunit;

using SmartBpModuleEntryPoint = smartbp::neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint;
using SmartBpReconciliationService = smartbp::neo_bpsys_wpf.SmartBp.Module.Abstractions.ISmartBpReconciliationService;

namespace neo_bpsys_wpf.Tests.Services;

/// <summary>Serializes tests that temporarily configure SmartBP's static OCR path registry.</summary>
[CollectionDefinition("SmartBp module dependency injection", DisableParallelization = true)]
public sealed class SmartBpModuleDependencyInjectionCollection
{
    /// <summary>The xUnit collection name for SmartBP dependency injection checks.</summary>
    public const string Name = "SmartBp module dependency injection";
}

[Collection(SmartBpModuleDependencyInjectionCollection.Name)]
public sealed class SmartBpModuleDependencyInjectionTest
{
    /// <summary>Checks the reconciliation graph and verifies that the module reuses the host queue instance.</summary>
    [Fact]
    public void BuildServices_ResolvesReconciliation_AndKeepsHostTransitionQueueInstance()
    {
        var queueMock = new Mock<ICharacterTransitionQueue>();
        var disposableQueueMock = queueMock.As<IDisposable>();
        var hostServices = new ServiceCollection();
        hostServices.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        hostServices.AddSingleton<ISmartBpOcrModelPathProvider>(Mock.Of<ISmartBpOcrModelPathProvider>());
        hostServices.AddSingleton<ISharedDataService>(Mock.Of<ISharedDataService>());
        hostServices.AddSingleton<IGameGuidanceService>(Mock.Of<IGameGuidanceService>());
        hostServices.AddSingleton<ICharacterSelectionService>(Mock.Of<ICharacterSelectionService>());
        hostServices.AddSingleton<ICharacterTransitionQueue>(queueMock.Object);
        hostServices.AddSingleton<IWindowCaptureService>(Mock.Of<IWindowCaptureService>());
        hostServices.AddSingleton<IFilePickerService>(Mock.Of<IFilePickerService>());
        hostServices.AddSingleton<IInfoBarService>(Mock.Of<IInfoBarService>());
        hostServices.AddSingleton<ISettingsHostService>(Mock.Of<ISettingsHostService>());
        hostServices.AddSingleton<IGlobalRestartService>(Mock.Of<IGlobalRestartService>());
        hostServices.AddSingleton<IFileDownloadService>(Mock.Of<IFileDownloadService>());
        hostServices.AddSingleton<ISmartBpModuleStorageProvider>(Mock.Of<ISmartBpModuleStorageProvider>());
        hostServices.AddSingleton<IGitHubDownloadUrlResolver>(Mock.Of<IGitHubDownloadUrlResolver>());
        hostServices.AddSingleton<ISmartBpAutoRecognitionGlobalControl>(Mock.Of<ISmartBpAutoRecognitionGlobalControl>());
        hostServices.AddSingleton<ISmartBpAutoRecognitionGlobalControlSink>(Mock.Of<ISmartBpAutoRecognitionGlobalControlSink>());
        hostServices.AddSingleton<ITutorialRunner>(Mock.Of<ITutorialRunner>());

        using var hostProvider = hostServices.BuildServiceProvider();
        var registryType = typeof(SmartBpModuleEntryPoint).Assembly.GetType(
            "neo_bpsys_wpf.Services.SmartBpOcrModelRegistry",
            throwOnError: true)!;
        var pathProviderField = registryType.GetField(
            "_pathProvider",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var previousPathProvider = pathProviderField.GetValue(null);
        var moduleProvider = SmartBpModuleEntryPoint.BuildServices(hostProvider);
        try
        {
            Assert.NotNull(moduleProvider.GetRequiredService<SmartBpReconciliationService>());
            Assert.Same(queueMock.Object, moduleProvider.GetRequiredService<ICharacterTransitionQueue>());
        }
        finally
        {
            moduleProvider.Dispose();
            pathProviderField.SetValue(null, previousPathProvider);
        }

        disposableQueueMock.Verify(queue => queue.Dispose(), Times.Never);
    }
}
