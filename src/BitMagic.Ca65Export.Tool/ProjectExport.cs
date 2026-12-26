using BitMagic.Common;
using BitMagic.X16Debugger;
using BitMagic.X16Debugger.Builder;

namespace BitMagic.Ca65Export.Tool;

/// <summary>
/// Builds a BitMagic project, the C# templates included, and exports one of its files. The line info then points at
/// the original .bmasm files rather than the generated one.
/// </summary>
internal static class ProjectExport
{
    public static async Task<(string Text, IReadOnlyList<Ca65Exporter.SegmentImage> Images)> Export(string projectFile, string? sourceFile, string pathBase, IReadOnlyList<Ca65Exporter.SegmentMap> segments,
        IReadOnlyList<Ca65Exporter.ExportName> exports)
    {
        var projectPath = Path.GetFullPath(projectFile);
        var folder = Path.GetDirectoryName(projectPath)!;

        var project = X16DebugProject.Load(projectPath, folder);
        var logger = new BuildLogger();
        var snapshot = ProjectBuilderFactory.TryBuildUnits(project, folder, logger)
            ?? throw new Ca65ExportException($"The project didn't build:\n{logger.Text.TrimEnd()}");

        var units = snapshot.Units;
        var unit = sourceFile == null ?
            (units.Count == 1 ? units[0] : throw new Ca65ExportException($"The project builds {units.Count} BitMagic files, so say which with --file: {string.Join(", ", units.Select(u => u.SourcePath))}.")) :
            units.FirstOrDefault(u => SamePath(u.SourcePath, Path.GetFullPath(Path.Combine(folder, sourceFile))))
                ?? throw new Ca65ExportException($"'{sourceFile}' isn't one of the project's BitMagic files: {string.Join(", ", units.Select(u => u.SourcePath))}.");

        var generated = unit.Generated;
        if (generated == null)
            return await Run(new Ca65Exporter(unit.SourcePath, File.ReadAllText(unit.SourcePath), segments, exports), pathBase);

        // what the template engine made, with each line traced back to the file and line it came from
        var source = string.Join("\n", generated.Content);
        (string File, int Line)? Map(int line)
        {
            if (line < 1 || line > generated.ParentMap.Count)
                return null;

            var map = generated.ParentMap[line - 1];
            if (map.relativeId < 0 || map.relativeId >= generated.Parents.Count || map.relativeLineNumber < 0)
                return null;

            return (Path.GetFullPath(generated.Parents[map.relativeId].Path), map.relativeLineNumber + 1);
        }

        var generatedName = Path.ChangeExtension(unit.SourcePath, ".generated.bmasm");
        return await Run(new Ca65Exporter(generatedName, source, segments, exports, Map), pathBase);
    }

    public static async Task<(string Text, IReadOnlyList<Ca65Exporter.SegmentImage> Images)> Run(Ca65Exporter exporter, string pathBase)
    {
        exporter.PathBase = pathBase;
        var text = await exporter.Write();
        return (text, exporter.Images);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    // Keeps what the build says, to show if it fails.
    private class BuildLogger : IEmulatorLogger
    {
        private readonly System.Text.StringBuilder _text = new();

        public string Text => _text.ToString();

        public void Log(string message) => _text.Append(message);
        public void LogLine(string message) => _text.AppendLine(message);
        public void LogError(string message) => _text.AppendLine(message);
        public void LogError(string message, ISourceFile source, int lineNumber) => _text.AppendLine($"{source.Path}({lineNumber}): {message}");
    }
}
