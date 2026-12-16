#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Controls.Modern.Scrolling;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Extensions.Registry;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Services.Registry;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.Tests.Controls;
using neo_bpsys_wpf.Tests.Infrastructure;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

[Collection(WpfUiCollectionDefinition.Name)]
public sealed class NavigationServiceFrameTest
{
    [Fact]
    public async Task DeepRoutesActivateUncreatedAncestorsAndHistoryRestoresOneCompleteRoute()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var oldPages = BackendPagesRegistryService.Registered.ToArray();
            var oldNavigations = BackendPagesRegistryService.Navigations.ToArray();
            BackendPagesRegistryService.Registered.Clear();
            BackendPagesRegistryService.Navigations.Clear();
            Window? window = null;
            try
            {
                var services = new ServiceCollection();
                services.AddBackendNavigation<BranchA>();
                services.AddBackendNavigation<InnerBranch>();
                services.AddBackendNavigation<BranchB>();
                services.AddBackendPage<DeepPage, object>();
                services.AddBackendPage<OtherPage, object>();
                var settings = new Mock<ISettingsHostService>();
                settings.SetupGet(service => service.Settings).Returns(new Settings());
                services.AddSingleton<IBackendNavigationService>(provider => new NavigationService(provider, settings.Object, NullLogger<NavigationService>.Instance));
                using var provider = services.BuildServiceProvider();
                var router = provider.GetRequiredService<IBackendNavigationService>();
                var frame = new ModernFrame { IsAnimationEnabled = false, ContentScrollHostMode = ModernFrameContentScrollHostMode.Auto };
                var navigation = new ModernNavigationView { Content = frame, IsAnimationEnabled = false };
                var resources = new ResourceDictionary { Source = new Uri("/neo-bpsys-wpf;component/Controls/Modern/Navigation/ModernNavigationView.xaml", UriKind.Relative) };
                window = new Window { Content = navigation, Width = 1000, Height = 700, ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
                window.Resources.MergedDictionaries.Add(resources);
                router.AttachNavigationHost(navigation, frame);
                window.Show();
                var parameter = new object();
                Assert.True(await router.NavigateAsync(typeof(DeepPage), parameter));
                var deep = Assert.IsType<DeepPage>(router.CurrentPageContent);
                Assert.True(deep.IsLoaded);
                Assert.Same(parameter, deep.Parameter);
                Assert.Same(provider.GetRequiredService<object>(), deep.DataContext);
                var firstBranch = Assert.IsType<BranchA>(frame.CurrentContent);
                Assert.Same(provider.GetRequiredService<InnerBranch>(), firstBranch.Frame.CurrentContent);
                using var cancel = new CancellationTokenSource();
                void CancelAfterAncestor(object? sender, ModernFrameNavigationEventArgs args)
                {
                    if (args.Content is BranchB) cancel.Cancel();
                }
                frame.NavigationCompleted += CancelAfterAncestor;
                Assert.False(await router.NavigateAsync(typeof(OtherPage), cancellationToken: cancel.Token));
                frame.NavigationCompleted -= CancelAfterAncestor;
                Assert.Same(firstBranch, frame.CurrentContent);
                Assert.True(deep.IsLoaded);
                Assert.Equal(0, deep.Departures);
                var superseded = router.NavigateAsync(typeof(OtherPage));
                var latest = router.NavigateAsync(typeof(DeepPage), parameter);
                Assert.False(await superseded);
                Assert.True(await latest);
                Assert.Same(firstBranch, frame.CurrentContent);
                var departuresBeforeRefusal = deep.Departures;
                Assert.Equal(0, departuresBeforeRefusal);
                deep.CancelDeparture = true;
                Assert.False(await router.NavigateAsync("test-other"));
                Assert.Same(firstBranch, frame.CurrentContent);
                Assert.True(deep.IsLoaded);
                Assert.Equal(departuresBeforeRefusal, deep.Departures);
                deep.CancelDeparture = false;
                Assert.True(await router.NavigateAsync("test-other"));
                Assert.Equal(departuresBeforeRefusal + 1, deep.Departures);
                Assert.IsType<OtherPage>(router.CurrentPageContent);
                Assert.True(router.GoBack());
                // A repeated route waits for the in-flight return, without adding another history entry.
                Assert.True(await router.NavigateAsync(typeof(DeepPage), parameter));
                Assert.Same(deep, router.CurrentPageContent);
                Assert.Equal(0, frame.BackStackDepth);
                Assert.Equal(0, firstBranch.Frame.BackStackDepth);
                Assert.True(router.GoForward());
                Assert.True(await router.NavigateAsync(typeof(OtherPage)));
                Assert.IsType<OtherPage>(router.CurrentPageContent);
                Assert.True(await router.NavigateAsync(typeof(BranchA)));
                Assert.Same(deep, router.CurrentPageContent);
                Assert.Same(firstBranch, frame.CurrentContent);
                // A failed/cancelled leaf must not invent a journal entry.
                provider.GetRequiredService<InnerBranch>().Frame.Navigating += (_, args) => args.Cancel = true;
                Assert.False(await router.NavigateAsync(typeof(InnerBranch), new object()));
            }
            finally
            {
                window?.Close();
                BackendPagesRegistryService.Registered.Clear();
                BackendPagesRegistryService.Registered.AddRange(oldPages);
                BackendPagesRegistryService.Navigations.Clear();
                BackendPagesRegistryService.Navigations.AddRange(oldNavigations);
            }
        });
    }

    public abstract class Branch : UserControl
    {
        public ModernFrame Frame { get; } = new() { IsAnimationEnabled = false, ContentScrollHostMode = ModernFrameContentScrollHostMode.Auto };
        protected Branch(IBackendNavigationService router, string id)
        {
            var navigation = new ModernNavigationView { Content = Frame, IsAnimationEnabled = false };
            Content = navigation;
            ModernScroll.SetOwnership(this, ModernScrollOwnership.Self);
            IDisposable? lease = null;
            Loaded += (_, _) => lease ??= router.RegisterNavigationHost(id, navigation, Frame);
            Unloaded += (_, _) => { lease?.Dispose(); lease = null; };
        }
    }
    [BackendNavigationInfo("test-a", "A")]
    public sealed class BranchA(IBackendNavigationService router) : Branch(router, "test-a");
    [BackendNavigationInfo("test-inner", "Inner", ParentId = "test-a")]
    public sealed class InnerBranch(IBackendNavigationService router) : Branch(router, "test-inner");
    [BackendNavigationInfo("test-b", "B")]
    public sealed class BranchB(IBackendNavigationService router) : Branch(router, "test-b");
    [BackendPageInfo("test-deep", "Deep", NavigationId = "test-inner")]
    public sealed class DeepPage : Page, IModernFrameNavigationAware
    {
        public object? Parameter { get; private set; }
        public bool CancelDeparture { get; set; }
        public int Departures { get; private set; }
        public void OnNavigatingFrom(ModernFrameNavigatingEventArgs args) => args.Cancel = CancelDeparture;
        public void OnNavigatedFrom(ModernFrameNavigationEventArgs args) => Departures++;
        public void OnNavigatedTo(ModernFrameNavigationEventArgs args) => Parameter = args.Parameter;
    }
    [BackendPageInfo("test-other", "Other", NavigationId = "test-b")]
    public sealed class OtherPage : Page;
}
