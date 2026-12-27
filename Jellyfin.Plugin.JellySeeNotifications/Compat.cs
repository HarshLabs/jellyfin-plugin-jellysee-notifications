using Jellyfin.Data;

using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Database.Implementations;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Jellyfin.Plugin.JellySeeNotifications.Core;

namespace Jellyfin.Plugin.JellySeeNotifications;

public sealed record LibraryRoot(string Id, string Path, bool Resolved = true);
public sealed record InventoryView(Library[] Libraries, LibraryRoot[] Roots)
{
    // Temporary evidence for this inventory only. Never persist shortcut times.
    internal Dictionary<string, DateTime> NewestShortcutUtc { get; init; } = new(StringComparer.Ordinal);
}

public interface IJellyfinCompat
{
    BaseItem? Get(string id);
    string? TitleType(BaseItem item);
    bool IsTitle(BaseItem item);
    Title Describe(BaseItem item, long seq, int life);
    bool Ready(BaseItem item, long queuedAt, long now);
    string? Series(BaseItem item);
    string[] Users(string serverKey);
    string[] AdminUserHashes(string serverKey) => [];
    string[] Audience(BaseItem? item, string[] folders, string serverKey);
    Library[] Inventory();
    InventoryView ReadInventory() => new(Inventory(), []);
    IReadOnlyList<Guid> Ids(string libraryId);
}

public sealed class JellyfinCompat(ILibraryManager library, IUserManager users, IServerApplicationPaths paths) : IJellyfinCompat, MediaBrowser.Controller.Events.IEventConsumer<Jellyfin.Data.Events.Users.UserDeletedEventArgs>
{
    private static readonly BaseItemKind[] Kinds = Wire.Types.Select(Enum.Parse<BaseItemKind>).ToArray();
    // The same net9 binary runs on either side of the 10.11.9 interface change.
    private static readonly Lazy<Func<IUserManager, IEnumerable<User>>> Enumerate = new(() =>
        (typeof(IUserManager).GetProperty("Users")?.GetMethod
            ?? typeof(IUserManager).GetMethod("GetUsers", Type.EmptyTypes)
            ?? throw new MissingMethodException(nameof(IUserManager), "Users or GetUsers"))
        .CreateDelegate<Func<IUserManager, IEnumerable<User>>>());

    public BaseItem? Get(string id) => library.GetItemById(Guid.ParseExact(id, "N"));
    public string? TitleType(BaseItem item)
    {
        // Exact runtime types match Jellyfin's six title kinds, never Season/Folder/UserView.
        string name = item.GetType().Name;
        return Wire.Types.Contains(name) ? name : null;
    }
    public bool IsTitle(BaseItem item) => TitleType(item) is not null && !item.IsVirtualItem && item.SourceType == SourceType.Library;
    public Title Describe(BaseItem item, long seq, int life)
    {
        string[] folders = library.GetCollectionFolders(item).OfType<CollectionFolder>().Select(f => f.Id.ToString("N")).Distinct().Order().Take(4).ToArray();
        string? digest = item.ProviderIds.Count == 0 ? null : Identity.Hash(System.Text.Json.JsonSerializer.Serialize(item.ProviderIds.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => new[] { p.Key.ToLowerInvariant(), p.Value })))[..16];
        return new(item.Id.ToString("N"), TitleType(item)!, folders, digest, seq, life);
    }
    public bool Ready(BaseItem item, long queuedAt, long now) => Rules.Ready(TitleType(item)!, item.ProviderIds.Count > 0, item.DateLastRefreshed != default, queuedAt, now);
    public string? Series(BaseItem item) => item is Episode e && e.SeriesId != Guid.Empty ? e.SeriesId.ToString("N") : null;
    // Only the live worker reads the cached roster.
    internal Action<Guid>? AdminRevoked;
    private TimeProvider? clock;
    private long generation;
    private (long Generation, long At, User[] Users)? roster;
    internal long Generation => Interlocked.Read(ref generation);
    internal long SampleTime => roster!.Value.At;
    internal void StartRoster(TimeProvider time)
    {
        clock = time;
        users.OnUserUpdated += UserUpdated;
    }
    internal void StopRoster() { users.OnUserUpdated -= UserUpdated; AdminRevoked = null; }
    private static bool EnabledAdmin(User user) => !user.HasPermission(PermissionKind.IsDisabled) && user.HasPermission(PermissionKind.IsAdministrator);
    private void UserUpdated(object? sender, Jellyfin.Data.Events.GenericEventArgs<User> args)
    {
        ResetRoster();
        if (args?.Argument is not { } user) return;
        try { if (EnabledAdmin(user)) return; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* An unverifiable grant cannot be retained. */ }
        AdminRevoked?.Invoke(user.Id);
    }
    public Task OnEvent(Jellyfin.Data.Events.Users.UserDeletedEventArgs eventArgs)
    {
        ResetRoster();
        AdminRevoked?.Invoke(eventArgs.Argument.Id);
        return Task.CompletedTask;
    }
    internal void ResetRoster() => Interlocked.Increment(ref generation);
    // Only the ID table can use a timed sample. Policy changes need not raise an event.
    private User[] BoundedUsers(long? queued = null, bool refresh = false)
    {
        long version = Generation;
        if (!refresh && clock != null && roster is { } sample && sample.Generation == version &&
            (queued is long start ? sample.At >= start : clock.GetElapsedTime(sample.At) < TimeSpan.FromSeconds(20))) return sample.Users;
        long at = clock?.GetTimestamp() ?? 0;
        var result = Enumerate.Value(users).Take(Wire.MaxUsers + 1).ToArray();
        if (result.Length > Wire.MaxUsers) throw new TooManyUsersException();
        if (version != Generation) throw new LibraryPendingException();
        if (clock != null) roster = (version, at, result);
        return result;
    }
    // UpdatePolicyAsync started raising OnUserUpdated in 12.1. A silent
    // policy change on older servers requires a new sample at every handoff.
    private static readonly bool PolicyEvents = typeof(IUserManager).Assembly.GetName().Version >= new Version(12, 1);
    internal string[] HandoffUsers(string key, bool refresh) => Hashes(BoundedUsers(refresh: refresh || !PolicyEvents), key);
    public string[] Users(string serverKey) => Hashes(BoundedUsers(), serverKey);
    private static string[] Hashes(User[] sample, string serverKey) => sample.Select(u => Identity.UserHash(serverKey, u.Id)).Order(StringComparer.Ordinal).ToArray();
    public string[] AdminUserHashes(string serverKey) => AdminUserHashes(serverKey, clock?.GetTimestamp() ?? 0);
    internal string[] AdminUserHashes(string serverKey, long queued) => BoundedUsers(queued).Where(EnabledAdmin).Select(u => Identity.UserHash(serverKey, u.Id)).Order(StringComparer.Ordinal).Take(65).ToArray();
    public string[] Audience(BaseItem? item, string[] folders, string key) =>
        Audience(item, folders, key, clock?.GetTimestamp() ?? 0);
    internal string[] Audience(BaseItem? item, string[] folders, string key, long queued) =>
        Audience(item, folders, key, BoundedUsers(queued));
    internal string[] HandoffAudience(BaseItem? item, string[] folders, string key)
    {
        if (roster is not { } current || current.Generation != Generation) throw new LibraryPendingException();
        return Audience(item, folders, key, current.Users);
    }
    private string[] Audience(BaseItem? item, string[] folders, string key, User[] sample)
    {
        var routes = item is not null ? library.GetCollectionFolders(item).OfType<CollectionFolder>().ToArray() :
            folders.Select(Get).OfType<CollectionFolder>().ToArray();
        // No independent folder allowlist/blocklist predicate: Jellyfin defines precedence.
        return sample.Where(u => !u.HasPermission(PermissionKind.IsDisabled) &&
            (item is null || item.IsVisibleStandalone(u)) && routes.Any(f => f.IsVisible(u)))
            .Select(u => Identity.UserHash(key, u.Id)).Order(StringComparer.Ordinal).ToArray();
    }
    // Inventory and membership queries run serially on the census lane.
    private LibraryRoot[] roots = [];
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private string? PhysicalPath(Guid id) => library.GetItemById(id) is Folder { Path: { } path }
        ? Path.TrimEndingDirectorySeparator(path) : null;
    public Library[] Inventory() => ReadInventory().Libraries;
    public InventoryView ReadInventory()
    {
        string root = paths.DefaultUserViewsPath;
        // EnumerationOptions defaults must not silently skip inaccessible entries.
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0, RecurseSubdirectories = false, ReturnSpecialDirectories = false };
        string[] directories = Directory.GetDirectories(root, "*", options);
        var virtualFolders = library.GetVirtualFolders();
        if (directories.Length != virtualFolders.Count || directories.Length > 2000) throw new IOException("Incomplete library inventory");
        List<Library> inventory = [];
        Dictionary<string, DateTime> newest = new(StringComparer.Ordinal);
        List<LibraryRoot> roots = [];
        foreach (var dir in directories)
        {
            var info = virtualFolders.SingleOrDefault(f => string.Equals(f.Name, Path.GetFileName(dir), StringComparison.Ordinal)) ?? throw new IOException("Incomplete library inventory");
            string key = Identity.Hash(Path.GetFileName(dir));
            var links = Directory.GetFiles(dir, "*", options).Where(p => Path.GetExtension(p).Equals(".mblink", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (info.Locations is null || links.Length != info.Locations.Length || info.Locations.Length > 1024) throw new IOException("Incomplete library locations");
            if (NewestShortcut(links) is { } latest) newest.Add(key, latest);
            string logicalId = Guid.TryParse(info.ItemId, out var id) ? id.ToString("N") : "";
            // A configured shortcut need not have a physical parent yet. Distinguish
            // that path in the existing fingerprint so resolution starts a silent
            // baseline even across restarts. Never probe the mount ourselves.
            HashSet<string>? mapped = null;
            if (info.Locations.Length > 0 && logicalId.Length != 0)
            {
                var physical = (Get(logicalId) as CollectionFolder)?.PhysicalFolderIds.ToArray() ?? [];
                if (physical.Length < info.Locations.Length)
                    mapped = physical.Select(PhysicalPath).OfType<string>().ToHashSet(PathComparer);
            }
            List<string> locations = [];
            foreach (string location in info.Locations)
            {
                bool resolved = mapped == null || mapped.Contains(Path.TrimEndingDirectorySeparator(location));
                roots.Add(new(logicalId, location, resolved));
                locations.Add(Identity.Hash(resolved ? location : "\0" + location));
            }
            inventory.Add(new(key, logicalId, locations.Order().ToArray(), info.LibraryOptions?.Enabled ?? true, false));
        }
        // Detect a mutation during either enumeration; never mistake a partial poll for a deletion.
        if (!directories.Order().SequenceEqual(Directory.GetDirectories(root, "*", options).Order())) throw new IOException("Unstable library inventory");
        this.roots = roots.ToArray();
        return new(inventory.ToArray(), this.roots) { NewestShortcutUtc = newest };
    }
    private static DateTime? NewestShortcut(string[] links)
    {
        DateTime? newest = null;
        try
        {
            foreach (var link in links)
            {
                var written = File.GetLastWriteTimeUtc(link);
                // A vanished file can return the Windows file-time epoch.
                if (written <= DateTime.FromFileTimeUtc(0)) return null;
                if (newest == null || written > newest) newest = written;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return newest;
    }
    public IReadOnlyList<Guid> Ids(string libraryId)
    {
        if (Get(libraryId) is not CollectionFolder folder) throw new IOException("Library is not resolved");
        // GetItemIds bypasses GetItemsResult's ParentId -> ancestor conversion on both ABIs.
        // Match LibraryManager.GetTopParentIdsForQuery(CollectionFolder) explicitly.
        var physical = folder.PhysicalFolderIds.ToArray();
        if (physical.Length == 0) throw new IOException("Physical folders are not resolved");
        var configured = roots.Where(r => r.Id == libraryId).ToArray();
        if (configured.Length != 0)
        {
            var expected = configured.Where(r => r.Resolved).Select(r => Path.TrimEndingDirectorySeparator(r.Path)).ToHashSet(PathComparer);
            if (!expected.SetEquals(physical.Select(id => PhysicalPath(id) ?? throw new IOException("Missing physical folder"))))
                throw new IOException("Physical folders changed");
        }
        return library.GetItemIds(new InternalItemsQuery
        {
            TopParentIds = physical, Recursive = true, IncludeItemTypes = Kinds,
            IsVirtualItem = false, EnableTotalRecordCount = false
        });
    }
}
public sealed class TooManyUsersException : Exception;
