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

    // where a line of the source (1 based) came from, eg the original .bmasm a template generated it from
    private readonly Func<int, (string File, int Line)?>? _lineMap;

    /// <summary>
    /// The folder the line info's paths are relative to, usually where the .s is written. Null for paths as they are.
    /// </summary>
    public string? PathBase { get; set; }

    /// <param name="lineMap">Where a line of <paramref name="source"/> (1 based) came from, for the line info. Null, or
    /// a null for a line, puts the line info on <paramref name="sourceName"/> itself.</param>
    public Ca65Exporter(string sourceName, string source, IReadOnlyList<SegmentMap> segments, IReadOnlyList<ExportName> exports,
        Func<int, (string File, int Line)?>? lineMap = null)
    {
        _lineMap = lineMap;
        _sourceName = sourceName;
        _source = source;
        _segments = segments;
        _exports = exports;
    }

    // a build, and the code and data in it by the line of the generated bmasm they came from
    private record Build(CompileResult Result, Dictionary<int, IOutputData> Lines);

    // How far to move a segment to find its addresses. Both bytes of an address change (low byte by 1, high by 3) so
    // each byte shows up. A segment with .align moves by a multiple of it, so its layout stays the same; past 256 the
    // low byte can't change, but then it doesn't change once linked either, as ld65 aligns the segment too.
    private static int Shift(int start, int align)
    {
        var shift = start < 0x100 ? 0x1e : 0x0301;
        return align > 1 ? (shift + align - 1) / align * align : shift;
    }

    public async Task<string> Write()
    {
        var baseBuild = await Compile(_source);

        // A segment that isn't exported would stay where BitMagic put it, and anything referring to it would be fixed
        // to that address without a word. So every segment with something in it has to be exported.
        foreach (var segment in baseBuild.Result.State.Segments.Values)
        {
            if (segment.Address > segment.StartAddress && !_segments.Any(s => s.Name == segment.Name))
                throw new Ca65ExportException($"Segment '{segment.Name}' has code, data or variables, but isn't exported. Add it, eg --segment {segment.Name}=CODE.");
        }

        var aligns = Alignments(baseBuild);

        // one build for each segment, with just that segment moved
        var moved = new Dictionary<string, (Build Build, int Shift)>();
        foreach (var segment in _segments)
        {
            var start = SegmentOf(baseBuild, segment.Name).StartAddress;
            var shift = Shift(start, aligns.GetValueOrDefault(segment.Name, 1));
            moved[segment.Name] = (await Compile(MoveSegment(_source, segment.Name, start + shift)), shift);
        }

        Images = _segments.Select(s => Image(baseBuild, s)).ToList();

        return new Writer(this, baseBuild, moved, aligns).Write();
    }

    /// <param name="Start">Where BitMagic built the segment.</param>
    /// <param name="Bytes">What BitMagic built, with any gaps as 0, as ca65's .res makes them.</param>
    /// <param name="HasData">False for a segment of only .padvars, which ld65 writes nothing for.</param>
    public record SegmentImage(string Ca65Name, int Start, byte[] Bytes, bool HasData);

    /// <summary>
    /// What BitMagic built for each segment, after <see cref="Write"/>, to check a link of the ca65 output against.
    /// </summary>
    public IReadOnlyList<SegmentImage> Images { get; private set; } = [];

    private static SegmentImage Image(Build build, SegmentMap map)
    {
        var segment = SegmentOf(build, map.Name);
        var bytes = new byte[segment.Address - segment.StartAddress];
        var hasData = false;

        foreach (var data in build.Lines.Values.Where(l => l.Address >= segment.StartAddress && l.Address < segment.Address))
        {
            data.Data.CopyTo(bytes, data.Address - segment.StartAddress);
            hasData = true;
        }

        return new SegmentImage(map.Ca65Name, segment.StartAddress, bytes, hasData);
    }

    private static readonly Regex _align = new(@"^\s*\.align\s+(?<value>[$%]?[0-9A-Fa-f]+)\s*(;.*)?$", RegexOptions.IgnoreCase);

    // The largest .align in each segment. An .align emits nothing, so its segment is the one the next line's code or
    // data is in.
    private Dictionary<string, int> Alignments(Build build)
    {
        var aligns = new Dictionary<string, int>();
        var lines = _source.Split('\n');
        var ordered = build.Lines.OrderBy(i => i.Key).ToList();

        for (var i = 0; i < lines.Length; i++)
        {
            var match = _align.Match(lines[i].TrimEnd('\r'));
            if (!match.Success)
                continue;

            var value = match.Groups["value"].Value;
            var align = value[0] switch
            {
                '$' => Convert.ToInt32(value[1..], 16),
                '%' => Convert.ToInt32(value[1..], 2),
                _ => int.Parse(value)
            };

            if (align <= 1)
                continue;

            if ((align & (align - 1)) != 0)
                throw new Ca65ExportException($"Line {i + 1}: .align {align} isn't a power of two, which ld65 needs.");

            var next = ordered.FirstOrDefault(l => l.Key > i + 1).Value;
            if (next == null)
                continue;

            var segment = _segments
                .Select(s => SegmentOf(build, s.Name))
                .FirstOrDefault(s => next.Address >= s.StartAddress && next.Address < s.Address);

            if (segment == null)
                continue;

            if (segment.StartAddress % align != 0)
                throw new Ca65ExportException($"Line {i + 1}: .align {align} in segment '{segment.Name}', which starts at ${segment.StartAddress:X4}. Start it on a multiple of {align}, so the layout is the same wherever ld65 puts it.");

            aligns[segment.Name] = Math.Max(aligns.GetValueOrDefault(segment.Name, 1), align);
        }

        return aligns;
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

        private readonly Dictionary<string, int> _aligns;

        public Writer(Ca65Exporter exporter, Build baseBuild, Dictionary<string, (Build Build, int Shift)> moved, Dictionary<string, int> aligns)
        {
            _exporter = exporter;
            _base = baseBuild;
            _moved = moved;
            _aligns = aligns;

            foreach (var map in exporter._segments)
            {
                var segment = SegmentOf(baseBuild, map.Name);
                _ranges.Add((map, segment.StartAddress, segment.Address));
            }
        }

        private static string Symbol(SegmentMap map) => $"__bm_{map.Name}";

        // a path for the line info: relative to PathBase if there is one, with / as ca65 and the debug info expect
        private string DbgPath(string path) =>
            (_exporter.PathBase != null && Path.IsPathRooted(path) ? Path.GetRelativePath(_exporter.PathBase, path) : path).Replace("\\", "/");

        // the segments cc65's own configs have, eg cx16.cfg and cx16-asm.cfg
        private static readonly HashSet<string> _stockSegments = new(StringComparer.Ordinal) { "CODE", "RODATA", "DATA", "BSS", "ZEROPAGE", "ONCE", "LOWCODE" };

        // A segment that isn't one of cc65's own, or needs alignment, needs a line in the ld65 config. Written as a
        // comment to copy, named after cx16.cfg's memory areas.
        private void WriteConfigNotes(StringBuilder sb)
        {
            var notes = new List<string>();
            foreach (var (map, start, _) in _ranges)
            {
                var align = _aligns.GetValueOrDefault(map.Name, 1);
                if (_stockSegments.Contains(map.Ca65Name) && align == 1)
                    continue;

                var hasData = _base.Lines.Values.Any(l => RangeOf(l.Address)?.Map == map);
                var (load, type) = start < 0x100 ? ("ZP", "zp") : ("MAIN", hasData ? "ro" : "bss");
                var alignText = align > 1 ? $", align = ${align:X}" : "";

                notes.Add($";     {map.Ca65Name}: load = {load}, type = {type}{alignText};");
            }

            if (notes.Count == 0)
                return;

            sb.AppendLine(";");
            sb.AppendLine("; The ld65 config needs these in its SEGMENTS, with the load areas changed to suit it:");
            foreach (var note in notes)
                sb.AppendLine(note);
        }

        // the files the line info refers to, in the order they're first used
        private readonly List<string> _files = new();

        // a line of the source, as the file and line it came from
        private (string File, int Line) Location(int lineNumber)
        {
            var location = _exporter._lineMap?.Invoke(lineNumber) ?? (_exporter._sourceName, lineNumber);

            if (!_files.Contains(location.File))
                _files.Add(location.File);

            return location;
        }

        private (SegmentMap Map, int Start, int End)? RangeOf(int address) =>
            _ranges.Cast<(SegmentMap, int, int)?>().FirstOrDefault(r => address >= r!.Value.Item2 && address < r.Value.Item3);

        public string Write()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"; Made by BitMagic.Ca65Export from {Path.GetFileName(_exporter._sourceName)}. Rebuild rather than edit.");
            sb.AppendLine(".setcpu \"65C02\"");
            WriteConfigNotes(sb);

            // the segments first, to find which files the line info refers to
            var body = new StringBuilder();
            foreach (var range in _ranges)
                WriteSegment(body, range);

            // ca65 needs each file declared before line info refers to it
            foreach (var path in _files)
            {
                var file = new FileInfo(path);
                var size = file.Exists ? file.Length : 0;
                var modified = file.Exists ? new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds() : 0;
                sb.AppendLine($".dbg file, \"{DbgPath(path)}\", {size}, {modified}");
            }
            sb.AppendLine();

            foreach (var export in _exporter._exports)
                sb.AppendLine($".export {export.Ca65Name}");

            sb.Append(body);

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
            return Relocation(address, range.Map.Name);
        }

        // An address that moves with the segment, as its start plus an offset. The address can be past the segment's
        // end, eg 'table + $40', or a proc's endproc.
        private string Relocation(int address, string segment)
        {
            var range = _ranges.First(r => r.Map.Name == segment);
            var offset = address - range.Start;
            return offset == 0 ? Symbol(range.Map) : offset > 0 ? $"{Symbol(range.Map)} + ${offset:X4}" : $"{Symbol(range.Map)} - ${-offset:X4}";
        }

        private void WriteSegment(StringBuilder sb, (SegmentMap Map, int Start, int End) range)
        {
            sb.AppendLine();
            sb.AppendLine($".segment \"{range.Map.Ca65Name}\"");
            // the segment starts on its alignment, so everything in it keeps the alignment it had
            if (_aligns.TryGetValue(range.Map.Name, out var align))
                sb.AppendLine($"    .align {align}");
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

                var (sourceFile, sourceLine) = Location(lineNumber);
                sb.AppendLine($"    .dbg line, \"{DbgPath(sourceFile)}\", {sourceLine}");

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

        private static int? BranchTarget(Line line) =>
            line.AccessMode == AccessMode.Relative ? line.Address + 2 + (sbyte)line.Data[1] :
            line.AccessMode == AccessMode.ZerpPageRel ? line.Address + 3 + (sbyte)line.Data[2] :
            null;

        private string Instruction(int lineNumber, Line line)
        {
            var op = line.OpCode.Code.ToLowerInvariant();

            string Operand(int bytes) => Value(lineNumber, line, 1, bytes);

            var mode = line.AccessMode;
            return mode switch
            {
                _ when mode == AccessMode.Implied => op,
                _ when mode == AccessMode.Accumulator => $"{op} a",
                _ when mode == AccessMode.Immediate => $"{op} #{ImmediateValue(lineNumber, line)}",
                _ when mode == AccessMode.ZeroPage => $"{op} z:{Operand(1)}",
                _ when mode == AccessMode.ZeroPageX => $"{op} z:{Operand(1)}, x",
                _ when mode == AccessMode.ZeroPageY => $"{op} z:{Operand(1)}, y",
                _ when mode == AccessMode.Absolute => $"{op} a:{Operand(2)}",
                _ when mode == AccessMode.AbsoluteX => $"{op} a:{Operand(2)}, x",
                _ when mode == AccessMode.AbsoluteY => $"{op} a:{Operand(2)}, y",
                _ when mode == AccessMode.Indirect => $"{op} ({Operand(2)})",
                _ when mode == AccessMode.IndAbsoluteX => $"{op} ({Operand(2)}, x)",
                _ when mode == AccessMode.IndirectX => $"{op} ({Operand(1)}, x)",
                _ when mode == AccessMode.IndirectY => $"{op} ({Operand(1)}), y",
                _ when mode == AccessMode.ZeroPageIndirect => $"{op} ({Operand(1)})",
                _ when mode == AccessMode.Relative => $"{op} {BranchLabel(lineNumber, line)}",
                _ when mode == AccessMode.ZerpPageRel => $"{op} {Operand(1)}, {BranchLabel(lineNumber, line)}",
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

            return Relocation(value, moves);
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

            return ByteOfAddress(lineNumber, operand, SourceText(line));
        }

        // whether the byte at 'offset' is different in any of the moved builds
        private bool ByteChanges(int lineNumber, int offset, byte value) =>
            _moved.Values.Any(m => m.Build.Lines.TryGetValue(lineNumber, out var other) && other.Data[offset] != value);

        // '<expression' or '>expression' as the low or high byte of segment + offset. The byte alone doesn't give the
        // whole address, so the expression is worked out again in full, in each build.
        private string ByteOfAddress(int lineNumber, string item, string sourceText)
        {
            if (item.Length == 0 || item[0] is not ('<' or '>'))
                throw new Ca65ExportException($"Line {lineNumber}: a byte that changes with where the code is, but isn't '<' or '>' of an address: '{sourceText}'.");

            var selector = item[0];
            var expression = item[1..].Trim();

            var full = Evaluate(_base, lineNumber, expression);
            string? segment = null;

            foreach (var (name, (build, shift)) in _moved)
            {
                var other = Evaluate(build, lineNumber, expression);
                if (other == full)
                    continue;

                if (other - full != shift || segment != null)
                    throw new Ca65ExportException($"Line {lineNumber}: '{expression}' changes with where the code is, but isn't an address in one segment plus a constant.");

                segment = name;
            }

            // the byte changed, so the expression has to have moved with a segment
            if (segment == null)
                throw new Ca65ExportException($"Line {lineNumber}: '{expression}' doesn't move with any segment, but its byte does.");

            return $"{selector}({Relocation(full, segment)})";
        }

        private static int Evaluate(Build build, int lineNumber, string expression)
        {
            var data = build.Lines[lineNumber];
            var evaluator = build.Result.State.CreateEvaluator();
            var (value, requiresReval) = evaluator.Evaluate(expression, data.Source, data.Scope.Variables, data.Address, true);

            if (requiresReval)
                throw new Ca65ExportException($"Line {lineNumber}: couldn't work out '{expression}' again.");

            return value;
        }

        // The values in a .byte or .word line, split at commas that aren't in brackets or quotes.
        private static List<string> Items(string sourceText)
        {
            var text = sourceText.Trim();
            var comment = CommentStart(text);
            if (comment != -1)
                text = text[..comment];

            // after the directive
            var space = text.IndexOfAny([' ', '\t']);
            text = space == -1 ? "" : text[space..];

            var items = new List<string>();
            var depth = 0;
            var quote = '\0';
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quote != '\0')
                {
                    if (c == quote)
                        quote = '\0';
                    continue;
                }

                switch (c)
                {
                    case '"' or '\'': quote = c; break;
                    case '(': depth++; break;
                    case ')': depth--; break;
                    case ',' when depth == 0:
                        items.Add(text[start..i].Trim());
                        start = i + 1;
                        break;
                }
            }
            items.Add(text[start..].Trim());

            return items.Where(i => i.Length != 0).ToList();
        }

        private static int CommentStart(string text)
        {
            var quote = '\0';
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quote != '\0')
                {
                    if (c == quote)
                        quote = '\0';
                }
                else if (c is '"' or '\'')
                    quote = c;
                else if (c == ';')
                    return i;
            }

            return -1;
        }

        // .byte as is, or a value at a time when one is a byte of an address; .word, a word at a time, so each can be
        // an address
        private string Data(int lineNumber, DataLine data)
        {
            var sourceText = SourceText(data);
            var isWord = sourceText.TrimStart().StartsWith(".word", StringComparison.OrdinalIgnoreCase);

            if (!isWord)
            {
                var changes = Enumerable.Range(0, data.Data.Length).Where(i => ByteChanges(lineNumber, i, data.Data[i])).ToList();
                if (changes.Count == 0)
                    return Bytes(data.Data);

                // one value a byte, so each byte's value is known; a string in the list would make several
                var items = Items(sourceText);
                if (items.Count != data.Data.Length)
                    throw new Ca65ExportException($"Line {lineNumber}: a byte of an address in a .byte with a string or more than one byte a value. Put the address on a line of its own: '{sourceText}'.");

                var values = new List<string>();
                for (var i = 0; i < data.Data.Length; i++)
                    values.Add(changes.Contains(i) ? ByteOfAddress(lineNumber, items[i], sourceText) : $"${data.Data[i]:X2}");

                return ".byte " + string.Join(", ", values);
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
