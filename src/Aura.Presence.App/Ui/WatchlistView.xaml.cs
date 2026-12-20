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

    private void List_Scrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource == _scroller && e.VerticalChange > 0 && e.ExtentHeight - e.VerticalOffset < e.ViewportHeight * 3)
            ((WatchlistPage)DataContext).ShowOlder();
    }

    private void List_Unloaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is WatchlistPage page && _scroller is not null)
            page.Offset = _scroller.VerticalOffset;
    }

    private void Shows_Click(object sender, RoutedEventArgs e) => ItemOf<WatchToolbar>(sender).ShowsHistory = false;

    private void History_Click(object sender, RoutedEventArgs e) => ItemOf<WatchToolbar>(sender).ShowsHistory = true;

    private void View_Click(object sender, RoutedEventArgs e) => ItemOf<WatchToolbar>(sender).View = (WatchView)((FrameworkElement)sender).Tag;

    private void Status_Click(object sender, RoutedEventArgs e) =>
        ((WatchlistPage)DataContext).Items.OfType<WatchToolbar>().Single().Choose(ItemOf<StatusOption>(sender).Status);

    private void Dismiss_Click(object sender, RoutedEventArgs e) => ItemOf<NoticeCard>(sender).Notices.ToList().ForEach(App.Current.Watchlist.Dismiss);

    private async void Notice_Click(object sender, RoutedEventArgs e)
    {
        var card = ItemOf<NoticeCard>(sender);

        if (card.Notices is [{ IsFailure: false } missing])
        {
            Owner.OpenShow(missing.Show, missing.SiteId);
            return;
        }

        var owner = Owner;
        card.IsIdle = false;
        await Task.WhenAll(card.Notices.Select(notice => App.Current.Watchlist.RetryAsync(notice.Show, notice.SiteId)));
        card.IsIdle = true;
        owner.ShowNote(App.Current.Watchlist.Notices.Any(notice => notice.IsFailure && notice.SiteId == card.Notices[0].SiteId)
            ? $"{card.SiteName} can’t be reached right now" : $"{card.SiteName} is up to date");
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
