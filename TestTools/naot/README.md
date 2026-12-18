# naot - Native AOT recovery harness

A research tool: how much of a .NET Native AOT executable can be mapped back to .NET concepts,
without symbols and without running it? The findings, the measurements and the dead ends are in
[`/nativeaot.md`](../../nativeaot.md); this file only says how to run the tool.

It is a console project (not a file-based app like its neighbours) because it compiles the
runtime's own reader for the embedded metadata format. It is in no solution and not run by CI.

```
cd TestTools/naot
dotnet build
dotnet bin/Debug/net10.0/naot.dll <command> ...
```

| command | output |
|---|---|
| `info <image>` | module header, section table, how much code and how many types were identified, by source |
| `dump <image> <dir> [donor]` | `methods.tsv`, `types.tsv`, `strings.tsv`, `frozen-objects.tsv`, `fields.tsv`, `statics.tsv`, extracted `resources/`, plus `labels.tsv`, `symbols.objcopy` and `hydrated.bin` for other tools |
| `disasm <image> <name> [donor]` | disassembly of the methods whose name contains `<name>`, every address annotated with what it is |
| `emit <image> <dir>` | one ECMA-335 assembly per original assembly, declarations only, openable in ILSpy; `[NativeCode]` gives the code address |
| `coverage <image> <il.dll>...` | per original IL assembly: how many of its types and methods can be located in the image |
| `score <image> <unstripped> [donor]` | compares recovered names with the symbols of an unstripped build of the same code |
| `selftest` | the checks that need no binary |

`<donor>` is any unstripped Native AOT binary built with the same runtime version (a hello world
is enough). Its symbols name the native runtime functions of the stripped image, which the image
itself says nothing about.

## Using the output elsewhere

```
# put the names back into the ELF symbol table: gdb, perf and objdump then show .NET names
objcopy @<dir>/symbols.objcopy <image> <image>.resym

# Ghidra: fill the rehydrated data section, label everything, write decompiler output
analyzeHeadless <project dir> <name> -import <image> -scriptPath TestTools/naot/ghidra \
    -preScript NaotImport.java labels <dir> \
    -postScript NaotImport.java decompile <name filter> <output.c>
```

## What it supports

- ELF x64 (Linux) and PE x64 (Windows). ELF is the one measured against ground truth; PE was
  run end to end but there was no unstripped Windows build to score it against.
- .NET 8 to 10 module headers, .NET 10 metadata. .NET 11 changed the header rows, the metadata
  handle layout and the type name hash; none of that is handled.
- No arm64, no Mach-O.

## Checking a change

`score` is the test. It needs a stripped binary and its unstripped twin, so it cannot run in CI:

```
dotnet publish samples/shapes -c Release -r linux-x64 -o /tmp/shapes     # needs clang
objcopy --strip-debug --strip-unneeded /tmp/shapes/shapes /tmp/shapes/shapes.stripped
dotnet bin/Debug/net10.0/naot.dll score /tmp/shapes/shapes.stripped /tmp/shapes/shapes
```

Expected for the sample: every MethodTable found with none extra, and above 99.9% of the
function symbols named. `samples/shapes` builds three variants (`-p:Variant=nostacktrace`,
`-p:Variant=hardened`) to show what the trimming switches remove.

## Third-party code

`vendor/runtime` holds files copied unchanged from
[dotnet/runtime](https://github.com/dotnet/runtime) tag `v10.0.16`,
`src/coreclr/tools/Common/Internal/{Metadata/NativeFormat,NativeFormat}`, MIT license,
copyright .NET Foundation. The format has no reader outside the runtime and changes between
releases without a version marker, so the reader has to match the runtime that built the image.
