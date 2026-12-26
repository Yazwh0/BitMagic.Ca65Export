using BitMagic.Common;
using BitMagic.Compiler;
using BitMagic.Compiler.Files;
using System.Text;
using System.Text.RegularExpressions;

namespace BitMagic.Ca65Export;

/// <summary>
/// Turns a BitMagic library, as the template engine left it (the generated bmasm), into ca65 source.
///
/// The code is compiled as it is, then again with each segment moved. Every byte that moves with a segment is an
/// address in it, so it's written as that segment's start plus an offset, and ld65 can put the segment anywhere.
/// Everything else is written as the value the compiler worked out. Instructions keep their opcode and addressing
/// mode, with a: and z: so ca65 picks the same size, and branches go to labels.
/// </summary>
public class Ca65Exporter
{
    /// <param name="Name">The BitMagic segment, as in the generated bmasm.</param>
    /// <param name="Ca65Name">The ca65 segment to write it to, eg CODE, BSS, ZEROPAGE.</param>
    public record SegmentMap(string Name, string Ca65Name);

    /// <param name="Name">The BitMagic name, eg Main:lz4_init.</param>
    /// <param name="Ca65Name">The name ca65 code imports it as.</param>
    public record ExportName(string Name, string Ca65Name);

    private readonly string _sourceName;
    private readonly string _source;
    private readonly IReadOnlyList<SegmentMap> _segments;
    private readonly IReadOnlyList<ExportName> _exports;

    public Ca65Exporter(string sourceName, string source, IReadOnlyList<SegmentMap> segments, IReadOnlyList<ExportName> exports)
    {
        _sourceName = sourceName;
        _source = source;
        _segments = segments;
        _exports = exports;
    }

    // a build, and the code and data in it by the line of the generated bmasm they came from
    private record Build(CompileResult Result, Dictionary<int, IOutputData> Lines);

    private static int Shift(string segment, int start) => start < 0x100 ? 0x1e : 0x0301;

    public async Task<string> Write()
    {
        var baseBuild = await Compile(_source);

        // one build for each segment, with just that segment moved
        var moved = new Dictionary<string, (Build Build, int Shift)>();
        foreach (var segment in _segments)
        {
            var start = SegmentOf(baseBuild, segment.Name).StartAddress;
            var shift = Shift(segment.Name, start);
            moved[segment.Name] = (await Compile(MoveSegment(_source, segment.Name, start + shift)), shift);
        }

        return new Writer(this, baseBuild, moved).Write();
    }

    private static Segment SegmentOf(Build build, string name) =>
        build.Result.State.Segments.TryGetValue(name, out var segment) ? segment : throw new Ca65ExportException($"There's no segment '{name}' in the build.");

    // Changes the address on the line that defines the segment: '.segmentdefine Name, $addr' or '.segment Name, $addr'
    private static string MoveSegment(string source, string name, int address)
    {
        var regex = new Regex(@"^(\s*\.segment(?:define)?\s+" + Regex.Escape(name) + @"\s*,?\s*)\$[0-9A-Fa-f]+", RegexOptions.Multiline);
        if (!regex.IsMatch(source))
            throw new Ca65ExportException($"Segment '{name}' needs an address on the line that defines it, eg '.segmentdefine {name}, $0400', so it can be moved.");

        return regex.Replace(source, m => m.Groups[1].Value + "$" + address.ToString("X4"), 1);
    }

    private async Task<Build> Compile(string source)
    {
        var project = new Project { Code = new StaticTextFile(source, _sourceName) };
        var compiler = new Compiler.Compiler(project, new DebugActionManager(), new QuietLogger());
        var result = await compiler.Compile();

        var lines = new Dictionary<int, IOutputData>();
        foreach (var segment in result.State.Segments.Values)
            foreach (var procedure in segment.DefaultProcedure.Values)
                AddLines(procedure, lines);

        return new Build(result, lines);
    }

    private static void AddLines(Procedure procedure, Dictionary<int, IOutputData> lines)
    {
        foreach (var data in procedure.Data.Where(d => d.Data.Length != 0))
            lines.TryAdd(data.Source.LineNumber, data);

        foreach (var child in procedure.Procedures)
            AddLines(child, lines);
    }

    private class Writer
    {
        private readonly Ca65Exporter _exporter;
        private readonly Build _base;
        private readonly Dictionary<string, (Build Build, int Shift)> _moved;
        private readonly List<(SegmentMap Map, int Start, int End)> _ranges = new();

        public Writer(Ca65Exporter exporter, Build baseBuild, Dictionary<string, (Build Build, int Shift)> moved)
        {
            _exporter = exporter;
            _base = baseBuild;
            _moved = moved;

            foreach (var map in exporter._segments)
            {
                var segment = SegmentOf(baseBuild, map.Name);
                _ranges.Add((map, segment.StartAddress, segment.Address));
            }
        }

        private static string Symbol(SegmentMap map) => $"__bm_{map.Name}";

        private string SourcePath => _exporter._sourceName.Replace("\\", "/");

        private (SegmentMap Map, int Start, int End)? RangeOf(int address) =>
            _ranges.Cast<(SegmentMap, int, int)?>().FirstOrDefault(r => address >= r!.Value.Item2 && address < r.Value.Item3);

        public string Write()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"; Made by BitMagic.Ca65Export from {Path.GetFileName(_exporter._sourceName)}. Rebuild rather than edit.");
            sb.AppendLine(".setcpu \"65C02\"");

            // the source the line info refers to; ca65 needs it declared first
            var file = new FileInfo(_exporter._sourceName);
            var size = file.Exists ? file.Length : 0;
            var modified = file.Exists ? new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds() : 0;
            sb.AppendLine($".dbg file, \"{SourcePath}\", {size}, {modified}");
            sb.AppendLine();

            foreach (var export in _exporter._exports)
                sb.AppendLine($".export {export.Ca65Name}");

            foreach (var range in _ranges)
                WriteSegment(sb, range);

            sb.AppendLine();
            sb.AppendLine("; the exports, as places in the segments above");
            foreach (var export in _exporter._exports)
                sb.AppendLine($"{export.Ca65Name} := {Relocation(FindExport(export))}");

            return sb.ToString();
        }

        private int FindExport(ExportName export)
        {
            var matches = _base.Result.State.Globals.GetChildVariables("App")
                .Where(i => i.Name == $"App:{export.Name}" || i.Name.EndsWith($":{export.Name}"))
                .ToList();

            return matches.Count switch
            {
                1 => matches[0].Value.Value,
                0 => throw new Ca65ExportException($"Export '{export.Name}' isn't a name in the build."),
                _ => throw new Ca65ExportException($"Export '{export.Name}' could be any of {string.Join(", ", matches.Select(i => i.Name))}.")
            };
        }

        // an address in one of the segments, as the segment's start plus an offset
        private string Relocation(int address)
        {
            var range = RangeOf(address) ?? throw new Ca65ExportException($"${address:X4} isn't in any of the exported segments.");
            var offset = address - range.Start;
            return offset == 0 ? Symbol(range.Map) : $"{Symbol(range.Map)} + ${offset:X4}";
        }

        private void WriteSegment(StringBuilder sb, (SegmentMap Map, int Start, int End) range)
        {
            sb.AppendLine();
            sb.AppendLine($".segment \"{range.Map.Ca65Name}\"");
            sb.AppendLine($"{Symbol(range.Map)}:");

            var lines = _base.Lines
                .Where(l => l.Value.Address >= range.Start && l.Value.Address < range.End)
                .OrderBy(l => l.Value.Address)
                .ToList();

            // where branches go, so they can be labels
            var targets = new HashSet<int>();
            foreach (var (_, data) in lines)
            {
                if (data is Line line && BranchTarget(line) is int target)
                    targets.Add(target);
            }

            var address = range.Start;
            foreach (var (lineNumber, data) in lines)
            {
                if (data.Address > address)
                    sb.AppendLine($"    .res {data.Address - address}");

                if (data.Address < address)
                    throw new Ca65ExportException($"Line {lineNumber} overlaps the line before it.");

                address = data.Address;

                if (targets.Contains(address))
                    sb.AppendLine($"{Label(address)}:");

                sb.AppendLine($"    .dbg line, \"{SourcePath}\", {lineNumber}");

                var text = data switch
                {
                    Line line => Instruction(lineNumber, line),
                    DataLine dataLine => Data(lineNumber, dataLine),
                    _ => Bytes(data.Data)
                };

                sb.AppendLine($"    {text,-40}; {SourceText(data)}");
                address += data.Data.Length;
            }

            // padvars after the last line, eg all of a BSS segment
            if (range.End > address)
                sb.AppendLine($"    .res {range.End - address}");
        }

        private static string Label(int address) => $"L{address:X4}";

        private static string SourceText(IOutputData data)
        {
            var lines = data.Source.Source.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? "" : lines[^1];
        }

        private static string Bytes(IEnumerable<byte> bytes) => ".byte " + string.Join(", ", bytes.Select(b => $"${b:X2}"));

        private static int? BranchTarget(Line line) => line.AccessMode switch
        {
            AccessMode.Relative => line.Address + 2 + (sbyte)line.Data[1],
            AccessMode.ZerpPageRel => line.Address + 3 + (sbyte)line.Data[2],
            _ => null
        };

        private string Instruction(int lineNumber, Line line)
        {
            var op = line.OpCode.Code.ToLowerInvariant();

            string Operand(int bytes) => Value(lineNumber, line, 1, bytes);

            return line.AccessMode switch
            {
                AccessMode.Implied => op,
                AccessMode.Accumulator => $"{op} a",
                AccessMode.Immediate => $"{op} #{ImmediateValue(lineNumber, line)}",
                AccessMode.ZeroPage => $"{op} z:{Operand(1)}",
                AccessMode.ZeroPageX => $"{op} z:{Operand(1)}, x",
                AccessMode.ZeroPageY => $"{op} z:{Operand(1)}, y",
                AccessMode.Absolute => $"{op} a:{Operand(2)}",
                AccessMode.AbsoluteX => $"{op} a:{Operand(2)}, x",
                AccessMode.AbsoluteY => $"{op} a:{Operand(2)}, y",
                AccessMode.Indirect => $"{op} ({Operand(2)})",
                AccessMode.IndAbsoluteX => $"{op} ({Operand(2)}, x)",
                AccessMode.IndirectX => $"{op} ({Operand(1)}, x)",
                AccessMode.IndirectY => $"{op} ({Operand(1)}), y",
                AccessMode.ZeroPageIndirect => $"{op} ({Operand(1)})",
                AccessMode.Relative => $"{op} {BranchLabel(lineNumber, line)}",
                AccessMode.ZerpPageRel => $"{op} {Operand(1)}, {BranchLabel(lineNumber, line)}",
                _ => throw new Ca65ExportException($"Line {lineNumber}: addressing mode {line.AccessMode} isn't handled.")
            };
        }

        private string BranchLabel(int lineNumber, Line line)
        {
            var target = BranchTarget(line)!.Value;
            if (RangeOf(target)?.Start != RangeOf(line.Address)?.Start)
                throw new Ca65ExportException($"Line {lineNumber}: a branch out of its segment.");

            return Label(target);
        }

        // The operand bytes at 'offset': as is if they don't move with any segment, otherwise the segment plus an offset.
        private string Value(int lineNumber, IOutputData data, int offset, int bytes)
        {
            var value = Read(data.Data, offset, bytes);
            var moves = Moves(lineNumber, offset, bytes, value);

            if (moves == null)
                return bytes == 1 ? $"${value:X2}" : $"${value:X4}";

            return Relocation(value);
        }

        private static int Read(byte[] data, int offset, int bytes) => bytes == 1 ? data[offset] : data[offset] | (data[offset + 1] << 8);

        // Which segment the value moves with, if any. An error if it moves, but not by a segment's shift.
        private string? Moves(int lineNumber, int offset, int bytes, int value)
        {
            string? found = null;
            var mask = bytes == 1 ? 0xff : 0xffff;

            foreach (var (name, (build, shift)) in _moved)
            {
                if (!build.Lines.TryGetValue(lineNumber, out var other))
                    throw new Ca65ExportException($"Line {lineNumber} isn't in the build with '{name}' moved.");

                var otherValue = Read(other.Data, offset, bytes);
                if (otherValue == value)
                    continue;

                if (((otherValue - value) & mask) != (shift & mask) || found != null)
                    throw new Ca65ExportException($"Line {lineNumber}: a value that changes with where the code is, but isn't an address in one segment plus a constant: '{SourceText(other)}'.");

                found = name;
            }

            return found;
        }

        // #$12, or for the low or high byte of an address, #<(segment + offset). The byte alone doesn't give the whole
        // address, so the expression after the < or > is worked out again in full.
        private string ImmediateValue(int lineNumber, Line line)
        {
            var value = line.Data[1];

            // a byte of an address moves by that byte of the shift, so only ask whether it changes; the whole
            // expression is checked below
            if (!_moved.Values.Any(m => m.Build.Lines.TryGetValue(lineNumber, out var other) && other.Data[1] != value))
                return $"${value:X2}";

            var operand = line.Params;
            var idx = operand.LastIndexOf(": ", StringComparison.Ordinal);
            if (idx != -1)
                operand = operand[(idx + 2)..];
            operand = operand.Trim().TrimStart('#').Trim();

            if (operand.Length == 0 || operand[0] is not ('<' or '>'))
                throw new Ca65ExportException($"Line {lineNumber}: an immediate that changes with where the code is, but isn't '#<' or '#>' of an address: '{SourceText(line)}'.");

            var selector = operand[0];
            var expression = operand[1..].Trim();

            var full = Evaluate(_base, lineNumber, expression);

            foreach (var (name, (build, shift)) in _moved)
            {
                var other = Evaluate(build, lineNumber, expression);
                if (other == full)
                    continue;

                if (other - full != shift)
                    throw new Ca65ExportException($"Line {lineNumber}: '{expression}' changes with where the code is, but isn't an address in one segment plus a constant.");
            }

            return $"{selector}({Relocation(full)})";
        }

        private static int Evaluate(Build build, int lineNumber, string expression)
        {
            var line = (Line)build.Lines[lineNumber];
            var evaluator = build.Result.State.CreateEvaluator();
            var (value, requiresReval) = evaluator.Evaluate(expression, line.Source, line.Procedure.Variables, line.Address, true);

            if (requiresReval)
                throw new Ca65ExportException($"Line {lineNumber}: couldn't work out '{expression}' again.");

            return value;
        }

        // .byte as is; .word, a word at a time, so each can be an address
        private string Data(int lineNumber, DataLine data)
        {
            var isWord = SourceText(data).TrimStart().StartsWith(".word", StringComparison.OrdinalIgnoreCase);

            if (!isWord)
            {
                for (var i = 0; i < data.Data.Length; i++)
                {
                    if (Moves(lineNumber, i, 1, data.Data[i]) != null)
                        throw new Ca65ExportException($"Line {lineNumber}: a byte that changes with where the code is. Not handled yet: '{SourceText(data)}'.");
                }

                return Bytes(data.Data);
            }

            var words = new List<string>();
            for (var i = 0; i + 1 < data.Data.Length; i += 2)
                words.Add(Value(lineNumber, data, i, 2));

            return ".word " + string.Join(", ", words);
        }
    }

    private class QuietLogger : IEmulatorLogger
    {
        public void Log(string message) { }
        public void LogLine(string message) { }
        public void LogError(string message) { }
        public void LogError(string message, ISourceFile source, int lineNumber) { }
    }
}

public class Ca65ExportException(string message) : Exception(message);
