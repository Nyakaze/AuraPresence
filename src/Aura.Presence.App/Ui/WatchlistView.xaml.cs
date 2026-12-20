using System.Windows;
using System.Windows.Controls;

namespace Aura.Presence.App.Ui;

public partial class WatchlistView : UserControl
{
    private ScrollViewer? _scroller;

    public WatchlistView() => InitializeComponent();

    private AuraWindow Owner => (AuraWindow)Window.GetWindow(this)!;

    private static T ItemOf<T>(object sender) => (T)((FrameworkElement)sender).DataContext;

    private void List_Loaded(object sender, RoutedEventArgs e)
    {
        _scroller = (ScrollViewer)List.Template.FindName("Scroller", List);
        _scroller.ScrollToVerticalOffset(((WatchlistPage)DataContext).Offset);
    }

    private void List_Unloaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is WatchlistPage page && _scroller is not null)
            page.Offset = _scroller.VerticalOffset;
    }

    private void Shows_Click(object sender, RoutedEventArgs e) => ItemOf<WatchToolbar>(sender).ShowsHistory = false;

    private void History_Click(object sender, RoutedEventArgs e) => ItemOf<WatchToolbar>(sender).ShowsHistory = true;

    private void Status_Click(object sender, RoutedEventArgs e) =>
        ((WatchlistPage)DataContext).Items.OfType<WatchToolbar>().Single().Choose(ItemOf<StatusOption>(sender).Status);

    private void Dismiss_Click(object sender, RoutedEventArgs e) => App.Current.Watchlist.Dismiss(ItemOf<NoticeCard>(sender).Notice);

    private void PickNotice_Click(object sender, RoutedEventArgs e)
    {
        var notice = ItemOf<NoticeCard>(sender).Notice;
        Owner.OpenShow(notice.Show, notice.SiteId);
    }

    private void Setup_Click(object sender, RoutedEventArgs e) => Owner.OpenPlugin(ItemOf<SetupCard>(sender).PluginId);

    private void OpenShow_Click(object sender, RoutedEventArgs e) =>
        Owner.OpenShow(((FrameworkElement)sender).DataContext is HistoryRow seen ? seen.Show : ItemOf<ShowRow>(sender).Show);

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf<ShowRow>(sender) is { Next: { } next } row)
            App.Current.Watchlist.MarkWatched(row.Show, next);
    }
}
