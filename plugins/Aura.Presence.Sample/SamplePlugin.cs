using Aura.Presence.Sdk;

namespace Aura.Presence.Sample;

public sealed class SamplePlugin : IPresencePlugin
{
    public const string EnableVariable = "AURA_SAMPLE";

    public const string ListOnly = "watchlist";

    public string Id => "sample";

    public string DisplayName => "Sample";

    public string Description => $"A test plugin to copy when you build your own. It reports one fixed activity and a made-up watchlist while {EnableVariable} is set; set it to {ListOnly} to leave out the activity.";

    public async Task StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        var mode = Environment.GetEnvironmentVariable(EnableVariable);

        if (string.IsNullOrWhiteSpace(mode))
        {
            context.ReportHealth(PluginHealth.Waiting, $"Inactive; set {EnableVariable} to enable it.");

            return;
        }

        context.Watchlist.Register(new SampleSite());
        await context.Media.PublishAsync(new NowPlaying
        {
            Title = "Dexter: Resurrection",
            Kind = MediaKind.Episode,
            Season = 1,
            Episode = 2,
            Position = TimeSpan.FromMinutes(12),
            Duration = TimeSpan.FromMinutes(59)
        });

        if (mode != ListOnly)
            await context.Activity.ReportAsync(new PresenceActivity
            {
                Kind = ActivityKind.Playing,
                Details = "Testing Aura",
                State = "Sample plugin",
                StartedAt = DateTimeOffset.UtcNow,
                Buttons = [new PresenceButton("Aura", new Uri("https://github.com"))]
            });

        context.ReportHealth(PluginHealth.Healthy, "Reporting made-up data.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
