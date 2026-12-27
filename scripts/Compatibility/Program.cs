using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;

// Each invocation has exactly one host's dependency graph, with no plugin deps.json.
var plugin = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
var module = plugin.ManifestModule;
var expected = Version.Parse(args[1] + ".0");
foreach (var reference in plugin.GetReferencedAssemblies())
{
    if (!reference.Name!.StartsWith("MediaBrowser.") && !reference.Name.StartsWith("Jellyfin.")) continue;
    var available = Assembly.Load(reference.Name).GetName();
    if (available.Version != expected) throw new FileLoadException($"Expected {expected}, loaded {available}");
    if (available.Version < reference.Version)
        throw new FileLoadException($"{reference} requested, host supplies {available.Version}");
}

using var stream = File.OpenRead(plugin.Location);
using var pe = new PEReader(stream);
var metadata = pe.GetMetadataReader();
_ = plugin.GetTypes();
foreach (var handle in metadata.TypeReferences)
    _ = module.ResolveType(MetadataTokens.GetToken(handle));
// Include references whose declaring type is a constructed generic (TypeSpec).
int members = 0;
foreach (var handle in metadata.MemberReferences)
{
    var parent = metadata.GetMemberReference(handle).Parent;
    if (parent.Kind == HandleKind.TypeSpecification)
    {
        var signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
        if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) continue;
        if (signature.ReadSignatureTypeCode() != SignatureTypeCode.TypeHandle) throw new BadImageFormatException();
        parent = signature.ReadTypeHandle();
    }
    if (parent.Kind != HandleKind.TypeReference) continue;
    string assembly = module.ResolveType(MetadataTokens.GetToken(parent)).Assembly.GetName().Name!;
    if (!assembly.StartsWith("MediaBrowser.") && !assembly.StartsWith("Jellyfin.")) continue;
    _ = module.ResolveMember(MetadataTokens.GetToken(handle));
    members++;
}

var manager = DispatchProxy.Create<IUserManager, Users>();
var type = plugin.GetType("Jellyfin.Plugin.JellySeeNotifications.JellyfinCompat", true)!;
var adapter = Activator.CreateInstance(type, null, manager, null);
var hashes = (string[])type.GetMethod("Users")!.Invoke(adapter, ["fixture"])!;
if (hashes.Length != 1 || ((Users)(object)manager).Calls != 1) throw new InvalidOperationException("Roster lookup failed");
Console.WriteLine($"Resolved {metadata.TypeReferences.Count} types, {members} members and user lookup.");

public class Users : DispatchProxy
{
    public int Calls;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name is not ("get_Users" or "GetUsers")) throw new MissingMethodException(method.Name);
        Calls++;
        return new User[] { new("fixture", "auth", "reset") };
    }
}
