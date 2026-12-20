using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Aura.Presence.App.Ui;

public partial class ShowView : UserControl
{
    public ShowView() => InitializeComponent();

    private AuraWindow Owner => (AuraWindow)Window.GetWindow(this)!;

    private ShowPage Shown => (ShowPage)DataContext;

    private static T ItemOf<T>(object sender) => (T)((FrameworkElement)sender).DataContext;

    private void Back_Click(object sender, RoutedEventArgs e) => Owner.OpenWatchlist();

    private void Status_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf<StatusOption>(sender).Status is var status && status != Shown.Show.Status)
            App.Current.Watchlist.SetStatus(Shown.Show, status);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (Shown.Head.Next is { } next)
            App.Current.Watchlist.MarkWatched(Shown.Show, next);
    }

    private void UpTo_Click(object sender, RoutedEventArgs e) => App.Current.Watchlist.MarkWatched(Shown.Show, ItemOf<EpisodeLine>(sender).Episode);

    private void OpenSite_Click(object sender, RoutedEventArgs e)
    {
        if (ItemOf<SiteLine>(sender).Entry?.Url is { Scheme: "https" or "http" } url)
            App.OpenFolder(url.AbsoluteUri);
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        var line = ItemOf<SiteLine>(sender);
        line.IsPicking = !line.IsPicking;
    }

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        var result = ItemOf<SearchResult>(sender);
        Shown.Sites.Single(site => site.Results.Contains(result)).Pick(result);
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        var owner = Owner;
        owner.ShowNote(await ItemOf<SiteLine>(sender).RetryAsync());
    }

    private void Search_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } box)
            Dispatcher.InvokeAsync(() =>
            {
                box.Focus();
                box.SelectAll();
            }, DispatcherPriority.Input);
    }
}
