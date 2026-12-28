using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

using var stream = File.OpenRead(args[0]);
using var pe = new PEReader(stream);
var metadata = pe.GetMetadataReader();
var revisions = new List<string?>();
foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
{
    var attribute = metadata.GetCustomAttribute(handle);
    if (attribute.Constructor.Kind != HandleKind.MemberReference)
        continue;
    var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
    if (constructor.Parent.Kind != HandleKind.TypeReference)
        continue;
    var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
    if (!metadata.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute") ||
        !metadata.StringComparer.Equals(type.Namespace, "System.Reflection"))
        continue;
    var blob = metadata.GetBlobReader(attribute.Value);
    if (blob.ReadUInt16() == 1 && blob.ReadSerializedString() == "GitRevision")
        revisions.Add(blob.ReadSerializedString());
}

if (revisions.Count == 1 && revisions[0] == args[1])
{
    Console.WriteLine($"Container assembly matches checkout: {args[1]}");
    return 0;
}

Console.Error.WriteLine($"Expected GitRevision {args[1]}, found {revisions.Count} value(s): {string.Join(", ", revisions)}");
return 1;
