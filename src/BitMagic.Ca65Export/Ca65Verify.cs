using System.Diagnostics;
using System.Text;

namespace BitMagic.Ca65Export;

/// <summary>
/// Checks an export: assembles it with ca65, links it with ld65 at the addresses BitMagic built it for, and compares
/// each segment's bytes with BitMagic's. They should be the same, byte for byte.
/// </summary>
public static class Ca65Verify
{
    /// <param name="cc65Folder">Where ca65 and ld65 are, or null for the PATH.</param>
    /// <returns>A line for each segment checked.</returns>
    public static IReadOnlyList<string> Check(string sourceFile, IReadOnlyList<Ca65Exporter.SegmentImage> images, string? cc65Folder)
    {
        var checkedSegments = new List<string>();
        var folder = Path.Combine(Path.GetTempPath(), "bmca65-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);

        try
        {
            var obj = Path.Combine(folder, "export.o");
            Run(Tool(cc65Folder, "ca65"), $"-o \"{obj}\" \"{Path.GetFullPath(sourceFile)}\"");

            // a memory area for each segment, where BitMagic put it, each written to a file of its own
            var config = new StringBuilder();
            config.AppendLine("MEMORY {");
            for (var i = 0; i < images.Count; i++)
            {
                var image = images[i];
                var file = image.HasData ? $"\"{Path.Combine(folder, $"segment{i}.bin").Replace('\\', '/')}\"" : "\"\"";
                config.AppendLine($"    M{i}: start = ${image.Start:X4}, size = ${Math.Max(image.Bytes.Length, 1):X4}, file = {file};");
            }
            config.AppendLine("}");
            config.AppendLine("SEGMENTS {");
            for (var i = 0; i < images.Count; i++)
            {
                var image = images[i];
                var type = image.Start < 0x100 ? "zp" : image.HasData ? "ro" : "bss";
                config.AppendLine($"    {image.Ca65Name}: load = M{i}, type = {type};");
            }
            config.AppendLine("}");

            var cfg = Path.Combine(folder, "verify.cfg");
            File.WriteAllText(cfg, config.ToString());
            Run(Tool(cc65Folder, "ld65"), $"-C \"{cfg}\" -o \"{Path.Combine(folder, "unused.bin")}\" \"{obj}\"");

            for (var i = 0; i < images.Count; i++)
            {
                var image = images[i];
                if (!image.HasData)
                    continue;

                var linked = File.ReadAllBytes(Path.Combine(folder, $"segment{i}.bin"));
                if (linked.Length != image.Bytes.Length)
                    throw new Ca65ExportException($"Verify: segment {image.Ca65Name} links to {linked.Length} bytes, but BitMagic built {image.Bytes.Length}.");

                for (var b = 0; b < linked.Length; b++)
                {
                    if (linked[b] != image.Bytes[b])
                        throw new Ca65ExportException($"Verify: segment {image.Ca65Name} differs at ${image.Start + b:X4}: ld65 has ${linked[b]:X2}, BitMagic ${image.Bytes[b]:X2}.");
                }

                checkedSegments.Add($"Verified {image.Ca65Name}: {linked.Length} bytes, the same as BitMagic's.");
            }

            return checkedSegments;
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private static string Tool(string? folder, string name) =>
        folder == null ? name : Path.Combine(folder, name);

    private static void Run(string program, string arguments)
    {
        var info = new ProcessStartInfo(program, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new Ca65ExportException($"Verify: couldn't start {program}.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new Ca65ExportException($"Verify: couldn't find {program}. Put cc65's bin folder on the PATH, or give it with --cc65.");
        }

        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
            throw new Ca65ExportException($"Verify: {Path.GetFileName(program)} failed:\n{output.Trim()}");
    }
}
