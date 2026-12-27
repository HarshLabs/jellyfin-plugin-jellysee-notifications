using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Jellyfin.Plugin.JellySeeNotifications.Core;

namespace Jellyfin.Plugin.JellySeeNotifications;

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; }
    private string secret = "";
    public string Secret { get => secret; set => secret = value ?? ""; }
    internal bool ReadFailed { get; set; }
    internal bool Active => Enabled && !ReadFailed && Secret.Length is > 0 and <= 4096 && !string.IsNullOrWhiteSpace(Secret) && !Secret.Any(char.IsControl);
    public string RelayOrigin { get; set; } = RelayClient.Origin;
    public List<RetiredCredential> RetiredSecrets { get; set; } = [];

}
public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginId = "467b751b-71c7-4e3d-a688-8ef46193d251";
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) => Instance = this;
    internal string StateRootPath => ApplicationPaths.PluginsPath;
    public static Plugin? Instance { get; private set; }
    public override string Name => "JellySee Notifications";
    public override Guid Id => Guid.Parse(PluginId);
    public override string Description => "Private, audience-scoped library addition and removal notifications for JellySee.";
    internal static readonly Lock Handoff = new();
    private readonly Lock saves = new();
    private bool uninstalled;

    // BasePlugin calls this with defaults on any XML read failure. Never
    // overwrite the unreadable file or treat those defaults as a rotation.
    public override void SaveConfiguration(PluginConfiguration config)
    {
        if (!config.Enabled && config.Secret.Length == 0 && config.RetiredSecrets is { Count: 0 })
        {
            config.ReadFailed = File.Exists(ConfigurationFilePath);
            return;
        }
        base.SaveConfiguration(config);
    }

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        var next = (PluginConfiguration)configuration;
        next.Secret = next.Secret.Trim();
        if (next.Secret.Length > 4096 || next.Secret.Any(char.IsControl)) throw new ArgumentException("Invalid relay secret.");
        lock (saves)
        {
            if (Configuration.ReadFailed) throw new InvalidOperationException("Restore the saved configuration and restart Jellyfin.");
            next.RetiredSecrets = Credentials.Rotate(Configuration, next.Secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            string path = ConfigurationFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                options.UnixCreateMode = File.Exists(path) ? File.GetUnixFileMode(path) & owner : owner;
            }
            var stream = new FileStream(temp, options);
            try
            {
                using (stream) XmlSerializer.SerializeToStream(next, stream);
                lock (Handoff)
                {
                    if (uninstalled) throw new InvalidOperationException();
                    File.Move(temp, path, overwrite: true);
                    Configuration = next;
                }
            }
            finally { File.Delete(temp); }
        }
        ConfigurationChanged?.Invoke(this, next);
    }

    public override void OnUninstalling()
    {
        lock (Handoff)
        {
            uninstalled = true;
            Configuration = new();
        }
    }
    public IEnumerable<PluginPageInfo> GetPages() => [new() { Name = Name, EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html" }];
}
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddHostedService<VersionHygiene>();
        services.AddSingleton<IJellyfinCompat, JellyfinCompat>();
        services.AddSingleton<MediaBrowser.Controller.Events.IEventConsumer<Jellyfin.Data.Events.Users.UserDeletedEventArgs>>(
            provider => (JellyfinCompat)provider.GetRequiredService<IJellyfinCompat>());
        services.AddSingleton<RelayClient>();
        services.AddSingleton<NotificationService>();
        services.AddHostedService(provider => provider.GetRequiredService<NotificationService>());
    }
}

// Credentials remain only in Jellyfin's elevated configuration, never in event persistence.
public sealed class RetiredCredential
{
    public string Secret { get; set; } = "";
    public long RetiredAt { get; set; }
}
public static class Credentials
{
    public static List<RetiredCredential> Rotate(PluginConfiguration old, string nextSecret, long now)
    {
        var retained = (old.RetiredSecrets ?? []).Where(c => c.Secret.Length is > 0 and <= 4096 && c.RetiredAt >= 0 && now - c.RetiredAt < 86400 && c.Secret != nextSecret).ToList();
        if (old.Secret.Length != 0 && old.Secret != nextSecret)
        {
            retained.RemoveAll(c => c.Secret == old.Secret);
            retained.Add(new() { Secret = old.Secret, RetiredAt = now });
        }
        return retained.OrderByDescending(c => c.RetiredAt).Take(19).ToList();
    }
    public static Dictionary<string, string> Available(PluginConfiguration config, long now)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        // A future retirement after a backward clock correction does not establish expiry.
        // These are already configured credentials, bounded to nineteen, not untrusted wire times.
        foreach (var credential in (config.RetiredSecrets ?? []).Where(c => c.Secret.Length is > 0 and <= 4096 && c.RetiredAt >= 0 && now - c.RetiredAt < 86400).Take(19))
            result[Identity.Hash(credential.Secret)] = credential.Secret;
        if (config.Secret.Length is > 0 and <= 4096) result[Identity.Hash(config.Secret)] = config.Secret;
        return result;
    }
}
