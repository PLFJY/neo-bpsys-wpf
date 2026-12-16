#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Controls.Modern.Scrolling;
using neo_bpsys_wpf.Tests.Infrastructure;
using Xunit;

namespace neo_bpsys_wpf.Tests.Controls;

[Collection(WpfUiCollectionDefinition.Name)]
public class ModernFrameTest
{
    [Fact]
    public void ReentrantNavigationKeepsTheLatestRequest()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var latest = new UserControl();
            var once = false;
            frame.Navigating += (_, _) =>
            {
                if (once) return;
                once = true;
                Assert.True(frame.Navigate(latest));
            };
            Assert.False(frame.Navigate(new UserControl()));
            Assert.Same(latest, frame.CurrentContent);
        });
    }

    [Fact]
    public void NavigateToFrameworkElementUpdatesCurrentContent()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var content = new UserControl();

            Assert.True(frame.Navigate(content, new SuppressNavigationTransitionInfo()));

            Assert.Same(content, frame.CurrentContent);
        });
    }

    [Fact]
    public void NavigateToPageTypeUsesActivatorFallback()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();

            Assert.True(frame.Navigate(typeof(TestPage), null, new SuppressNavigationTransitionInfo()));

            Assert.IsType<TestPage>(frame.CurrentContent);
        });
    }

    [Fact]
    public void NavigateToPageTypeUsesServiceProviderWhenAvailable()
    {
        RunSta(() =>
        {
            var expected = new TestPage();
            var frame = new ModernFrame
            {
                ServiceProvider = new TestServiceProvider(new Dictionary<Type, object>
                {
                    [typeof(TestPage)] = expected
                })
            };

            Assert.True(frame.Navigate(typeof(TestPage), null, new SuppressNavigationTransitionInfo()));

            Assert.Same(expected, frame.CurrentContent);
        });
    }

    [Fact]
    public void SharedPageCannotBeHostedByTwoFramesAtOnceAndCanMoveAfterRelease()
    {
        RunSta(() =>
        {
            var firstFrame = new ModernFrame();
            var secondFrame = new ModernFrame();
            var sharedPage = new TestPage();
            ModernFrameNavigationFailedEventArgs? failure = null;
            secondFrame.NavigationFailed += (_, args) =>
            {
                args.Handled = true;
                failure = args;
            };
            var transition = new SuppressNavigationTransitionInfo();

            Assert.True(firstFrame.Navigate(sharedPage, transition));
            Assert.False(secondFrame.Navigate(sharedPage, transition));
            Assert.IsType<InvalidOperationException>(failure?.Exception);
            Assert.Same(sharedPage, firstFrame.CurrentContent);
            Assert.Null(secondFrame.CurrentContent);
            Assert.Equal(0, secondFrame.BackStackDepth);

            Assert.True(firstFrame.Navigate(new Border(), transition));
            firstFrame.ClearJournal();

            Assert.True(secondFrame.Navigate(sharedPage, transition));
            Assert.Same(sharedPage, secondFrame.CurrentContent);
        });
    }

    [Fact]
    public void TypeNavigationFactoryReceivesSavedParameterWhenDisabledPageReturnsFromHistory()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var createdPages = new List<TestPage>();
            var factoryParameters = new List<object?>();
            var navigations = new List<ModernFrameNavigationEventArgs>();
            frame.NavigationContentFactory = (pageType, parameter) =>
            {
                Assert.Equal(typeof(TestPage), pageType);
                factoryParameters.Add(parameter);
                var page = new TestPage();
                ModernFrame.SetNavigationCacheMode(page, ModernNavigationCacheMode.Disabled);
                createdPages.Add(page);
                return page;
            };
            frame.Navigated += (_, args) => navigations.Add(args);
            var parameter = new object();

            Assert.True(frame.Navigate(typeof(TestPage), parameter, new SuppressNavigationTransitionInfo()));
            var initialPage = Assert.IsType<TestPage>(frame.CurrentContent);
            Assert.True(frame.Navigate(new Border(), new SuppressNavigationTransitionInfo()));
            Assert.True(frame.GoBack());

            Assert.Equal(new object?[] { parameter, parameter }, factoryParameters);
            Assert.Equal(2, createdPages.Count);
            Assert.NotSame(initialPage, frame.CurrentContent);
            Assert.Same(parameter, navigations[^1].Parameter);
            Assert.Equal(ModernFrameNavigationMode.Back, navigations[^1].NavigationMode);
        });
    }

    [Fact]
    public void PageNavigationLifecycleReceivesParametersAndNavigationMode()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var window = CreateHiddenWindow(frame);
            var firstPage = new NavigationAwareTestPage();
            var secondPage = new NavigationAwareTestPage();
            var firstParameter = new object();
            var secondParameter = new object();

            try
            {
                window.Show();
                Assert.True(frame.Navigate(firstPage, firstParameter, new SuppressNavigationTransitionInfo()));
                window.UpdateLayout();
                FlushDispatcher(window.Dispatcher);
                Assert.Equal(ModernFrameNavigationMode.New, firstPage.NavigatedTo!.NavigationMode);
                Assert.Same(firstParameter, firstPage.NavigatedTo.Parameter);

                Assert.True(frame.Navigate(secondPage, secondParameter, new SuppressNavigationTransitionInfo()));
                window.UpdateLayout();
                FlushDispatcher(window.Dispatcher);
                Assert.NotNull(firstPage.NavigatingFrom);
                Assert.NotNull(firstPage.NavigatedFrom);
                Assert.Same(secondPage, firstPage.NavigatedFrom!.Content);
                Assert.Same(secondParameter, firstPage.NavigatedFrom.Parameter);
                Assert.Equal(ModernFrameNavigationMode.New, secondPage.NavigatedTo!.NavigationMode);
                Assert.Same(secondParameter, secondPage.NavigatedTo.Parameter);

                Assert.True(frame.GoBack());
                window.UpdateLayout();
                FlushDispatcher(window.Dispatcher);
                Assert.Equal(ModernFrameNavigationMode.Back, firstPage.NavigatedTo!.NavigationMode);
                Assert.Same(firstParameter, firstPage.NavigatedTo.Parameter);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void EnabledPageCacheReusesInstancesAndEvictsLeastRecentlyUsedPage()
    {
        RunSta(() =>
        {
            TestEnabledPage.InstancesCreated = 0;
            TestSecondEnabledPage.InstancesCreated = 0;
            var frame = new ModernFrame { CacheSize = 1 };
            var transition = new SuppressNavigationTransitionInfo();

            frame.Navigate(typeof(TestEnabledPage), null, transition);
            var firstPage = frame.CurrentContent;
            frame.ClearJournal();
            frame.Navigate(typeof(TestSecondEnabledPage), null, transition);
            frame.ClearJournal();
            frame.Navigate(typeof(TestEnabledPage), null, transition);

            Assert.NotSame(firstPage, frame.CurrentContent);
            Assert.Equal(2, TestEnabledPage.InstancesCreated);
            Assert.Equal(1, TestSecondEnabledPage.InstancesCreated);
        });
    }

    [Fact]
    public void RequiredPageCacheIgnoresTransientCacheSize()
    {
        RunSta(() =>
        {
            TestRequiredCachePage.InstancesCreated = 0;
            var frame = new ModernFrame { CacheSize = 0 };
            var transition = new SuppressNavigationTransitionInfo();

            frame.Navigate(typeof(TestRequiredCachePage), null, transition);
            var firstPage = frame.CurrentContent;
            frame.ClearJournal();
            frame.Navigate(typeof(TestRequiredCachePage), null, transition);

            Assert.Same(firstPage, frame.CurrentContent);
            Assert.Equal(1, TestRequiredCachePage.InstancesCreated);
        });
    }

    [Fact]
    public void ExplicitDisabledPageModeRecreatesPageWhenRestoringHistory()
    {
        RunSta(() =>
        {
            TestDisabledCachePage.InstancesCreated = 0;
            var frame = new ModernFrame();
            var transition = new SuppressNavigationTransitionInfo();

            frame.Navigate(typeof(TestDisabledCachePage), null, transition);
            var firstPage = frame.CurrentContent;
            frame.Navigate(new Border(), transition);

            Assert.True(frame.GoBack());
            Assert.NotSame(firstPage, frame.CurrentContent);
            Assert.Equal(2, TestDisabledCachePage.InstancesCreated);
        });
    }

    [Fact]
    public void UnconfiguredTypedPageKeepsLegacyHistoryInstance()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var transition = new SuppressNavigationTransitionInfo();

            frame.Navigate(typeof(TestPage), null, transition);
            var originalPage = frame.CurrentContent;
            frame.Navigate(new Border(), transition);

            Assert.True(frame.GoBack());
            Assert.Same(originalPage, frame.CurrentContent);
        });
    }

    [Fact]
    public void GoBackReturnsFalseWhenJournalIsEmpty()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();

            Assert.False(frame.GoBack());
            Assert.False(frame.CanGoBack);
        });
    }

    [Fact]
    public void GoBackNavigatesToPreviousContent()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var first = new Border();
            var second = new Button();

            frame.Navigate(first, new SuppressNavigationTransitionInfo());
            frame.Navigate(second, new SuppressNavigationTransitionInfo());

            Assert.True(frame.CanGoBack);
            Assert.True(frame.GoBack());

            Assert.Same(first, frame.CurrentContent);
            Assert.False(frame.CanGoBack);
        });
    }

    [Fact]
    public void GoForwardRestoresForwardHistoryAndNewNavigationClearsIt()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var first = new Border();
            var second = new Button();
            var third = new TextBlock();
            var transition = new SuppressNavigationTransitionInfo();

            frame.Navigate(first, transition);
            frame.Navigate(second, transition);
            Assert.True(frame.GoBack());
            Assert.True(frame.CanGoForward);
            Assert.Same(first, frame.CurrentContent);

            Assert.True(frame.GoForward());
            Assert.Same(second, frame.CurrentContent);
            Assert.True(frame.CanGoBack);
            Assert.False(frame.CanGoForward);

            Assert.True(frame.GoBack());
            frame.Navigate(third, transition);
            Assert.False(frame.CanGoForward);
        });
    }

    [Fact]
    public void CancelledBackNavigationPreservesBothStacks()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var first = new Border();
            var second = new Button();
            var transition = new SuppressNavigationTransitionInfo();
            frame.Navigate(first, transition);
            frame.Navigate(second, transition);
            frame.Navigating += (_, args) => args.Cancel = args.NavigationMode == ModernFrameNavigationMode.Back;

            Assert.False(frame.GoBack());
            Assert.Same(second, frame.CurrentContent);
            Assert.True(frame.CanGoBack);
            Assert.False(frame.CanGoForward);
        });
    }

    [Fact]
    public void BackAndForwardRestoreEachEntryNavigationParameter()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var first = new Border();
            var second = new Button();
            var firstParameter = new object();
            var secondParameter = new object();
            ModernFrameNavigationEventArgs? lastNavigation = null;
            var transition = new SuppressNavigationTransitionInfo();
            frame.Navigated += (_, args) => lastNavigation = args;

            frame.Navigate(first, firstParameter, transition);
            frame.Navigate(second, secondParameter, transition);
            Assert.True(frame.GoBack());
            Assert.Same(firstParameter, lastNavigation!.Parameter);

            Assert.True(frame.GoForward());
            Assert.Same(secondParameter, lastNavigation!.Parameter);
        });
    }

    [Fact]
    public void ClearJournalClearsBackHistory()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            frame.Navigate(new Border(), new SuppressNavigationTransitionInfo());
            frame.Navigate(new Button(), new SuppressNavigationTransitionInfo());

            frame.ClearJournal();

            Assert.False(frame.CanGoBack);
            Assert.False(frame.GoBack());
        });
    }

    [Fact]
    public void SuppressTransitionSwapsContentImmediately()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var first = new Border();
            var second = new Button();

            frame.Navigate(first, new SuppressNavigationTransitionInfo());
            frame.Navigate(second, new SuppressNavigationTransitionInfo());

            Assert.Same(second, frame.CurrentContent);
            Assert.Null(first.Parent);
        });
    }

    [Fact]
    public void SupersedingPendingNavigationRaisesNavigationStopped()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            var first = new Border();
            var second = new Button();
            var stopped = 0;
            frame.NavigationStopped += (_, args) =>
            {
                stopped++;
                Assert.Same(first, args.Content);
            };

            frame.Navigate(first, new SuppressNavigationTransitionInfo());
            frame.Navigate(second, new SuppressNavigationTransitionInfo());

            Assert.Equal(1, stopped);
            Assert.Same(second, frame.CurrentContent);
        });
    }

    [Fact]
    public void NavigationFailureCanBeHandledByHost()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame();
            Exception? observedException = null;
            frame.NavigationFailed += (_, args) =>
            {
                observedException = args.Exception;
                args.Handled = true;
            };

            var succeeded = frame.Navigate((Func<FrameworkElement>)(() => throw new InvalidOperationException("factory failed")));

            Assert.False(succeeded);
            Assert.IsType<InvalidOperationException>(observedException);
            Assert.Null(frame.CurrentContent);
        });
    }

    [Fact]
    public void RapidNavigationDoesNotThrow()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame
            {
                TransitionDuration = TimeSpan.FromMilliseconds(500)
            };

            frame.Navigate(new Border(), new EntranceNavigationTransitionInfo());
            frame.Navigate(new Button(), new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });
            frame.Navigate(new TextBlock(), new SuppressNavigationTransitionInfo());

            Assert.IsType<TextBlock>(frame.CurrentContent);
        });
    }

    [Fact]
    public void NavigateResetsContentScrollHostVerticalOffset()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame
            {
                Width = 120,
                Height = 120,
                TransitionDuration = TimeSpan.Zero
            };
            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                frame.Navigate(new TallContent(), new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                frame.ContentScrollHost.ApplyTemplate();
                frame.ContentScrollHost.UpdateLayout();
                frame.ContentScrollHost.ScrollToVerticalOffset(160);
                frame.ContentScrollHost.UpdateLayout();
                Assert.True(frame.ContentScrollHost.VerticalOffset > 0);
                frame.Navigate(new TallContent(), new SuppressNavigationTransitionInfo());
                window.UpdateLayout();

                Assert.Equal(0D, frame.ContentScrollHost.VerticalOffset);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void NavigateCancelsPendingContentScrollHostVerticalAnimation()
    {
        RunSta(() =>
        {
            if (RenderCapability.Tier == 0 || !SystemParameters.ClientAreaAnimation)
            {
                Assert.Skip("Requires WPF rendering acceleration and enabled client-area animations.");
            }

            var frame = new ModernFrame
            {
                Width = 120,
                Height = 120,
                TransitionDuration = TimeSpan.Zero
            };
            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                frame.Navigate(new TallContent(), new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                frame.ContentScrollHost.ApplyTemplate();
                frame.ContentScrollHost.UpdateLayout();

                ScrollAnimationHelper.SmoothScrollToVerticalOffset(
                    frame.ContentScrollHost,
                    260,
                    TimeSpan.FromSeconds(10));
                Assert.True(ScrollAnimationHelper.IsVerticalAnimationActive(frame.ContentScrollHost));

                frame.Navigate(new TallContent(), new SuppressNavigationTransitionInfo());
                window.UpdateLayout();

                Assert.False(ScrollAnimationHelper.IsVerticalAnimationActive(frame.ContentScrollHost));
                Assert.Equal(0D, frame.ContentScrollHost.VerticalOffset);
            }
            finally
            {
                ScrollAnimationHelper.CancelVerticalAnimation(frame.ContentScrollHost);
                window.Close();
            }
        });
    }

    [Fact]
    public void GoBackRestoresThePageSpecificContentScrollHostOffset()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame
            {
                Width = 120,
                Height = 120,
                TransitionDuration = TimeSpan.Zero,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                var firstPage = new TallContent { Width = 900 };
                frame.Navigate(firstPage, new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                frame.ContentScrollHost.ApplyTemplate();
                frame.ContentScrollHost.UpdateLayout();
                Assert.Equal(ScrollBarVisibility.Auto, frame.ContentScrollHost.HorizontalScrollBarVisibility);
                frame.ContentScrollHost.ScrollToVerticalOffset(160);
                frame.ContentScrollHost.ScrollToHorizontalOffset(240);
                frame.ContentScrollHost.UpdateLayout();
                Assert.True(frame.ContentScrollHost.VerticalOffset > 0);
                Assert.True(frame.ContentScrollHost.HorizontalOffset > 0);

                frame.Navigate(new TallContent { Width = 900 }, new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                Assert.Equal(0D, frame.ContentScrollHost.VerticalOffset);
                Assert.Equal(0D, frame.ContentScrollHost.HorizontalOffset);
                frame.ContentScrollHost.ScrollToVerticalOffset(80);
                frame.ContentScrollHost.ScrollToHorizontalOffset(80);
                frame.ContentScrollHost.UpdateLayout();
                Assert.Equal(80D, frame.ContentScrollHost.VerticalOffset);
                Assert.Equal(80D, frame.ContentScrollHost.HorizontalOffset);

                Assert.True(frame.GoBack());
                FlushDispatcher(frame.Dispatcher);
                window.UpdateLayout();

                Assert.Equal(160D, frame.ContentScrollHost.VerticalOffset);
                Assert.Equal(240D, frame.ContentScrollHost.HorizontalOffset);

                Assert.True(frame.GoForward());
                FlushDispatcher(frame.Dispatcher);
                window.UpdateLayout();

                Assert.Equal(80D, frame.ContentScrollHost.VerticalOffset);
                Assert.Equal(80D, frame.ContentScrollHost.HorizontalOffset);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GoBackRestoresFocusWithinAReusedPageInstance()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame { TransitionDuration = TimeSpan.Zero };
            var button = new Button { Content = "Focus target" };
            var firstPage = new Border { Child = button };
            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                frame.Navigate(firstPage, new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                Assert.True(button.Focus());

                frame.Navigate(new Border(), new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                Assert.True(frame.GoBack());
                window.UpdateLayout();
                FlushDispatcher(frame.Dispatcher);

                Assert.Same(button, Keyboard.FocusedElement);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void NavigateResetsContentScrollHostBeforeNavigatedEvent()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame
            {
                Width = 120,
                Height = 120,
                TransitionDuration = TimeSpan.Zero
            };
            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                frame.Navigate(new TallContent(), new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                frame.ContentScrollHost.ApplyTemplate();
                frame.ContentScrollHost.UpdateLayout();
                frame.ContentScrollHost.ScrollToVerticalOffset(160);
                frame.ContentScrollHost.UpdateLayout();
                Assert.True(frame.ContentScrollHost.VerticalOffset > 0);

                double? offsetDuringNavigated = null;
                frame.Navigated += (_, _) => offsetDuringNavigated = frame.ContentScrollHost.VerticalOffset;

                frame.Navigate(new TallContent(), new SuppressNavigationTransitionInfo());

                Assert.Equal(0D, offsetDuringNavigated);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void GuidanceStyleScrollCanOverrideNavigationReset()
    {
        RunSta(() =>
        {
            var frame = new ModernFrame
            {
                Width = 120,
                Height = 120,
                TransitionDuration = TimeSpan.Zero
            };
            var content = new TallContent(spacerBeforeTarget: 260);
            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                frame.Navigate(new TallContent(), new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                frame.ContentScrollHost.ApplyTemplate();
                frame.ContentScrollHost.UpdateLayout();
                frame.ContentScrollHost.ScrollToVerticalOffset(160);
                frame.ContentScrollHost.UpdateLayout();
                Assert.True(frame.ContentScrollHost.VerticalOffset > 0);

                frame.Navigated += (_, _) =>
                {
                    frame.Dispatcher.BeginInvoke(
                        () => GuidanceScrollHelper.ScrollElementIntoView(content.Target, topMargin: 0, animated: false),
                        DispatcherPriority.ContextIdle);
                };

                frame.Navigate(content, new SuppressNavigationTransitionInfo());
                FlushDispatcher(window.Dispatcher);
                window.UpdateLayout();

                Assert.True(frame.ContentScrollHost.VerticalOffset > 0);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void AnimatedNavigateResetsContentScrollHostWhileNewHostIsHiddenBeforeEnterStarts()
    {
        RunSta(() =>
        {
            if (RenderCapability.Tier == 0 || !SystemParameters.ClientAreaAnimation)
            {
                Assert.Skip("Requires WPF rendering acceleration and enabled client-area animations.");
            }

            var frame = new ModernFrame
            {
                Width = 120,
                Height = 120,
                TransitionDuration = TimeSpan.FromMilliseconds(200)
            };
            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                frame.Navigate(new TallContent(), new SuppressNavigationTransitionInfo());
                window.UpdateLayout();
                frame.ContentScrollHost.ApplyTemplate();
                frame.ContentScrollHost.UpdateLayout();
                frame.ContentScrollHost.ScrollToVerticalOffset(160);
                frame.ContentScrollHost.UpdateLayout();
                Assert.True(frame.ContentScrollHost.VerticalOffset > 0);

                double? offsetDuringNavigated = null;
                frame.Navigated += (_, _) =>
                {
                    offsetDuringNavigated = frame.ContentScrollHost.VerticalOffset;
                };

                frame.Navigate(new TallContent(), new EntranceNavigationTransitionInfo());

                Assert.Equal(0D, offsetDuringNavigated);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void HostedContentInheritsFrameDataContext()
    {
        RunSta(() =>
        {
            var expectedDataContext = new object();
            var content = new Border();
            var frame = new ModernFrame
            {
                DataContext = expectedDataContext
            };

            frame.Navigate(content, new SuppressNavigationTransitionInfo());

            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                window.UpdateLayout();

                Assert.Same(expectedDataContext, content.DataContext);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void HostedContentCanResolveParentResources()
    {
        RunSta(() =>
        {
            var content = new Border();
            var frame = new ModernFrame();
            frame.Resources["ModernFrameTestResource"] = "resource-value";
            frame.Navigate(content, new SuppressNavigationTransitionInfo());

            var window = CreateHiddenWindow(frame);

            try
            {
                window.Show();
                window.UpdateLayout();

                Assert.Equal("resource-value", content.FindResource("ModernFrameTestResource"));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void AnimatedTransitionCompletionRestoresActiveHostWithoutClearingIdentityTransform()
    {
        RunSta(() =>
        {
            if (RenderCapability.Tier == 0 || !SystemParameters.ClientAreaAnimation)
            {
                Assert.Skip("Requires WPF rendering acceleration and enabled client-area animations.");
            }

            var first = new Border();
            var second = new TextBlock();
            var frame = new ModernFrame
            {
                Width = 120,
                Height = 120,
                TransitionDuration = TimeSpan.FromMilliseconds(30)
            };
            frame.Navigate(first, new SuppressNavigationTransitionInfo());

            var window = CreateHiddenWindow(frame);
            try
            {
                window.Show();
                window.UpdateLayout();

                frame.Navigate(second, new EntranceNavigationTransitionInfo());
                PumpDispatcher(window.Dispatcher, TimeSpan.FromMilliseconds(160));
                window.UpdateLayout();

                Assert.DoesNotContain(
                    FindVisualDescendants<ContentPresenter>(frame),
                    p => ReferenceEquals(p.Content, first));

                Assert.Same(second, frame.CurrentContent);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private sealed class NavigationAwareTestPage : Page, IModernFrameNavigationAware
    {
        public ModernFrameNavigatingEventArgs? NavigatingFrom { get; private set; }
        public ModernFrameNavigationEventArgs? NavigatedFrom { get; private set; }
        public ModernFrameNavigationEventArgs? NavigatedTo { get; private set; }

        public void OnNavigatingFrom(ModernFrameNavigatingEventArgs args) => NavigatingFrom = args;

        public void OnNavigatedFrom(ModernFrameNavigationEventArgs args) => NavigatedFrom = args;

        public void OnNavigatedTo(ModernFrameNavigationEventArgs args) => NavigatedTo = args;
    }

    public sealed class TestPage : Page
    {
    }

    public sealed class TestEnabledPage : Page
    {
        public TestEnabledPage()
        {
            InstancesCreated++;
            ModernFrame.SetNavigationCacheMode(this, ModernNavigationCacheMode.Enabled);
        }

        public static int InstancesCreated { get; set; }
    }

    public sealed class TestSecondEnabledPage : Page
    {
        public TestSecondEnabledPage()
        {
            InstancesCreated++;
            ModernFrame.SetNavigationCacheMode(this, ModernNavigationCacheMode.Enabled);
        }

        public static int InstancesCreated { get; set; }
    }

    public sealed class TestRequiredCachePage : Page
    {
        public TestRequiredCachePage()
        {
            InstancesCreated++;
            ModernFrame.SetNavigationCacheMode(this, ModernNavigationCacheMode.Required);
        }

        public static int InstancesCreated { get; set; }
    }

    public sealed class TestDisabledCachePage : Page
    {
        public TestDisabledCachePage()
        {
            InstancesCreated++;
            ModernFrame.SetNavigationCacheMode(this, ModernNavigationCacheMode.Disabled);
        }

        public static int InstancesCreated { get; set; }
    }

    public sealed class TestPageWithTarget : Page
    {
        public TestPageWithTarget()
        {
            Target = new Button();
            Content = new Grid
            {
                Children = { Target }
            };
        }

        public Button Target { get; }
    }

    private sealed class TallContent : Border
    {
        public TallContent(double spacerBeforeTarget = 0)
        {
            Height = 560;
            Width = 100;
            Target = new Button
            {
                Height = 32,
                Content = "Target"
            };

            Child = new StackPanel
            {
                Children =
                {
                    new Border { Height = spacerBeforeTarget },
                    Target,
                    new Border { Height = 520 }
                }
            };
        }

        public Button Target { get; }
    }

    private sealed class SelfScrollContent : StackPanel
    {
        public SelfScrollContent()
        {
            InnerScrollViewer = new ScrollViewer
            {
                Width = 100,
                Height = 80,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Border { Height = 520, Width = 100 }
            };

            Children.Add(InnerScrollViewer);
            ModernScroll.SetOwnership(this, ModernScrollOwnership.Self);
        }

        public ScrollViewer InnerScrollViewer { get; }
    }

    private sealed class TestServiceProvider : IServiceProvider
    {
        private readonly IReadOnlyDictionary<Type, object> _services;

        public TestServiceProvider(IReadOnlyDictionary<Type, object> services)
        {
            _services = services;
        }

        public object? GetService(Type serviceType)
        {
            return _services.TryGetValue(serviceType, out var service) ? service : null;
        }
    }

    private static Window CreateHiddenWindow(UIElement content)
    {
        return new Window
        {
            Width = 120,
            Height = 120,
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
            Content = content
        };
    }

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        root.Dispatcher.Invoke(() => root.GetValue(FrameworkElement.TagProperty));
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);

        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var descendant in FindVisualDescendants<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static bool IsVisualDescendantOf(DependencyObject descendant, DependencyObject ancestor)
    {
        var current = descendant;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static void PumpDispatcher(Dispatcher dispatcher, TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = duration
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void FlushDispatcher(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        var completed = false;
        var timedOut = false;
        var timer = new DispatcherTimer(DispatcherPriority.Send, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };

        EventHandler onTimeout = (_, _) =>
        {
            timedOut = true;
            timer.Stop();
            frame.Continue = false;
        };

        timer.Tick += onTimeout;
        timer.Start();
        dispatcher.BeginInvoke(() =>
        {
            completed = true;
            frame.Continue = false;
        }, DispatcherPriority.ApplicationIdle);

        Dispatcher.PushFrame(frame);
        timer.Tick -= onTimeout;
        timer.Stop();

        if (!completed || timedOut)
        {
            throw new TimeoutException("Dispatcher did not reach ApplicationIdle within 2 seconds.");
        }
    }

    private static void RunSta(Action action)
    {
        WpfTestThread.Run(action);
    }
}
