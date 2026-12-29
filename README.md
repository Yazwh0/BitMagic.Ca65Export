# BitMagic.Ca65Export

Turns a [BitMagic](https://bitmagic.org) library into ca65 source, so ca65 and cc65 projects can link it.

The documentation is on bitmagic.org: [Exporting BitMagic Libraries](https://bitmagic.org/ca65/export), with a [worked example](https://bitmagic.org/ca65/using-an-export).

## Install

`bmca65` is a .NET tool for x64 Windows and Linux, and needs the [.NET 10 SDK](https://dotnet.microsoft.com/download):

```sh
dotnet tool install -g BitMagic.Ca65Export
```

It doesn't update itself. To get a newer version, run `dotnet tool update -g BitMagic.Ca65Export`.

## How it works

You write a small BitMagic project, a harness, that imports the library, chooses its settings in C# as an app would, and adds the routines ca65 code will call. `bmca65` builds it, C# included, then compiles the result once as it is and again with each segment moved. Every byte that moves with a segment is an address in it, so it's written as that segment's start plus an offset, and ld65 can put the segment anywhere. Everything else is written as the value BitMagic worked out:

```asm
.segment "CODE"
__bm_Code:
    .dbg line, "Libraries/Lz4/lz4.bmasm", 39
    stx a:__bm_Bss + $0005                  ; stx source_length
    lda #<(__bm_Code + $01F4)               ; lda #<Lz4:writebyte_ram
    lda z:$02                               ; lda KERNAL:r0L, a fixed address
```

- Instructions keep their opcode and addressing mode, with `a:` and `z:` so ca65 picks the same size, and branches go to labels.
- `#<` and `#>` of an address, and `.byte <x, >x`, are worked out again in full, so ld65 gets the whole address.
- `.word` tables of addresses are relocated a word at a time.
- `.dbg line` points at the original `.bmasm` files, so a cc65 project debugged in BitMagic steps through the library's own source.
- A segment with `.align` starts on that alignment, so its layout is the same wherever it's linked.

Anything that can't be written as an address plus a constant, such as `label * 2`, stops the export with the line it's on. So does a segment with something in it that isn't exported, rather than leaving its addresses fixed.

## Use

```sh
bmca65 project.json lz4.s --segment ZP=ZEROPAGE --segment Bss=BSS --segment Code=CODE --export Main:lz4_init=lz4_init --verify
ca65 -g -o lz4.o lz4.s
```

| Option | |
| --- | --- |
| `--segment Name=CA65NAME` | A BitMagic segment and the ca65 segment to write it to. Every segment with something in it must be listed. |
| `--export name=ca65name` | A BitMagic name, eg `Main:lz4_init`, for ca65 code to import as `ca65name`. |
| `--file src/main.bmasm` | With a project that builds more than one BitMagic file, which to export. |
| `--verify` | Assembles and links the output at the addresses BitMagic built it for, and checks each segment is the same, byte for byte. |
| `--cc65 folder` | Where `ca65` and `ld65` are, for `--verify`, if they aren't on the PATH. |

Instead of a `project.json` you can give a generated `.bmasm` (from `saveGeneratedBmasm`); the line info then points at that file.

Each segment needs an address on the line that defines it, eg `!segment Bss, $0400`, so it can be moved. The addresses only matter for the build; ld65 decides where the segments go.

With cc65's own segment names (`CODE`, `RODATA`, `DATA`, `BSS`, `ZEROPAGE`) the library links with the stock configs, eg `cx16-asm.cfg`. A segment with another name, or with `.align`, needs a line in the ld65 config; the output's header says what to add.

## Example

[BitMagic.X16.Libraries](https://github.com/Yazwh0/BitMagic.X16.Libraries) `LibraryDev/lz4-ca65` exports the LZ4 decompressor, and has a ca65 test program that links it and checks the output.

## Building

It builds against the published NuGet packages, or against a BitMagic checkout at `../BitMagic` if there is one. A checkout needs its emulator core and `zimodem_host.dll` built first (see BitMagic's build steps). See `Directory.Build.user.props.example`. The command line needs the x64 build, as BitMagic's debugger (which builds the project) brings the emulator with it:

```sh
dotnet build src/BitMagic.Ca65Export.Tool -c Release -p:Platform=x64
dotnet test tests/BitMagic.Ca65Export.Tests
```

The tests also link each export with ld65 and compare it with BitMagic's build, where cc65 is installed (`CC65_HOME` or the PATH).

## Releasing

Push a tag, eg `v0.1.0`, and [the workflow](https://github.com/Yazwh0/BitMagic.Ca65Export/blob/main/.github/workflows/workflow.yml) publishes that version to NuGet. The BitMagic version it uses is `BitMagicPackageVersion` in `Directory.Build.props`, so bump that first to pick up compiler fixes.
