using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

// winmd-dump <file.winmd> [namespace-prefix]
// Prints one line per declaration:
//   type <Namespace>.<Name> <kind>
//   field <Namespace>.<Type>.<Name>        (constants on Apis classes, enum members, struct fields)
//   method <Namespace>.<Type>.<Name>       (P/Invoke functions on Apis classes, COM interface methods)
if (args.Length < 1) { Console.Error.WriteLine("usage: winmd-dump <file.winmd> [namespace-prefix]"); return 2; }
var prefix = args.Length > 1 ? args[1] : "";
using var fs = File.OpenRead(args[0]);
using var pe = new PEReader(fs);
var md = pe.GetMetadataReader();
var lines = new List<string>();
foreach (var h in md.TypeDefinitions)
{
    var t = md.GetTypeDefinition(h);
    var ns = md.GetString(t.Namespace);
    if (ns.Length == 0 || !ns.StartsWith(prefix, StringComparison.Ordinal)) continue;
    var name = md.GetString(t.Name);
    var attrs = t.Attributes;
    var baseName = t.BaseType.IsNil ? "" : t.BaseType.Kind switch
    {
        HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)t.BaseType).Name),
        HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)t.BaseType).Name),
        _ => "",
    };
    var kind = (attrs & System.Reflection.TypeAttributes.Interface) != 0 ? "interface"
             : baseName == "Enum" ? "enum"
             : baseName == "MulticastDelegate" ? "delegate"
             : baseName == "ValueType" ? "struct" : "class";
    lines.Add($"type {ns}.{name} {kind}");
    foreach (var fh in t.GetFields())
    {
        var f = md.GetFieldDefinition(fh);
        var fn = md.GetString(f.Name);
        if (fn == "value__") continue;
        lines.Add($"field {ns}.{name}.{fn}");
    }
    foreach (var mh in t.GetMethods())
    {
        var m = md.GetMethodDefinition(mh);
        var mn = md.GetString(m.Name);
        if (mn is ".ctor" or ".cctor") continue;
        lines.Add($"method {ns}.{name}.{mn}");
    }
}
lines.Sort(StringComparer.Ordinal);
foreach (var l in lines) Console.WriteLine(l);
return 0;
