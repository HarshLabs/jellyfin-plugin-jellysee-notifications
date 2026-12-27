using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    private static Plugin TestPlugin(string path, PluginConfiguration? stored, bool failSave = false)
    {
        return new Plugin(Proxy<MediaBrowser.Common.Configuration.IApplicationPaths>((_, _) => path),
            Proxy<MediaBrowser.Model.Serialization.IXmlSerializer>((method, args) =>
            {
                if (method.Name == "DeserializeFromFile") return stored ?? throw new InvalidDataException();
                ((Stream)args![1]!).Write("serialized"u8);
                if (failSave) throw new IOException();
                return null;
            }));
    }

    [Theory, InlineData("off"), InlineData("clear"), InlineData("uninstall")]
    public async Task StopDuringAdminLookupPreventsHeartbeat(string action)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        using var gate = new ManualResetEventSlim();
        var plugin = TestPlugin(temp.Path, new() { Enabled = true, Secret = "fixture" });
        var fake = new CompatFake { Block = gate, BlockOp = "admins" };
        using var h = new ServiceHarness(temp.Path, clock, plugin.Configuration, compat: fake, plugin: plugin);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Entered > 0);
            if (action == "uninstall") plugin.OnUninstalling();
            else plugin.UpdateConfiguration(new PluginConfiguration { Enabled = action == "clear", Secret = action == "off" ? "fixture" : "" });
            gate.Set();
            for (int i = 0; i < 30; i++) { clock.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(5); }
            Assert.Empty(h.Posts);
            Assert.Equal("not", h.Service.Health().Health);
        }
        finally { gate.Set(); await h.Service.StopAsync(default); }
    }

    [Theory, InlineData("off"), InlineData("clear"), InlineData("uninstall")]
    public async Task StopDuringBindingPreventsReadyEvent(string action)
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), outbox: true);
        var plugin = TestPlugin(temp.Path, new() { Enabled = true, Secret = "fixture" });
        var fake = new CompatFake { Libraries = [FixtureLibrary(0)] }; fake.Add(1);
        int events = 0;
        using var release = new ManualResetEventSlim();
        using var h = new ServiceHarness(temp.Path, clock, plugin.Configuration, compat: fake, plugin: plugin,
            send: (request, _) => {
                if (request.RequestUri!.Segments[^1] == "events")
                {
                    Interlocked.Increment(ref events);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"accepted\":[]}") });
                }
                if (request.RequestUri.Segments[^1] == "bindings")
                {
                    if (action == "uninstall") plugin.OnUninstalling();
                    else plugin.UpdateConfiguration(new PluginConfiguration { Enabled = action == "clear", Secret = action == "off" ? "fixture" : "" });
                }
                return Task.FromResult(ApprovalResponse(request));
            });
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => events > 0);
            fake.Block = release; fake.BlockOp = "get"; fake.BlockedId = Id(1);
            clock.Advance(TimeSpan.FromSeconds(31));
            await Pump(clock, () => fake.Entered > 0);
            var bound = h.Service.Bind(Id(999), "profile", UserHash, default);
            release.Set();
            await Until(() => fake.Returned > 0);
            await Pump(clock, () => bound.IsCompleted);
            for (int i = 0; i < 15; i++) { clock.Advance(TimeSpan.FromSeconds(1)); await Task.Delay(5); }
            Assert.Equal(1, events);
            Assert.False(await bound);
        }
        finally { release.Set(); await h.Service.StopAsync(default); }
    }

    [Fact] public async Task BadConfigurationLeavesXmlAndWorkIntact()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        Seed(temp.Path, clock.GetUtcNow().ToUnixTimeSeconds(), binding: true, outbox: true);
        var plugin = TestPlugin(temp.Path, null);
        File.WriteAllText(plugin.ConfigurationFilePath, "<broken");
        using var h = new ServiceHarness(temp.Path, clock, plugin.Configuration, plugin: plugin);
        await h.Service.StartAsync(default);
        try { await Pump(clock, () => h.Service.Snapshot.SetupHash.Length > 0); }
        finally { await h.Service.StopAsync(default); }
        using var reopened = new Journal(temp.Path, Path.GetDirectoryName(temp.Path), default, TimeSpan.FromSeconds(3), versioned: true);
        Assert.Single(reopened.State.Notices);
        Assert.Single(reopened.State.Bindings);
        Assert.Equal("<broken", File.ReadAllText(plugin.ConfigurationFilePath));
    }

    [Fact] public void UnreadableSettingsBlockApiSave()
    {
        using var temp = new TempDirectory();
        var plugin = TestPlugin(temp.Path, null);
        File.WriteAllText(plugin.ConfigurationFilePath, "<broken");
        Assert.Throws<InvalidOperationException>(() => plugin.UpdateConfiguration(new PluginConfiguration { Secret = "replacement" }));
        Assert.Equal("<broken", File.ReadAllText(plugin.ConfigurationFilePath));
        Assert.True(plugin.Configuration.ReadFailed);
    }

    [UnixTheory, InlineData(false, false), InlineData(true, false), InlineData(true, true)]
    public void SettingsStayPrivate(bool existing, bool readOnly)
    {
        if (OperatingSystem.IsWindows()) return;
        using var temp = new TempDirectory();
        var plugin = TestPlugin(temp.Path, new());
        var owner = readOnly ? UnixFileMode.UserRead : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (existing)
        {
            File.WriteAllText(plugin.ConfigurationFilePath, "fixture");
            File.SetUnixFileMode(plugin.ConfigurationFilePath, owner);
        }
        plugin.UpdateConfiguration(new PluginConfiguration { Secret = "replacement" });
        Assert.Equal(owner, File.GetUnixFileMode(plugin.ConfigurationFilePath));
    }

    [Fact] public void FailedSaveNeverActivatesReplacement()
    {
        using var temp = new TempDirectory();
        var plugin = TestPlugin(temp.Path, new() { Secret = "prior" }, true);
        File.WriteAllText(plugin.ConfigurationFilePath, "prior");
        Assert.Throws<IOException>(() => plugin.UpdateConfiguration(new PluginConfiguration { Enabled = true, Secret = "next" }));
        Assert.Equal("prior", plugin.Configuration.Secret);
        Assert.Equal("prior", File.ReadAllText(plugin.ConfigurationFilePath));
    }

    [Fact] public async Task DiagnosticsDateFailureAndShowLastSuccessfulContact()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        bool reject = false;
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" },
            send: (req, _) => Task.FromResult(reject ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : ApprovalResponse(req)));
        JsonElement Status() => JsonSerializer.SerializeToElement(h.Service.Diagnostics());
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Count > 0 && h.Service.Health().Health == "healthy");
            reject = true;
            clock.Advance(TimeSpan.FromMinutes(11));
            await Pump(clock, () => h.Service.Snapshot.ErrorCode == "unauthorized");
            clock.Advance(TimeSpan.FromMinutes(6));
            await Pump(clock, () => h.Service.Health().Health == "not");
            var failed = Status();
            long since = failed.GetProperty("notWorkingSince").GetInt64();
            Assert.True(since > failed.GetProperty("lastContact").GetInt64());
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(since, Status().GetProperty("notWorkingSince").GetInt64());
            reject = false;
            clock.Advance(TimeSpan.FromMinutes(6));
            await Pump(clock, () => h.Service.Health().Health == "healthy");
            Assert.Equal(JsonValueKind.Null, Status().GetProperty("notWorkingSince").ValueKind);
            Assert.True(Status().GetProperty("lastContact").GetInt64() > since);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public void TrimAndValidateBeforeRotating()
    {
        using var temp = new TempDirectory();
        var plugin = TestPlugin(temp.Path, new() { Secret = "prior" });
        plugin.UpdateConfiguration(new PluginConfiguration { Secret = "  next\n" });
        Assert.Equal("next", plugin.Configuration.Secret);
        Assert.Throws<ArgumentException>(() => plugin.UpdateConfiguration(new PluginConfiguration { Secret = new string('x', 4097) }));
        Assert.Equal("next", plugin.Configuration.Secret);
    }
}
