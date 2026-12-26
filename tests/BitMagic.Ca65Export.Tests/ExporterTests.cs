using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.Ca65Export.Tests;

// The exporter on small BitMagic sources: what it writes, and what it refuses. Where cc65 is installed, each export is
// also assembled and linked where BitMagic built it, and checked byte for byte.
[TestClass]
public class ExporterTests
{
    private const string Segments = @"
.machine CommanderX16R40
.segmentdefine ZP, $22
.segmentdefine Bss, $0400
";

    private static readonly Ca65Exporter.SegmentMap[] Maps =
    [
        new("ZP", "ZEROPAGE"),
        new("Bss", "BSS"),
        new("Code", "CODE")
    ];

    // exports the source, and checks it with ca65 and ld65 if they're installed
    private static Task<string> Export(string source, params Ca65Exporter.ExportName[] exports) => Export(source, Maps, exports);

    private static async Task<string> Export(string source, Ca65Exporter.SegmentMap[] maps, params Ca65Exporter.ExportName[] exports)
    {
        var exporter = new Ca65Exporter("test.bmasm", source, maps, exports);
        var text = await exporter.Write();

        var cc65 = Cc65.Folder();
        if (cc65 != null)
        {
            var file = Path.Combine(Path.GetTempPath(), $"bmca65-test-{Guid.NewGuid():N}.s");
            File.WriteAllText(file, text);
            try
            {
                Ca65Verify.Check(file, exporter.Images, cc65);
            }
            finally
            {
                File.Delete(file);
            }
        }

        return text;
    }

    private static async Task<string> Fails(string source)
    {
        try
        {
            await new Ca65Exporter("test.bmasm", source, Maps, []).Write();
        }
        catch (Ca65ExportException e)
        {
            return e.Message;
        }

        Assert.Fail("Expected the export to fail.");
        return "";
    }

    private static void HasLine(string text, string expected) =>
        Assert.IsTrue(text.Split('\n').Any(l => l.Trim().StartsWith(expected)), $"No line starting '{expected}' in:\n{text}");

    [TestMethod]
    public async Task AddressesInEachSegment_AreRelocations()
    {
        var text = await Export(Segments + @"
.segment ZP, scope:Lib
    .padvar ushort ptr
.endsegment
.segment Bss, scope:Lib
    .padvar byte count
    .padvar ushort total
.endsegment
.segment Code, $2000, _, CODE.BIN
.scope Lib
.proc start
    lda count
    sta total + 1
    lda (ptr), y
    jsr finish
    rts
.endproc
.proc finish
    rts
.endproc
.endscope
.endsegment");

        HasLine(text, "lda a:__bm_Bss");
        HasLine(text, "sta a:__bm_Bss + $0002");
        HasLine(text, "lda (__bm_ZP), y");
        HasLine(text, "jsr a:__bm_Code + $000C");
    }

    [TestMethod]
    public async Task FixedAddresses_StayNumbers()
    {
        var text = await Export(Segments + @"
.segment Code, $2000, _, CODE.BIN
    lda $9F23
    sta VERA:CTRL
    lda KERNAL:r0L
    jsr CHROUT
.endsegment");

        HasLine(text, "lda a:$9F23");
        HasLine(text, "sta a:$9F25");
        HasLine(text, "lda z:$02");
        HasLine(text, "jsr a:$FFD2");
    }

    [TestMethod]
    public async Task LowAndHighBytes_AreRebuiltInFull()
    {
        var text = await Export(Segments + @"
.segment Code, $2000, _, CODE.BIN
    lda #<table
    ldx #>table
    lda #>(table + $40)
    rts
.table:
    .byte 1, 2, 3
.endsegment");

        HasLine(text, "lda #<(__bm_Code + $0007)");
        HasLine(text, "ldx #>(__bm_Code + $0007)");

        // past the end of the segment, but still its start plus an offset
        HasLine(text, "lda #>(__bm_Code + $0047)");
    }

    [TestMethod]
    public async Task ByteLists_WithBytesOfAddresses()
    {
        var text = await Export(Segments + @"
.segment Code, $2000, _, CODE.BIN
    rts
.lows:
    .byte <one, <two, $ff
.highs:
    .byte >one, >two, $ff
.one:
    rts
.two:
    rts
.endsegment");

        HasLine(text, ".byte <(__bm_Code + $0007), <(__bm_Code + $0008), $FF");
        HasLine(text, ".byte >(__bm_Code + $0007), >(__bm_Code + $0008), $FF");
    }

    [TestMethod]
    public async Task WordTables()
    {
        var text = await Export(Segments + @"
.segment Code, $2000, _, CODE.BIN
    jmp (table, x)
.table:
    .word one, $abcd, two
.one:
    rts
.two:
    rts
.endsegment");

        HasLine(text, "jmp (__bm_Code + $0003, x)");
        HasLine(text, ".word __bm_Code + $0009, $ABCD, __bm_Code + $000A");
    }

    [TestMethod]
    public async Task Branches_GoToLabels()
    {
        var text = await Export(Segments + @"
.segment Code, $2000, _, CODE.BIN
.loop:
    dex
    bne loop
    rts
.endsegment");

        HasLine(text, "L2000:");
        HasLine(text, "bne L2000");
    }

    [TestMethod]
    public async Task Exports_AsPlacesInTheSegment()
    {
        var text = await Export(Segments + @"
.segment Code, $2000, _, CODE.BIN
    nop
.proc go
    rts
.endproc
.endsegment", new Ca65Exporter.ExportName("go", "lib_go"));

        HasLine(text, ".export lib_go");
        HasLine(text, "lib_go := __bm_Code + $0001");
    }

    [TestMethod]
    public async Task Align_KeepsTheLayout()
    {
        var text = await Export(Segments + @"
.segmentdefine Aligned, $3000, _, ALIGNED.BIN
.segment Code, $2000, _, CODE.BIN
    lda table
    rts
.endsegment
.segment Aligned
    nop
.align 16
.table:
    .byte 1, 2, 3
.endsegment", [.. Maps, new("Aligned", "ALIGNED")]);

        // its own segment, so a config line for it
        Assert.Contains(";     ALIGNED: load = MAIN, type = ro, align = $10;", text);
        HasLine(text, ".align 16");
        HasLine(text, "lda a:__bm_Aligned + $0010");
    }

    [TestMethod]
    public async Task Errors()
    {
        StringAssert.Contains(await Fails(Segments + @"
.segment Code, $2000, _, CODE.BIN
.table:
    .word table * 2
.endsegment"), "isn't an address in one segment plus a constant");

        // a zero page address as an immediate builds in BitMagic (with a warning), but isn't a byte of an address
        StringAssert.Contains(await Fails(Segments + @"
.segment ZP
    .padvar byte counter
.endsegment
.segment Code, $2000, _, CODE.BIN
    lda #counter
.endsegment"), "isn't '<' or '>' of an address");

        StringAssert.Contains(await Fails(Segments + @"
.segmentdefine Other, $3000, _, OTHER.BIN
.segment Code, $2000, _, CODE.BIN
    lda table
.endsegment
.segment Other
.table:
    .byte 1
.endsegment"), "isn't exported");

        StringAssert.Contains(await Fails(Segments + @"
.segment Code, $2004, _, CODE.BIN
.align 16
    nop
.endsegment"), "Start it on a multiple of 16");

        StringAssert.Contains(await Fails(Segments + @"
.segment Code, $2000, _, CODE.BIN
.align 12
    nop
.endsegment"), "isn't a power of two");
    }

    // the other tests check with cc65 quietly where it's installed; this one says whether it could
    [TestMethod]
    public async Task Verify_LinksToTheSameBytes()
    {
        var cc65 = Cc65.Folder();
        if (cc65 == null)
            Assert.Inconclusive("cc65 isn't installed (CC65_HOME or the PATH), so exports aren't linked and compared.");

        var exporter = new Ca65Exporter("test.bmasm", Segments + @"
.segment Bss
    .padvar byte count
.endsegment
.segment Code, $2000, _, CODE.BIN
    lda #<table
    sta count
    jmp (table)
.table:
    .word table
.endsegment", Maps, []);

        var file = Path.Combine(Path.GetTempPath(), $"bmca65-test-{Guid.NewGuid():N}.s");
        File.WriteAllText(file, await exporter.Write());
        try
        {
            var lines = Ca65Verify.Check(file, exporter.Images, cc65);
            Assert.Contains("Verified CODE: 10 bytes, the same as BitMagic's.", lines);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task UnknownExport()
    {
        try
        {
            await new Ca65Exporter("test.bmasm", Segments + ".segment Code, $2000, _, CODE.BIN\n    rts\n.endsegment", Maps,
                [new("nothing", "nothing")]).Write();
            Assert.Fail("Expected the export to fail.");
        }
        catch (Ca65ExportException e)
        {
            StringAssert.Contains(e.Message, "isn't a name in the build");
        }
    }
}

// Where cc65 is, if it's installed: CC65_HOME's bin, or the PATH.
internal static class Cc65
{
    public static string? Folder()
    {
        var home = Environment.GetEnvironmentVariable("CC65_HOME");
        if (!string.IsNullOrEmpty(home) && Exists(Path.Combine(home, "bin")))
            return Path.Combine(home, "bin");

        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (folder.Length != 0 && Exists(folder))
                return folder;
        }

        return null;
    }

    private static bool Exists(string folder) =>
        File.Exists(Path.Combine(folder, "ca65.exe")) || File.Exists(Path.Combine(folder, "ca65"));
}
