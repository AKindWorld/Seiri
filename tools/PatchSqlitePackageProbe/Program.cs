using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

var path = args.FirstOrDefault(arg => arg.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
if (path is null)
{
    Console.Error.WriteLine("Usage: PatchSqlitePackageProbe <Microsoft.Data.Sqlite.dll>");
    return 1;
}

path = Path.GetFullPath(path);
var file = File.ReadAllBytes(path);
using var pe = new PEReader(new MemoryStream(file, writable: false));
var reader = pe.GetMetadataReader();
var rva = 0;
foreach (var typeHandle in reader.TypeDefinitions)
{
    var type = reader.GetTypeDefinition(typeHandle);
    if (reader.GetString(type.Namespace) != "Microsoft.Data.Sqlite"
        || reader.GetString(type.Name) != "SqliteConnection")
    {
        continue;
    }

    foreach (var methodHandle in type.GetMethods())
    {
        var method = reader.GetMethodDefinition(methodHandle);
        if (reader.GetString(method.Name) == ".cctor")
        {
            rva = method.RelativeVirtualAddress;
        }
    }
}

if (rva == 0)
{
    Console.Error.WriteLine("SqliteConnection static constructor was not found.");
    return 1;
}

var fileOffset = RvaToOffset(pe, rva);
var flags = BitConverter.ToUInt16(file, fileOffset);
if ((flags & 0x3) != 0x3)
{
    Console.Error.WriteLine("SqliteConnection static constructor does not have a fat header.");
    return 1;
}

var headerSize = (flags >> 12) * 4;
var codeSize = BitConverter.ToInt32(file, fileOffset + 4);
var il = fileOffset + headerSize;
if (il + 0x46 > file.Length || 0x45 >= codeSize)
{
    Console.Error.WriteLine("SqliteConnection static constructor is too small to patch.");
    return 1;
}

if (file[il + 0x45] == 0x38 && file[il + 0x4A] == 0x00 && file[il + 0x26] == 0x2B)
{
    Console.WriteLine("SQLite package probe already removed.");
    return 0;
}

if (file[il + 0x26] != 0x2B || file[il + 0x27] != 0x1D
    || file[il + 0x45] != 0x28 || file[il + 0x4A] != 0x28 || file[il + 0x4F] != 0x39)
{
    Console.Error.WriteLine(
        "Unexpected static constructor shape at "
        + Convert.ToHexString(file.AsSpan(il + 0x40, 24))
        + ", so the package probe was left in place.");
    return 1;
}

// Stack is empty here. Branch to the method's existing ret and nop the
// ApplicationData probe. The branch replaces a 5-byte call, so later offsets stay put.
var branchFrom = 0x4A;
var oldNext = 0x54;
var oldRelative = BitConverter.ToInt32(file, il + 0x50);
var newRelative = oldRelative + (oldNext - branchFrom);
file[il + 0x45] = 0x38;
BitConverter.TryWriteBytes(file.AsSpan(il + 0x46, 4), newRelative);
for (var i = 0x4A; i < 0x54; i++)
{
    file[il + i] = 0x00;
}

File.WriteAllBytes(path, file);
Console.WriteLine("Removed the unpackaged ApplicationData probe from " + path);
return 0;

static int RvaToOffset(PEReader pe, int rva)
{
    foreach (var section in pe.PEHeaders.SectionHeaders)
    {
        var start = section.VirtualAddress;
        var size = Math.Max(section.VirtualSize, section.SizeOfRawData);
        if (rva >= start && rva < start + size)
        {
            return rva - start + section.PointerToRawData;
        }
    }

    throw new InvalidOperationException("Method RVA is outside the PE sections.");
}
