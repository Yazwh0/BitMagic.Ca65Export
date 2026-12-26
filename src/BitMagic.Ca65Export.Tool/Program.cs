using BitMagic.Ca65Export;
using BitMagic.Ca65Export.Tool;

const string usage =
@"bmca65 <project.json | generated.bmasm> <output.s> [options]

  project.json      builds the project, C# templates included, then exports it. Line info points at the .bmasm files.
  generated.bmasm   exports a file the template engine already made (saveGeneratedBmasm).

  --segment Name=CA65NAME   a BitMagic segment and the ca65 segment to write it to, eg Bss=BSS
  --export name=ca65name    a BitMagic name for ca65 code to import, eg Main:lz4_init=lz4_init
  --file src/main.bmasm     with a project that builds more than one BitMagic file, which to export
  --verify                  assemble and link the output where BitMagic built it, and check it's the same
  --cc65 folder             where ca65 and ld65 are, for --verify, if they aren't on the PATH";

if (args.Length < 2)
{
    Console.Error.WriteLine(usage);
    return 1;
}

var input = args[0];
var output = args[1];
string? file = null;
string? cc65 = null;
var verify = false;
var segments = new List<Ca65Exporter.SegmentMap>();
var exports = new List<Ca65Exporter.ExportName>();

for (var i = 2; i < args.Length; i++)
{
    var option = args[i];

    if (option == "--verify")
    {
        verify = true;
        continue;
    }

    if (i + 1 >= args.Length)
    {
        Console.Error.WriteLine($"'{option}' needs a value.");
        return 1;
    }

    var value = args[++i];

    switch (option)
    {
        case "--file":
            file = value;
            continue;
        case "--cc65":
            cc65 = value;
            continue;
    }

    var parts = value.Split('=', 2);
    if (parts.Length != 2)
    {
        Console.Error.WriteLine($"'{value}' should be name=value.");
        return 1;
    }

    switch (option)
    {
        case "--segment":
            segments.Add(new(parts[0], parts[1]));
            break;
        case "--export":
            exports.Add(new(parts[0], parts[1]));
            break;
        default:
            Console.Error.WriteLine($"Unknown option '{option}'.\n\n{usage}");
            return 1;
    }
}

try
{
    // the line info's paths are relative to the .s, so it can move with the files it refers to
    var pathBase = Path.GetDirectoryName(Path.GetFullPath(output))!;
    var (text, images) = input.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ?
        await ProjectExport.Export(input, file, pathBase, segments, exports) :
        await ProjectExport.Run(new Ca65Exporter(Path.GetFullPath(input), File.ReadAllText(input), segments, exports), pathBase);

    File.WriteAllText(output, text);
    Console.WriteLine($"Wrote {output}.");

    if (verify)
        foreach (var line in Ca65Verify.Check(output, images, cc65))
            Console.WriteLine(line);

    return 0;
}
catch (Ca65ExportException e)
{
    Console.Error.WriteLine($"ERROR: {e.Message}");
    return 2;
}
