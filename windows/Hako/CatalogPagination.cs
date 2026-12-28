using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hako;

internal static class CatalogPagination
{
    public static void Watch(ScrollViewer scroll, FrameworkElement results, Action loadNext)
    {
        void Check()
        {
            if (scroll.IsLoaded && scroll.ViewportHeight > 0 && scroll.ScrollableHeight - scroll.VerticalOffset <= 240)
                loadNext();
        }

        scroll.ViewChanged += (_, _) => Check();
        // Check after layout so a tall window can fetch another page without a first scroll.
        scroll.SizeChanged += (_, _) => scroll.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Check);
        results.SizeChanged += (_, _) => scroll.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Check);
    }
}
