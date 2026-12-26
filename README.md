# BitMagic.Ca65Export

Turns a [BitMagic](https://bitmagic.org) library into ca65 source, so ca65 and cc65 projects can link it.

A BitMagic library is built with its C# run and its settings chosen, then compiled once as it is and again with each segment moved. Every byte that moves with a segment is an address in it, so it's written as that segment's start plus an offset, and ld65 can put the segment anywhere. Everything else is written as the value BitMagic worked out. Instructions keep their opcode and addressing mode (with `a:` and `z:`, so ca65 picks the same size), branches go to labels, and `.dbg line` points back at the source.

Anything that can't be written as an address plus a constant, such as `label * 2`, stops the export with the line it's on.

## Use

Build the library with `saveGeneratedBmasm` set, then:

```sh
bmca65 bin/main.generated.bmasm lz4.s --segment ZP=ZEROPAGE --segment Bss=BSS --segment Code=CODE --export Main:lz4_init=lz4_init
ca65 -g -o lz4.o lz4.s
```

`--segment` maps a BitMagic segment to a ca65 one, and `--export` names a BitMagic name for ca65 code to import. Each BitMagic segment needs an address on the line that defines it, so it can be moved.

## Building

It builds against a BitMagic checkout at `../BitMagic` if there is one, otherwise the published NuGet package. See `Directory.Build.user.props.example`.
