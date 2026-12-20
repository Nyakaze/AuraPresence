using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Aura.Presence.App.Arbitration;
using Aura.Presence.App.Output;
using Aura.Presence.App.Plugins;
using Aura.Presence.App.Recap;
using Aura.Presence.App.Tray;
using Aura.Presence.App.Ui;
using Aura.Presence.App.Watchlist;
using Aura.Presence.Sdk;
using Aura.Presence.Services.AniList;
using Aura.Presence.Services.Cinemeta;
using Crovus.RichPresence;
using Microsoft.Win32.SafeHandles;

namespace Aura.Presence.App;

public partial class App : Application
{
    private static readonly string InstanceName = $@"Local\AuraPresence{AppPaths.InstanceSuffix}.SingleInstance";
    private static readonly string OpenSignalName = $@"Local\AuraPresence{AppPaths.InstanceSuffix}.Open";
    private const int TooltipLimit = 127;
    private const string OneAtATimeSetting = "oneActivityAtATime";
    private const string HiddenGamesSetting = "hiddenWhileWatching";
    private const string HiddenGamesNote = "Games that Discord shows by itself also need Equicord: turn on IgnoreActivities and its " +
                                           "option to ignore Competing. Without it, people see \"Competing in\" and the game's name.";
    private const string AutoUpdateSetting = "autoUpdate";
    private const string SeasonOnTopSetting = "seasonOnTop";
    private const string WatchViewSetting = "watchView";
    private const string SaveRecapSetting = "saveRecap";
    private const string RecapNotifiedSetting = "recapNotified";
    private const string RecapNoteSeenSetting = "recapNoteSeen";

    private readonly AppLog _log = AppLog.For("App");
    private Mutex? _instance;
    private EventWaitHandle? _openSignal;
    private RegisteredWaitHandle? _openWait;
    private TrayIcon? _tray;
    private AuraWindow? _window;
    private JsonSettings _settings = null!;
    private int _refreshQueued;
    private int _catalogRun;
    private readonly HashSet<string> _triedUpdates = [];
    private Native.WinEventProc? _foregroundChanged;
    private readonly Dictionary<int, RunningGame> _games = [];
    private HashSet<string> _hiddenGames = [];
    private readonly DiscordGames _discordGames = new();

    public static new App Current => (App)Application.Current;

    public ActivityArbiter Arbiter { get; private set; } = null!;

    public IPresenceOutput Output { get; private set; } = null!;

    public PluginHost Host { get; private set; } = null!;

    public WatchlistService Watchlist { get; private set; } = null!;

    public RecapRecorder Recap { get; private set; } = null!;

    public bool ShowsRecapNote => !_settings.Get(RecapNoteSeenSetting, false);

    public Marketplace Market { get; private set; } = null!;

    public IReadOnlyList<RepoResult> Repos { get; private set; } = [];

    public IReadOnlyList<CatalogEntry> Catalog { get; private set; } = [];

    public bool CatalogLoading { get; private set; }

    public AppRelease? AppUpdate { get; private set; }

    public bool AppUpdating { get; private set; }

    public string? AppUpdateError { get; private set; }

    public static void OpenFolder(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public string NameOf(string sourceId) => Host.Plugins.FirstOrDefault(plugin => plugin.Id == sourceId)?.Plugin.DisplayName ?? sourceId;

    public void OpenWindow()
    {
        if (_window is null)
        {
            _window = new AuraWindow();
            _window.Closed += (_, _) => _window = null;
            _window.Show();
        }

        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;

        _window.Activate();
    }

    private void OpenWatchlist()
    {
        OpenWindow();
        _window!.OpenWatchlist();
    }

    public void TogglePin(string sourceId)
    {
        Arbiter.Pin(Arbiter.PinnedSourceId == sourceId ? null : sourceId);
        QueueRefresh();
    }

    public async Task ApplySettingAsync<T>(LoadedPlugin loaded, string key, T value)
    {
        loaded.Context.Settings.Set(key, value);
        await Host.RestartAsync(loaded);
        QueueRefresh();
    }

    public CatalogEntry? UpdateFor(LoadedPlugin loaded) =>
        loaded.Manifest is { } manifest ? Marketplace.UpdateFor(manifest, Catalog) : null;

    public async Task RefreshCatalogAsync()
    {
        var run = ++_catalogRun;
        CatalogLoading = true;
        QueueRefresh();

        try
        {
            var repos = await Market.FetchAsync();

            if (run == _catalogRun)
            {
                Repos = repos;
                Catalog = Marketplace.Merge(repos);
                Dispatcher.Invoke(RefreshManifests);
            }
        }
        finally
        {
            if (run == _catalogRun)
            {
                CatalogLoading = false;
                QueueRefresh();
            }
        }
    }

    public bool CheckingForUpdates { get; private set; }

    public DateTime? CheckedForUpdatesAt { get; private set; }

    public bool AutoUpdate => _settings.Get(AutoUpdateSetting, true);

    public string? WatchProblem { get; private set; }

    public bool SeasonOnTop
    {
        get => _settings.Get(SeasonOnTopSetting, false);
        set
        {
            if (value != SeasonOnTop)
                _settings.Set(SeasonOnTopSetting, value);
        }
    }

    public WatchView WatchView
    {
        get => _settings.Get(WatchViewSetting, WatchView.Covers);
        set
        {
            if (value != WatchView)
                _settings.Set(WatchViewSetting, value);
        }
    }

    public async Task CheckForUpdatesAsync()
    {
        if (CheckingForUpdates)
            return;

        CheckingForUpdates = true;
        QueueRefresh();

        try
        {
            await Task.WhenAll(RefreshCatalogAsync(), CheckAppUpdateAsync(), Task.Delay(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            CheckingForUpdates = false;
            CheckedForUpdatesAt = DateTime.Now;
            QueueRefresh();
        }

        if (AutoUpdate && _window is null)
            await InstallUpdatesAsync();
    }

    private async Task InstallUpdatesAsync()
    {
        var updates = Host.Plugins.Select(plugin => plugin.Manifest is { } manifest ? Marketplace.AutoUpdateFor(manifest, Catalog) : null)
            .OfType<CatalogEntry>().ToList();

        foreach (var update in updates)
        {
            if (!_triedUpdates.Add($"{update.Manifest.InternalName} {update.Manifest.Version}"))
                continue;

            try
            {
                await InstallAsync(update);
            }
            catch (Exception exception) when (CatalogItem.IsExpected(exception))
            {
                _log.Error($"Updating '{update.Manifest.InternalName}' to {update.Manifest.Version} automatically failed; it waits for a click.", exception);
            }
        }

        if (_window is null && AppUpdate is { } release && _triedUpdates.Add($"Aura {release.Version}"))
            await UpdateAuraAsync();
    }

    public async Task CheckAppUpdateAsync()
    {
        try
        {
            AppUpdate = await AppUpdater.CheckAsync();

            if (AppUpdate is not null)
                _log.Info($"Aura {AppUpdate.Version} is available (running {AppUpdater.Current}).");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException)
        {
            _log.Warn($"Checking for an Aura update failed: {exception.Message}");
        }

        QueueRefresh();
    }

    public async Task UpdateAuraAsync()
    {
        if (AppUpdate is not { } release || AppUpdating)
            return;

        AppUpdating = true;
        AppUpdateError = null;
        QueueRefresh();

        try
        {
            await AppUpdater.DownloadAndApplyAsync(release);
            await ExitAsync(restart: true);
        }
        catch (Exception exception) when (CatalogItem.IsExpected(exception))
        {
            _log.Error($"Updating Aura to {release.Version} failed.", exception);
            AppUpdateError = Marketplace.Describe(exception);
            AppUpdating = false;
            QueueRefresh();
        }
    }

    public async Task InstallAsync(CatalogEntry entry)
    {
        var name = entry.Manifest.InternalName;
        var zip = await Marketplace.DownloadAsync(entry.Manifest);
        var folder = await Task.Run(() => PluginStore.Install(zip, entry.Manifest with { InstalledFrom = entry.Repo.MetaUrl }, AppPaths.Plugins));
        var previous = Host.Plugins.Where(plugin => string.Equals(plugin.Manifest?.InternalName, name, StringComparison.OrdinalIgnoreCase)).ToList();

        await Host.RemoveAsync(previous);
        await Host.AddAsync(PluginLoader.Load(Path.Combine(folder, name + ".dll")));
        _log.Info($"Installed '{name}' {entry.Manifest.Version} from '{entry.Repo.MetaUrl}'.");
        QueueRefresh();
    }

    public async Task UninstallAsync(LoadedPlugin loaded)
    {
        if (loaded.Manifest is null || loaded.Folder is null)
            return;

        await Host.RemoveAsync(Host.Plugins.Where(plugin => plugin.Folder == loaded.Folder).ToList());
        PluginStore.ScheduleDeletion(loaded.Folder);
        _log.Info($"Uninstalled '{loaded.Manifest.InternalName}'; its files go when Aura next starts.");
        QueueRefresh();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        _instance = new Mutex(true, InstanceName, out var first);

        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(OpenSignalName, out var signal))
            {
                Native.AllowSetForegroundWindow(Native.AllowAnyProcess);
                signal.Set();
                signal.Dispose();
            }

            Shutdown();
            return;
        }

        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            _log.Error("Unhandled error on the UI thread.", args.Exception);
            args.Handled = true;
        };

        _settings = new JsonSettings(AppPaths.SettingsFile);
        Arbiter = new ActivityArbiter(DiscordPresenceOutput.SlotOf);
        Arbiter.SetOneAtATime(_settings.Get(OneAtATimeSetting, false));
        _hiddenGames = new(_settings.Get<string[]>(HiddenGamesSetting, []), StringComparer.OrdinalIgnoreCase);
        Output = new DiscordPresenceOutput();
        Watchlist = new WatchlistService(new WatchStore(AppPaths.DataRoot), new AirDates(new AniListClient(), new CinemetaClient()));
        Host = new PluginHost(Arbiter, _settings, Watchlist);
        Market = new Marketplace(_settings);
        Recap = new RecapRecorder(new RecapStore(Path.Combine(AppPaths.DataRoot, "recap"))) { Enabled = _settings.Get(SaveRecapSetting, true) };
        Host.SubscribeMedia(Recap.SeeAsync);
        Arbiter.CardChanged += (sourceId, card) => Recap.Card(sourceId, NameOf(sourceId), card);

        _openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, OpenSignalName);
        _openWait = ThreadPool.RegisterWaitForSingleObject(_openSignal, (_, _) => Dispatcher.InvokeAsync(OpenWindow),
            null, Timeout.Infinite, false);

        _tray = new TrayIcon();
        _tray.Activated += OpenWindow;
        _tray.MenuRequested += ShowTrayMenu;

        Arbiter.ShownChanged += shown =>
        {
            Output.Show(shown);
            Dispatcher.InvokeAsync(HideGames);
            QueueRefresh();
        };
        Output.StatusChanged += status =>
        {
            if (!status.Healthy)
                _log.Warn(status.Summary);

            QueueRefresh();
        };
        Host.Changed += QueueRefresh;
        Watchlist.Changed += QueueRefresh;
        Host.Changed += UpdateGameRules;
        BrowserBridge.Shared.Changed += QueueRefresh;

        NotifyAboutRecap();
        _ = Task.Run(Recap.Start);
        _ = StartPluginsAsync();
        _ = Task.Run(() => AppUpdater.RemoveOldFiles(AppContext.BaseDirectory));

        if (AppPaths.IsDevBuild)
            OpenWindow();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        Recap?.Save();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Recap?.Dispose();
        _openWait?.Unregister(null);
        _openSignal?.Dispose();
        _tray?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private async Task StartPluginsAsync()
    {
        _log.Info($"Aura started (API {PluginStore.ApiVersion.ToString(2)}).");
        await Host.StartAsync(PluginLoader.LoadAll(AppPaths.DevPlugins, AppPaths.Plugins));
        Dispatcher.Invoke(WatchForeground);

        using var hourly = new PeriodicTimer(TimeSpan.FromHours(1));
        var hours = 0;

        do
        {
            if (hours++ % 24 == 0)
                await LoadGamesAsync();

            await CheckForUpdatesAsync();
        }
        while (await hourly.WaitForNextTickAsync());
    }

    private async Task LoadGamesAsync()
    {
        try
        {
            _discordGames.Detectable = await DetectableGames.FetchAsync();
            _log.Info($"Loaded {_discordGames.Detectable.Count} game executables that Discord detects.");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.Warn($"Could not load the games Discord detects: {exception.Message}");

            if (_discordGames.Detectable is null)
                _ = RetryGamesAsync();
        }

        Dispatcher.Invoke(FindGames);
    }

    private async Task RetryGamesAsync()
    {
        await Task.Delay(TimeSpan.FromMinutes(5));
        await LoadGamesAsync();
    }

    private void FindGames()
    {
        _discordGames.Refresh();

        foreach (var process in Process.GetProcesses())
        {
            using (process)
                WatchGame(process.Id, PluginOf(process.ProcessName));
        }

        OnForeground(Native.GetForegroundWindow());
    }

    private void RefreshManifests()
    {
        var refreshed = false;

        foreach (var plugin in Host.Plugins)
        {
            if (plugin is not { Folder: { } folder, Manifest: { } manifest } || Marketplace.Refreshed(manifest, Catalog) is not { } latest)
                continue;

            plugin.Manifest = latest;
            refreshed = true;

            try
            {
                PluginStore.Write(folder, latest);
                _log.Info($"Updated the details of '{manifest.InternalName}' {manifest.Version} from its repo.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Couldn't save the details of '{manifest.InternalName}': {exception.Message}");
            }
        }

        if (!refreshed)
            return;

        UpdateGameRules();
        QueueRefresh();
    }

    private void UpdateGameRules()
    {
        Arbiter.SetSteppingAside(Host.Plugins.Where(plugin => plugin.StepsAside).Select(plugin => plugin.Id));
        Arbiter.SetHiddenWhileWatching(Host.Plugins.Where(plugin => _hiddenGames.Contains(plugin.Plugin.DisplayName)).Select(plugin => plugin.Id));
    }

    private void WatchForeground()
    {
        _foregroundChanged = (_, _, window, _, _, _, _) => Dispatcher.InvokeAsync(() => OnForeground(window));
        Native.SetWinEventHook(Native.EventSystemForeground, Native.EventSystemForeground, IntPtr.Zero, _foregroundChanged, 0, 0, 0);
        OnForeground(Native.GetForegroundWindow());
    }

    private void OnForeground(IntPtr window)
    {
        Native.GetWindowThreadProcessId(window, out var processId);
        string name;

        try
        {
            using var process = Process.GetProcessById(processId);
            name = process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return;
        }

        var plugin = PluginOf(name);
        WatchGame(processId, plugin);
        Recap.Front(processId, plugin?.Id);

        if (plugin is not null)
            Arbiter.Foreground(plugin.Id);
        else if (_games.GetValueOrDefault(processId) is { Hidden: false })
            Arbiter.OtherGameInFront(processId);
    }

    private LoadedPlugin? PluginOf(string processName) =>
        Host.Plugins.FirstOrDefault(plugin => plugin.Manifest?.Processes.Contains(processName, StringComparer.OrdinalIgnoreCase) == true);

    private void HideGames() =>
        Output.HideGames([.. ShownGames.Where(game => _hiddenGames.Contains(game.Label)).Select(game => game.Name).Distinct()], Arbiter.Watching);

    private void WatchGame(int processId, LoadedPlugin? plugin)
    {
        var known = _games.GetValueOrDefault(processId);

        if (known is { Hidden: false } || ImagePath(processId) is not { } path ||
            _discordGames.Recognise(path, plugin?.Plugin.DisplayName) is not { } game || known is not null && game.Hidden ||
            known is null && !WatchExit(processId, game.Name))
            return;

        _games[processId] = new RunningGame(game.Name, plugin?.Plugin.DisplayName ?? game.Name, game.Hidden);
        Recap.GameStarted(processId, game.Name, game.Hidden, plugin?.Id);

        if (game.Hidden)
            return;

        HideGames();
        _log.Info($"{game.Name} is running{(plugin is null ? " and has no plugin" : "")}.");
    }

    private bool WatchExit(int processId, string game)
    {
        var exit = new ProcessExit(Native.OpenProcess(Native.Synchronize, false, processId));

        if (exit.SafeWaitHandle.IsInvalid)
        {
            exit.Dispose();
            return false;
        }

        ThreadPool.RegisterWaitForSingleObject(exit, (_, _) => Dispatcher.InvokeAsync(() =>
        {
            exit.Dispose();
            _games.Remove(processId);
            Recap.GameClosed(processId);
            Arbiter.OtherGameClosed(processId);
            HideGames();
            _log.Info($"{game} closed.");
        }), null, Timeout.Infinite, true);

        return true;
    }

    private IEnumerable<RunningGame> ShownGames => _games.Values.Where(game => !game.Hidden);

    private sealed record RunningGame(string Name, string Label, bool Hidden);

    private static string? ImagePath(int processId)
    {
        using var process = Native.OpenProcess(Native.ProcessQueryLimitedInformation, false, processId);
        var buffer = new char[1024];
        var size = buffer.Length;

        return !process.IsInvalid && Native.QueryFullProcessImageName(process, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
    }

    private sealed class ProcessExit : WaitHandle
    {
        public ProcessExit(SafeWaitHandle process) => SafeWaitHandle = process;
    }

    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            _refreshQueued = 0;
            Refresh();
        });
    }

    private void Refresh()
    {
        var shown = Arbiter.Shown;
        WatchProblem = WatchProblemNow();
        var problem = WatchProblem is not null || !Output.Status.Healthy ||
                      Host.Plugins.Any(plugin => plugin.Enabled && plugin.Context.Health is PluginHealth.Degraded or PluginHealth.Failed);

        _tray?.Update(shown.Count > 0, problem, Tooltip(shown));
        _window?.Refresh();
    }

    private string? WatchProblemNow()
    {
        var failed = Watchlist.Notices.Select(notice => notice.Show.Key).Distinct().Count();

        return failed > 0 ? $"{(failed == 1 ? "1 show" : $"{failed} shows")} didn’t sync"
            : Host.Plugins.FirstOrDefault(plugin => plugin.Enabled && plugin.Manifest?.Category == WatchlistPage.TrackingCategory &&
                                                    plugin.Context.Health is PluginHealth.Degraded or PluginHealth.Failed) is { } silent ? $"{silent.Plugin.DisplayName} needs you" : null;
    }

    private string Showing(IReadOnlyList<ActivityClaim> shown) =>
        shown.Count == 0 ? "Nothing to show" : string.Join("\n", shown.Select(claim => PresenceText.Showing(claim, NameOf(claim.SourceId))));

    private string Tooltip(IReadOnlyList<ActivityClaim> shown)
    {
        var text = $"{(AppUpdater.IsDevBuild ? "Aura (dev build)" : "Aura")} · {(WatchProblem is null ? "" : $"{WatchProblem}\n")}{Showing(shown)}";

        return text.Length <= TooltipLimit ? text : text[..(TooltipLimit - 1)] + "…";
    }

    private void ShowTrayMenu()
    {
        if (_tray is null)
            return;

        var shown = Arbiter.Shown;
        var status = new TrayStatus(Showing(shown), shown.Count > 0, PresenceText.Discord(Output.Status), Output.Status.Healthy);

        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = status, Style = (Style)FindResource("Menu.Status") });
        menu.Items.Add(new Separator());

        foreach (var claim in shown)
        {
            var name = NameOf(claim.SourceId);
            menu.Items.Add(Item(Arbiter.PinnedSourceId == claim.SourceId ? $"Unpin {name}" : $"Pin {name}", () => TogglePin(claim.SourceId)));
        }

        if (WatchProblem is { } problem)
            menu.Items.Add(Item($"{problem}…", OpenWatchlist));

        menu.Items.Add(Item("Open Aura", OpenWindow, FontWeights.SemiBold));

        if (AppUpdate is { } release && !AppUpdating)
            menu.Items.Add(Item($"Update Aura to {release.Version}", () => _ = UpdateAuraAsync()));
        else if (AppUpdate is null)
            menu.Items.Add(Item(CheckingForUpdates ? "Checking for updates…" : "Check for updates", () => _ = CheckForUpdatesAsync()));

        menu.Items.Add(Item("Update automatically", ToggleAutoUpdate, isChecked: AutoUpdate));

        menu.Items.Add(Item("One activity at a time", ToggleOneAtATime, isChecked: Arbiter.OneAtATime));
        menu.Items.Add(HiddenGamesMenu());
        if (!AppPaths.IsDevBuild)
            menu.Items.Add(Item("Start with Windows", ToggleAutostart, isChecked: Autostart.IsEnabled));
        menu.Items.Add(Item("Open logs folder", () => OpenFolder(AppPaths.Logs)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Exit", () => _ = ExitAsync()));

        _tray.ShowMenu(menu);
    }

    private static MenuItem Item(string header, Action action, FontWeight? weight = null, bool isChecked = false)
    {
        var item = new MenuItem { Header = header, IsChecked = isChecked, FontWeight = weight ?? FontWeights.Normal };
        item.Click += (_, _) => action();

        return item;
    }

    private MenuItem HiddenGamesMenu()
    {
        var menu = new MenuItem { Header = "Hide while watching" };
        var games = ShownGames.Select(game => game.Label)
            .Concat(Host.Plugins.Where(plugin => plugin.Manifest?.Processes.Count > 0).Select(plugin => plugin.Plugin.DisplayName))
            .Concat(_hiddenGames)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);

        foreach (var game in games)
        {
            var item = Item(game.Replace("_", "__"), () => ToggleHiddenGame(game), isChecked: _hiddenGames.Contains(game));
            item.IsCheckable = true;
            item.StaysOpenOnClick = true;
            menu.Items.Add(item);
        }

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "Open a game to choose it here", IsEnabled = false });

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = new TextBlock { Text = HiddenGamesNote, Style = (Style)FindResource("Menu.Note") }, Style = (Style)FindResource("Menu.Status") });

        return menu;
    }

    public void SetRecap(bool on)
    {
        Recap.Enabled = on;
        _settings.Set(SaveRecapSetting, on);
        _log.Info($"Save for the Recap: {(on ? "on" : "off")}.");
        CloseRecapNote();
    }

    public void CloseRecapNote()
    {
        _settings.Set(RecapNoteSeenSetting, true);
        QueueRefresh();
    }

    private void NotifyAboutRecap()
    {
        if (_settings.Get(RecapNotifiedSetting, false))
            return;

        _settings.Set(RecapNotifiedSetting, true);
        _tray?.Notify("Aura saves what you play and watch", "It's for your Recap and stays on this PC. Click to open Aura, where you can turn it off.");
    }

    private void ToggleOneAtATime()
    {
        Arbiter.SetOneAtATime(!Arbiter.OneAtATime);
        _settings.Set(OneAtATimeSetting, Arbiter.OneAtATime);
        _log.Info($"One activity at a time: {(Arbiter.OneAtATime ? "on" : "off")}.");
        QueueRefresh();
    }

    private void ToggleHiddenGame(string game)
    {
        var games = new HashSet<string>(_hiddenGames, StringComparer.OrdinalIgnoreCase);

        if (!games.Remove(game))
            games.Add(game);

        _hiddenGames = games;
        _settings.Set(HiddenGamesSetting, games.Order().ToArray());
        _log.Info($"{game} {(games.Contains(game) ? "is hidden" : "stays")} while watching.");
        UpdateGameRules();
        HideGames();
        QueueRefresh();
    }

    private void ToggleAutoUpdate()
    {
        _settings.Set(AutoUpdateSetting, !AutoUpdate);
        _log.Info($"Update automatically: {(AutoUpdate ? "on" : "off")}.");
        QueueRefresh();

        if (AutoUpdate)
            _ = CheckForUpdatesAsync();
    }

    private void ToggleAutostart()
    {
        try
        {
            Autostart.SetEnabled(!Autostart.IsEnabled);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
        {
            _log.Error("Changing 'Start with Windows' failed.", exception);
        }

        _log.Info($"Start with Windows: {(Autostart.IsEnabled ? "on" : "off")}.");
    }

    private async Task ExitAsync(bool restart = false)
    {
        _window?.Close();
        _tray?.Dispose();
        _tray = null;

        try
        {
            await Watchlist.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            _log.Warn("The last watchlist change didn't finish before Aura closed.");
        }

        await Host.DisposeAsync();
        Recap.Dispose();
        await Output.DisposeAsync();
        _log.Info(restart ? "Aura is restarting." : "Aura stopped.");

        if (restart)
        {
            _instance?.Dispose();
            _instance = null;
            Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, AppUpdater.ExecutableName)) { UseShellExecute = false });
        }

        Shutdown();
    }
}
