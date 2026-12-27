using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller.Events;
using Microsoft.Extensions.DependencyInjection;
using Jellyfin.Data;
using Jellyfin.Data.Events;
using Jellyfin.Database.Implementations.Enums;
using User = Jellyfin.Database.Implementations.Entities.User;
using Jellyfin.Plugin.JellySeeNotifications.Core;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public sealed partial class ReliabilityTests
{
    [Theory, InlineData(true), InlineData(false)]
    public async Task OnlyRevokeAffectedAdminDuringLookup(bool failedPermission)
    {
        using var temp = new TempDirectory();
        var clock = new Clock();
        var admin = new UpdatingUser { Id = Guid.NewGuid() };
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        User[] roster = [admin];
        EventHandler<GenericEventArgs<User>>? updated = null;
        var manager = Proxy<IUserManager>((method, args) =>
        {
            if (method.Name == "add_OnUserUpdated") { updated = (EventHandler<GenericEventArgs<User>>)args![0]!; return null; }
            return method.Name == "remove_OnUserUpdated" ? null : roster;
        });
        var adapter = new JellyfinCompat(Proxy<ILibraryManager>((_, _) => new List<MediaBrowser.Model.Entities.VirtualFolderInfo>()),
            manager, Proxy<IServerApplicationPaths>((_, _) => temp.Path));
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, adapter: adapter);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Count > 0);
            Assert.Single(h.Service.Snapshot.AdminUserHashes);
            if (failedPermission)
            {
                var changed = new UpdatingUser { Id = admin.Id, OnCheck = () => throw new InvalidOperationException() };
                updated!(manager, new(changed));
            }
            else
            {
                roster = Enumerable.Range(0, 65).Select(_ => {
                    var u = new UpdatingUser { Id = Guid.NewGuid() };
                    u.SetPermission(PermissionKind.IsAdministrator, true);
                    return u;
                }).ToArray();
                ((UpdatingUser)roster[^1]).OnCheck = () => updated!(manager, new(new UpdatingUser { Id = Guid.NewGuid() }));
                clock.Advance(TimeSpan.FromMinutes(11));
                await Pump(clock, () => h.Posts.Count >= 2);
                Assert.True(h.Service.Snapshot.TooManyUsers);
            }
            Assert.Empty(h.Service.Snapshot.AdminUserHashes);
        }
        finally { await h.Service.StopAsync(default); }
    }

    [Fact] public async Task RenameDuringFirstComparisonRetainsFailedRead()
    {
        using var temp = new TempDirectory();
        using var release = new ManualResetEventSlim();
        var clock = new Clock();
        var a = FixtureLibrary(0) with { BaselineComplete = false, Locations = [Identity.Hash("A")] };
        var b = a with { DirectoryKey = Identity.Hash("second"), Id = Id(9), Locations = [Identity.Hash("B")] };
        var fake = new CompatFake { Libraries = [a, b], DescribeFolders = [b.Id], BlockOp = "ids", BlockedLibrary = a.Id,
            Block = release, Membership = id => id == a.Id ? throw new IOException() :
                Enumerable.Range(1, 4000).Select(i => Guid.ParseExact(Id(i), "N")).ToArray() };
        for (int i = 1; i <= 4000; i++) fake.Add(i);
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, compat: fake);
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => fake.Entered > 0);
            fake.Libraries = [a with { DirectoryKey = Identity.Hash("renamed") }, b];
            h.Updated!(h, new() { Item = new CollectionFolder { Id = Guid.ParseExact(a.Id, "N") } });
            release.Set();
            await Pump(clock, () => fake.Reads.Count > 0 && fake.Polls >= 2);
            Assert.Equal("reconcileFailed", h.Service.Snapshot.ErrorCode);
            long? since = h.Service.Snapshot.UncoveredStamp;
            for (int i = 0; i < 18; i++)
            {
                int before = fake.Reads.Count;
                await h.Step(clock, TimeSpan.FromSeconds(8));
                await h.StepUntil(clock, () => fake.Reads.Count > before);
            }
            Assert.Equal(since, h.Service.Snapshot.UncoveredStamp);
        }
        finally { release.Set(); await h.Service.StopAsync(default); }
    }

    [Fact] public async Task UserDeletionRevokesRosterAndAdminBeforeNextHeartbeat()
    {
        using var temp = new TempDirectory(); var clock = new Clock();
        var admin = new UpdatingUser { Id = Guid.NewGuid() };
        admin.SetPermission(PermissionKind.IsAdministrator, true);
        User[] roster = [admin];
        var manager = Proxy<IUserManager>((method, _) => method.Name is "GetUsers" or "get_Users" ? roster : null);
        var adapter = new JellyfinCompat(Proxy<ILibraryManager>((_, _) => new List<MediaBrowser.Model.Entities.VirtualFolderInfo>()),
            manager, Proxy<IServerApplicationPaths>((_, _) => temp.Path));
        using var h = new ServiceHarness(temp.Path, clock, new() { Enabled = true, Secret = "fixture" }, adapter: adapter);
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, null!);
        services.AddSingleton<IJellyfinCompat>(adapter);
        using var provider = services.BuildServiceProvider();
        await h.Service.StartAsync(default);
        try
        {
            await Pump(clock, () => h.Posts.Count > 0);
            Assert.Single(h.Service.Snapshot.AdminUserHashes);
            long generation = adapter.Generation;
            roster = [];
            foreach (var consumer in provider.GetServices<IEventConsumer<UserDeletedEventArgs>>())
                await consumer.OnEvent(new(admin));
            Assert.Empty(h.Service.Snapshot.AdminUserHashes);
            Assert.True(adapter.Generation > generation);
            Assert.Empty(adapter.Users("fixture"));
        }
        finally { await h.Service.StopAsync(default); }
    }
}
