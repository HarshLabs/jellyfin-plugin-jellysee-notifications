using System.Reflection;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;

using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Xunit;
using static Jellyfin.Plugin.JellySeeNotifications.Tests.ProtocolTests;

namespace Jellyfin.Plugin.JellySeeNotifications.Tests;

public class Stub : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Call { get; set; } = (_, _) => throw new NotSupportedException();
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Call(targetMethod!, args);
    public static T Create<T>(Func<MethodInfo, object?[]?, object?> call) where T : class
    {
        var proxy = Create<T, Stub>(); ((Stub)(object)proxy).Call = call; return proxy;
    }
}

public sealed class CompatTests
{
    private static IUserManager Users(IEnumerable<User>? users = null) => Stub.Create<IUserManager>((m, _) => m.Name is "GetUsers" or "get_Users" ? users ?? [] : throw new NotSupportedException(m.Name));
    [Fact] public async Task LiveRosterIsSharedUntilUserUpdateOrExpiry()
    {
        var clock = new ReliabilityTests.Clock();
        int calls = 0;
        Delegate? updated = null;
        var user = new User("fixture", "auth", "reset") { Id = Guid.NewGuid() };
        var manager = Stub.Create<IUserManager>((method, args) =>
        {
            if (method.Name == "add_OnUserUpdated") { updated = (Delegate)args![0]!; return null; }
            if (method.Name == "remove_OnUserUpdated") { updated = null; return null; }
            Interlocked.Increment(ref calls);
            return new[] { user };
        });
        var library = Stub.Create<ILibraryManager>((_, _) => new VisibleFolder { Visible = true });
        var compat = new JellyfinCompat(library, manager, null!);
        using (var lanes = new LibraryLanes(compat, "key", clock))
        {
            static async Task<string[]> Read(Func<string[]> query)
            {
                for (int i = 0; ; i++)
                    try { return query(); }
                    catch (LibraryPendingException) when (i < 100) { await Task.Delay(2); }
            }
            Assert.Single(await Read(lanes.Users));
            for (int i = 1; i <= 20; i++)
                Assert.Single(await Read(() => lanes.Audience(null, [Id(i)], 1000)));
            await lanes.Admins(default);
            Assert.Equal(1, calls);
            user.SetPermission(PermissionKind.IsDisabled, true);
            updated!.DynamicInvoke(manager, null);
            Assert.Empty(await Read(() => lanes.Audience(null, [Id(1)], 1001)));
            Assert.Single(await Read(lanes.Users));
            Assert.Equal(2, calls);
            clock.Advance(TimeSpan.FromSeconds(21));
            Assert.Single(await Read(lanes.Users));
            Assert.Equal(3, calls);
        }
        Assert.Null(updated);
    }
    [Theory]
    [InlineData("title")]
    [InlineData("admins")]
    [InlineData("batch")]
    [InlineData("import")]
    public async Task QueuedDecisionsShareOnlyFreshUserSamples(string scenario)
    {
        var clock = new ReliabilityTests.Clock();
        var user = new User("fixture", "auth", "reset") { Id = Guid.NewGuid() };
        user.SetPermission(PermissionKind.IsAdministrator, true);
        int queries = 0;
        var manager = Stub.Create<IUserManager>((method, _) =>
        {
            if (method.Name is "add_OnUserUpdated" or "remove_OnUserUpdated") return null;
            Interlocked.Increment(ref queries);
            return new[] { user };
        });
        var library = Stub.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetItemById" => new Movie { Id = (Guid)args![0]!, Visible = true },
            "GetCollectionFolders" => new List<Folder> { new VisibleFolder { Visible = true } },
            _ => throw new NotSupportedException(method.Name)
        });
        using var lanes = new LibraryLanes(new JellyfinCompat(library, manager, null!), "key", clock);
        async Task<string[]> Audience(int i)
        {
            for (int attempt = 0; ; attempt++)
                try { return lanes.Audience(Id(i), [], 1000); }
                catch (LibraryPendingException) when (attempt < 200) { await Task.Delay(2); }
        }

        Assert.Single(await Audience(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        user = new User("fixture", "auth", "reset") { Id = user.Id };
        user.SetPermission(PermissionKind.IsDisabled, true); // Policy replacement without OnUserUpdated.
        if (scenario == "admins") Assert.Empty((await lanes.Admins(default)).Hashes);
        else if (scenario == "title") Assert.Empty(await Audience(2));
        else
        {
            int groups = scenario == "batch" ? 1 : 5;
            for (int group = 0; group < groups; group++)
            {
                // Keep the worker busy while the next eight decisions queue up.
                using var release = new ManualResetEventSlim();
                var busy = lanes.Live.CallAsync(() => release.Wait(TimeSpan.FromSeconds(5)), default);
                int first = 2 + group * 8;
                try
                {
                    for (int id = first; id < first + 8; id++)
                    {
                        if (scenario == "import") clock.Advance(TimeSpan.FromMilliseconds(50));
                        Assert.Throws<LibraryPendingException>(() => lanes.Audience(Id(id), [], 1000));
                    }
                }
                finally { release.Set(); }
                Assert.True(await busy);
                for (int id = first; id < first + 8; id++) Assert.Empty(await Audience(id));
            }
            Assert.Equal(1 + groups, queries);
        }
    }

    [Fact] public void IdQueryUsesPhysicalRootsUnpagedAcrossDeepTenThousandItemLibrary()
    {
        var folder = new CollectionFolder { Id = Guid.ParseExact(Id(8), "N"), PhysicalFolderIds = [Guid.ParseExact(Id(9), "N")] };
        var ids = Enumerable.Range(1, 10001).Select(i => Guid.ParseExact(Id(i), "N")).ToArray();
        int queries = 0;
        var library = Stub.Create<ILibraryManager>((method, args) => method.Name switch
        {
            "GetItemById" => folder,
            "GetItemIds" => Query((InternalItemsQuery)args![0]!),
            _ => throw new NotSupportedException(method.Name)
        });
        object Query(InternalItemsQuery query)
        {
            queries++; Assert.Equal(folder.PhysicalFolderIds, query.TopParentIds); Assert.Equal(Guid.Empty, query.ParentId);
            Assert.True(query.Recursive); Assert.Null(query.Limit); Assert.Null(query.StartIndex); Assert.Null(query.User);
            Assert.Equal(6, query.IncludeItemTypes.Length); return ids;
        }
        var compat = new JellyfinCompat(library, Users(), Stub.Create<IServerApplicationPaths>((_, _) => "unused"));
        Assert.Equal(ids, compat.Ids(Id(8))); Assert.Equal(1, queries);
    }
    [Fact] public void InventoryDetectsSwallowedShortcutFailureAndMissingConfigurationDirectory()
    {
        using var temp = new TempDirectory(); string root = System.IO.Path.Combine(temp.Path, "libraries"); Directory.CreateDirectory(root);
        string folder = System.IO.Path.Combine(root, "Books"); Directory.CreateDirectory(folder); File.WriteAllText(System.IO.Path.Combine(folder, "location.mblink"), "/private/media");
        var info = new VirtualFolderInfo { Name = "Books", ItemId = Id(8), Locations = [], LibraryOptions = new LibraryOptions() };
        var library = Stub.Create<ILibraryManager>((m, _) => m.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo> { info } : m.Name == "GetItemById" ? new CollectionFolder { PhysicalFolderIds = [] } : throw new NotSupportedException(m.Name));
        var compat = new JellyfinCompat(library, Users(), Stub.Create<IServerApplicationPaths>((m, _) => m.Name == "get_DefaultUserViewsPath" ? root : throw new NotSupportedException(m.Name)));
        Assert.Throws<IOException>(() => compat.Inventory());
        info.Locations = ["/private/media"];
        var inventory = Assert.Single(compat.Inventory()); Assert.Equal(Id(8), inventory.Id);
        Assert.DoesNotContain("/private/media", string.Join("", inventory.Locations));
        Directory.Delete(root, true); Assert.Throws<DirectoryNotFoundException>(() => compat.Inventory());
    }
    [Fact] public void AudienceUsesBothJellyfinPredicatesAndRejectsDisabledUsers()
    {
        var allowed = new User("allowed", "auth", "reset") { Id = Guid.ParseExact(Id(1), "N") };
        var disabled = new User("disabled", "auth", "reset") { Id = Guid.ParseExact(Id(2), "N") }; disabled.SetPermission(PermissionKind.IsDisabled, true);
        var folder = new VisibleFolder { Visible = true };
        var item = new Movie { Visible = true };
        var library = Stub.Create<ILibraryManager>((m, _) => m.Name == "GetCollectionFolders" ? new List<Folder> { folder } : throw new NotSupportedException(m.Name));
        var compat = new JellyfinCompat(library, Users([allowed, disabled]), Stub.Create<IServerApplicationPaths>((_, _) => "unused"));
        Assert.Single(compat.Audience(item, [], "key"));
        folder.Visible = false; Assert.Empty(compat.Audience(item, [], "key"));
        folder.Visible = true; item.Visible = false; Assert.Empty(compat.Audience(item, [], "key"));
        Assert.Equal(3, item.Checks); // includes the last three evaluations, disabled user never reaches the predicate
    }
    [Fact] public async Task HandoffSharesOneUserSampleAndRejectsAnInterveningPolicyEvent()
    {
        var clock = new ReliabilityTests.Clock();
        Delegate? updated = null;
        int queries = 0;
        var user = new User("fixture", "auth", "reset") { Id = Guid.NewGuid() };
        var manager = Stub.Create<IUserManager>((method, args) =>
        {
            if (method.Name == "add_OnUserUpdated") { updated = (Delegate)args![0]!; return null; }
            if (method.Name == "remove_OnUserUpdated") return null;
            queries++;
            return new[] { user };
        });
        bool interrupt = false;
        var library = Stub.Create<ILibraryManager>((method, args) =>
        {
            if (method.Name == "GetCollectionFolders") return new List<Folder> { new VisibleFolder { Visible = true } };
            if (interrupt)
            {
                interrupt = false;
                user = new User("fixture", "auth", "reset") { Id = user.Id };
                user.SetPermission(PermissionKind.IsDisabled, true);
                updated!.DynamicInvoke(manager, null);
            }
            return new Movie { Id = (Guid)args![0]!, Visible = true };
        });
        using var lanes = new LibraryLanes(new JellyfinCompat(library, manager, null!), "key", clock);
        var notices = Enumerable.Range(1, 50).Select(i => Event(i)).ToArray();
        async Task<LibraryLanes.Submission> Send()
        {
            for (int attempt = 0; ; attempt++)
                try { return lanes.Handoff("setup", notices, [], 1000); }
                catch (LibraryPendingException) when (attempt < 100) { await Task.Delay(5); }
        }
        var first = await Send();
        Assert.Equal(50, first.Decisions.Length);
        Assert.All(first.Decisions, d => Assert.Equal(first.Users, d.Audience));
        Assert.Equal(1, queries);
        user = new User("fixture", "auth", "reset") { Id = user.Id };
        user.SetPermission(PermissionKind.IsDisabled, true);
        Assert.All((await Send()).Decisions, d => Assert.Empty(d.Audience));
        Assert.Equal(2, queries);
        user.SetPermission(PermissionKind.IsDisabled, false);
        interrupt = true;
        var final = await Send();
        Assert.Equal(lanes.Generation, final.Generation);
        Assert.All(final.Decisions, d => Assert.Empty(d.Audience));
        Assert.Equal(4, queries);
    }

    [Fact] public void MoreThanTwoThousandUsersStopsBeforeAudienceEnumeration()
    {
        var user = new User("local", "auth", "reset");
        var compat = new JellyfinCompat(Stub.Create<ILibraryManager>((_, _) => throw new InvalidOperationException()), Users(Enumerable.Repeat(user, 2001)), Stub.Create<IServerApplicationPaths>((_, _) => "unused"));
        Assert.Throws<TooManyUsersException>(() => compat.Users("key"));
    }
    private sealed class VisibleFolder : CollectionFolder
    {
        public bool Visible { get; set; }
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => Visible;
    }
    private sealed class Movie : MediaBrowser.Controller.Entities.Movies.Movie
    {
        public bool Visible { get; set; }
        public override SourceType SourceType => SourceType.Library;
        public int Checks { get; private set; }
        public override bool IsVisibleStandalone(User user) { Checks++; return Visible; }
    }
}
