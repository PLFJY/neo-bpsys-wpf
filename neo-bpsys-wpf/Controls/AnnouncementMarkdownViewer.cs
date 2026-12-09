using Markdig.Syntax.Inlines;
using neo_bpsys_wpf.Core.Helpers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Wpf.Ui.Markdown.Controls;
using Wpf.Ui.Markdown.Renderers;
using Wpf.Ui.Markdown.Renderers.Wpf.Inlines;

namespace neo_bpsys_wpf.Controls;

/// <summary>使用异步远程图片加载的公告 Markdown 控件。</summary>
public sealed class AnnouncementMarkdownViewer : MarkdownViewer
{
    /// <inheritdoc />
    protected override bool RefreshDocument()
    {
        if (Markdown is null)
        {
            Document = null;
            return true;
        }

        var renderer = new AnnouncementRenderer
        {
            TextBrush = TextBrush,
            HeaderBrush = HeaderBrush,
            HyperlinkBrush = HyperlinkBrush,
            HyperlinkInteractive = HyperlinkInteractive
        };
        if (!Wpf.Ui.Markdown.Markdown.TryToFlowDocument(Markdown, out var document, Pipeline ?? DefaultPipeline, renderer))
            return false;

        Document = document;
        return true;
    }

    private sealed class AnnouncementRenderer : WpfRenderer
    {
        protected override void LoadRenderers()
        {
            base.LoadRenderers();
            for (var index = 0; index < ObjectRenderers.Count; index++)
            {
                if (ObjectRenderers[index] is LinkInlineRenderer)
                {
                    ObjectRenderers[index] = new AnnouncementLinkRenderer(this);
                    break;
                }
            }
        }
    }

    private sealed class AnnouncementLinkRenderer(WpfRenderer renderer) : LinkInlineRenderer(renderer)
    {
        protected override void Write(WpfRenderer renderer, LinkInline link)
        {
            var url = link.GetDynamicUrl?.Invoke() ?? link.Url;
            if (!link.IsImage || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                base.Write(renderer, link);
                return;
            }

            var button = new Button
            {
                Content = new AsyncAnnouncementImage(uri),
                Command = Wpf.Ui.Markdown.Commands.Image,
                CommandParameter = url
            };
            renderer.WriteInline(new InlineUIContainer(button));
        }
    }

    private sealed class AsyncAnnouncementImage : Image
    {
        private readonly RemoteImageLoader _loader = new();
        private readonly Uri _uri;

        public AsyncAnnouncementImage(Uri uri)
        {
            _uri = uri;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e) =>
            _loader.TryLoad(_uri.AbsoluteUri, image => Source = image);

        private void OnUnloaded(object sender, RoutedEventArgs e) => _loader.Reset();
    }
}
