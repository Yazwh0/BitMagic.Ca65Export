using BitMagic.Ca65Export;

// bmca65 <generated.bmasm> <output.s> --segment Name=CA65NAME ... --export Bm:name=ca65name ...
if (args.Length < 2)
{
    Console.Error.WriteLine("bmca65 <generated.bmasm> <output.s> --segment Name=CA65NAME ... --export Bm:name=ca65name ...");
    return 1;
}

var input = args[0];
var output = args[1];
var segments = new List<Ca65Exporter.SegmentMap>();
var exports = new List<Ca65Exporter.ExportName>();

for (var i = 2; i < args.Length; i++)
{
    if (i + 1 >= args.Length)
    {
        Console.Error.WriteLine($"'{args[i]}' needs a value.");
        return 1;
    }

    var parts = args[i + 1].Split('=', 2);
    if (parts.Length != 2)
    {
        Console.Error.WriteLine($"'{args[i + 1]}' should be name=value.");
        return 1;
    }

    switch (args[i])
    {
        case "--segment":
            segments.Add(new(parts[0], parts[1]));
            break;
        case "--export":
            exports.Add(new(parts[0], parts[1]));
            break;
        default:
            Console.Error.WriteLine($"Unknown option '{args[i]}'.");
            return 1;
    }

    i++;
}

try
{
    var exporter = new Ca65Exporter(Path.GetFullPath(input), File.ReadAllText(input), segments, exports);
    File.WriteAllText(output, await exporter.Write());
    Console.WriteLine($"Wrote {output}.");
    return 0;
}
catch (Ca65ExportException e)
{
    Console.Error.WriteLine($"ERROR: {e.Message}");
    return 2;
}
