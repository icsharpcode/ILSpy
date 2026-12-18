# Recovering information from .NET NativeAOT images - a lecture log

Branch: `nativeaot-recovery`. Started 2026-12-18 10:10 CET.

This is a running log: what was asked, what was read, what was tried, what worked, what did not.
Sections are in chronological order; the summary at the top is rewritten as the work progresses.

## 0. The prompt

> We talked about recovering information from NativeAOT images in
> https://github.com/icsharpcode/ILSpy/issues/3420#issuecomment-3149252686 (specifically the article
> https://blog.washi.dev/posts/recovering-nativeaot-metadata/ triggered the discussion).
>
> I want you to keep a lecture "log" in nativeaot.md (including this prompt) about what you learned
> along the way of the following tasks:
>
> First, research the Web and specificially GitHub on information about .NET NativeAOT recovery,
> what could be recovered and how, and who tried which approaches. Limit the search to the past
> three years. Be thorough, time limit is one hour on this one.
>
> Then, try the most promising approaches (you can use AOT compiled ilspycmd for your tests) and
> your goal is to recover as much information as possible - creative approaches are allowed (I
> don't know if chaining Ghidra or REA into the picture would help). You can build test harnesses
> to your liking; keep everything tracked in a new branch. Your time limit here is four hours.
> Think hard.

### Where the discussion stood

The referenced comment is the minutes of the ILSpy developer meeting in Vienna (August 2025). The
relevant line:

> AOT artifacts: we support a lot of compiler/publish artifacts in the assembly tree, so how about
> AOT artifacts? (Motivation: https://blog.washi.dev/posts/recovering-nativeaot-metadata/)
> Decision: too much guess work in native code for basically what would be too little information
> for .NET developers.

So the question this log tries to answer with evidence instead of gut feeling: *how much* is
actually in there, and how much of it needs guessing?

## 1. Setup and test subjects (10:10 - 10:25)

- Machine: Fedora, x64, .NET SDK 11.0.101, no `clang`/`gcc` (so no local NativeAOT link step), no
  Ghidra/IDA/radare2, but `podman`, `java` 25, `gdb`, `binutils`.
- Test subject A: the **published** Native AOT `ilspycmd` from nuget.org, packages
  `ilspycmd.linux-x64` and `ilspycmd.win-x64` version 11.3.0.10298. These are what a third party
  would see: stripped, no `.dbg`/`.pdb` shipped (`StripSymbols=true` in the csproj).
  - linux-x64: 20.8 MB ELF PIE, `.comment` says `.NET: ilc 10.0.16-servicing.26569.110+70751fcf...`
  - win-x64: 21.6 MB PE.
- Test subject B (ground truth): own builds in a Fedora container with clang, with symbols and the
  ILC map file kept, so that everything recovered from a stripped binary can be scored.

First observation, before reading anything: `strip` does not remove section *names*. The ELF still
has `__managedcode` (9.6 MB of managed code), `__unbox`, `__modules` (8 bytes), `.hydrated`
(5.8 MB, NOBITS) and `.dotnet_eh_table`. `__modules` holds one relocated pointer, and it points
at a structure starting with the bytes `RTR\0` - twenty lines of Python get from the file to a
table of 34 typed sections.

## 2. Research: who tried what (10:11 - 10:35)

Four parallel research passes (Washi's work; a GitHub tool sweep; security-vendor and CTF
write-ups; the dotnet/runtime sources). Window: December 2023 to December 2026. Older material
is marked as background.

### 2.1 The article that started it: Washi, "Recovering Metadata from .NET Native AOT Binaries"

https://blog.washi.dev/posts/recovering-nativeaot-metadata/ (2025-04-18), with the Ghidra plugin
https://github.com/Washi1337/ghidra-nativeaot (v1.0.0 2025-05, v1.1.0 2026-01, last code commit
2026-04).

The technique, in the order the plugin applies it:

1. **Find the module header.** ILC emits a `ReadyToRunHeader` (`RTR\0`, version, section count,
   24-byte rows of `{id, flags, start, end}`). The plugin looks for the symbol
   `__ReadyToRunHeader` / `__modules_a`, since v1.1.0 falls back to a signature scan
   (`RTR\0`, entry size 0x18, entry type 1), and as a last resort asks the user to find the
   argument of `InitializeModules` by diffing against a symbolized hello world.
2. **Rehydrate.** Section 207 is a small bytecode (copy / zero-fill / pointer relocation, with a
   fixup table behind it) that the startup code expands into the `hydrated` section. Until that
   ran, MethodTables and string literals do not exist in the file. The plugin re-implements the
   decoder and - the important by-product - remembers every location a pointer was written to.
3. **Find `System.Object`'s MethodTable** by its shape: flags `0x50000000`, base size `0x18`, no
   base type, 3 vtable slots, 0 interfaces.
4. **Crawl.** Any known pointer location whose value is a known MethodTable is assumed to be the
   base-type field of another one (at `P - 8`); validate, repeat to a fixpoint.
5. **Find `System.String`** (child of Object with base size `0x16`), then walk the frozen object
   region (section 206) and label strings and arrays.

What comes out: the type *hierarchy*, vtables, frozen strings. What does not: **any name** (types
are `Class_<addr>`, methods `Method_<slot>`; only Object and String are real), field layouts,
non-virtual methods, signatures, statics, generic instantiation info. x64 only.

The author knows where the names are and chose not to go there. Issue 6 (2025-06): "I do want to
look into analyzing type maps + stacktrace info, which are other sections in the RTR format ...
contain the original names, but haven't gotten to it yet." Issue 15 (2026-01): "there are still
some metadata sections available. The only issue is that they can be stripped (or contain garbage
data) whereas MTs cannot. This is why the plugin currently bases its findings on MT crawling."
In the same thread a commenter (DaXcess) reports parsing sections 300-399 of a .NET 10 binary
and getting namespaces, types, methods, parameters - screenshots only, no code.

That is the gap this log goes after: the plugin is built for the adversarial case (malware that
turned everything off); an ILSpy user is in the cooperative case (a normal `PublishAot` build).

### 2.2 Background that everybody cites: Michal Strehovsky, September 2023

https://migeel.sk/blog/2023/09/15/reverse-engineering-natively-compiled-dotnet-apps/ (just
outside the window, by the person who wrote most of ILC). It is the roadmap: MethodTable (vtable,
size, GCDesc), the RTR header as the entry point, reflection metadata for names, **stack trace
data for method names and signatures, on by default**, dehydrated data. And the limits: with
`StackTraceSupport=false` and reflection disabled, names drop "close to zero"; fields "dissolve
into instruction access"; lists of non-virtual methods and the containing assembly are not
recoverable; the dehydration format may change per release.

### 2.3 What the security industry does (malware analysis)

| who / when | what they got | how |
|---|---|---|
| HarfangLab, 2024-01 ([link](https://harfanglab.io/insidethelab/reverse-engineering-ida-pro-aot-net/)) | runtime/BCL function names, .NET version + commit, type names one at a time | build a symbol-bearing "donor" app that touches lots of BCL API, make IDA FLIRT signatures from it (~31,000 functions); in a debugger call `Type.GetTypeFromEETypePtr` + `ToString` on a MethodTable to ask the binary for a type name |
| Flare-On 11 challenge 7, 2024-11 (official solution, Washi, hasherezade, T. Phan, csmantle, 0xdf, SuperFashi) | strings, BouncyCastle identified, some functions | memory dump after startup so `hydrated` is filled; donor + FLIRT / BinDiff / Ghidra Version Tracking; a lot of manual work. SuperFashi notes reflection symbols might be extractable "but I couldn't find tooling for that" |
| Check Point, 2025-05 ([link](https://research.checkpoint.com/2025/impersonated-kling-ai-site-installs-malware/)) | string literals | Washi's plugin |
| NF Laboratories, JSAC 2026 workshop ([slides](https://jsac.jpcert.or.jp/archive/2026/pdf/JSAC2026_workshop3_jp.pdf)) | BCL names in Ghidra and IDA, MethodTables, strings | donor + Ghidra Function ID / FLIRT; Washi's plugin. Found that signatures from .NET 9/10 barely match a .NET 8 binary |
| Cyderes, 2026-03 ([link](https://www.cyderes.com/howler-cell/reverse-engineering-net-aot-malware)) | 34 -> 3,918 of 4,588 functions named | donor + Binary Ninja WARP; hydration by running the sample and dumping |
| RaptX, 2026-07 ([link](https://raptx.org/research/gmail-infostealer)) | all 9,274 frozen strings; "type and method metadata" | own offline re-implementation of rehydration, not published; how the metadata was read is not explained |
| Kaspersky, Mandiant/GTIG, eSentire, DarkAtlas, IBM X-Force, 2025-2026 | strings, config | not described; functions stay `sub_...` |
| Hex-Rays roadmap 2026-03; Univ. of Twente + Hex-Rays project 2026 | - | NativeAOT named as a target; nothing shipped or published yet |

Technique families, as they appear in the write-ups:

1. **Donor binary + signature transfer** (FLIRT, FID, WARP, BinDiff, Version Tracking) - the
   dominant approach. Works for runtime and BCL code, needs the exact runtime version, needs a
   separate donor per third-party library at the right package version, and says nothing about
   the application's own code. Everyone reuses HarfangLab's one donor program.
2. **Getting at the hydrated data** - by dumping a running process, by emulating the binary's own
   `RehydrateData`, or by re-implementing it. Reliable. Precondition for everything else.
3. **String literals** from the frozen object region - where most vendor reports stop.
4. **MethodTable crawling** - Washi's plugin and its ports. Hierarchy without names.
5. **Asking the binary** for a name through its own reflection code in a debugger - one type at
   a time, never scripted.

What none of these *write-ups* does: parse the embedded reflection metadata and the stack trace
map statically; use unwind/EH/GC info as an information source; anything on Linux ELF or arm64.
(Tools on GitHub do some of it - see 2.5; my first draft of this paragraph claimed "nobody",
which the tool sweep then corrected. Lesson: the vendor blogs lag the hobbyist tools by a year.)

### 2.4 What the runtime sources say is in the file

Read from dotnet/runtime at tag `v10.0.16` (the ILC version stamped into the test binary), with
`release/8.0`..`main` compared for drift. The short version, for a default `PublishAot` build:

- **Module header** (`ReadyToRunHeader`): the root. 24-byte rows up to .NET 10, 16-byte rows
  (`id, length, start`) from .NET 11. The header version identifies the runtime exactly, because
  the runtime refuses any other: 9.1 = .NET 8, 10.1 = .NET 9, 16.0 = .NET 10, 26.1 = .NET 11.
- **Sections 201-213**: GC statics, thread statics, the TypeManager slot, eager static
  constructors, the frozen object region, dehydrated data, module initializers.
- **Sections 300-399** ("blobs", 300 + `ReflectionMapBlob`): the embedded metadata (313) and the
  maps that tie it to native things - TypeMap (MethodTable <-> type definition), InvokeMap
  (method <-> entry point), FieldAccessMap (field <-> offset or static address),
  VirtualInvokeMap, generics hashtables, statics info, resources (324/325), and the **stack
  trace map** (327: code address -> owning type, name, signature, generic arguments).
- **Embedded metadata** is not ECMA-335. It is `Internal.Metadata.NativeFormat`: a tree of
  records addressed by byte offset, with variable-length integers. But the *schema* is the
  familiar one: ScopeDefinition (assembly name, version, public key, MVID), namespaces,
  TypeDefinition (flags, base type, nested types, methods, fields, properties, events, generic
  parameters, interfaces, custom attributes), Method (flags, name, signature, parameters with
  names and default values), Field (flags, name, signature, default value, offset), custom
  attributes with decoded arguments. The reader is a dozen MIT-licensed source files in
  `src/coreclr/tools/Common/Internal/` that compile outside the runtime.
- **MethodTable**: flags (element type, kind, has-pointers, generic), base size, base/element
  type, vtable, interface list, then optional relative pointers: TypeManager slot, writable
  data, dispatch map, finalizer, sealed vtable, generic definition, generic composition
  (the type arguments). Below it, the GCDesc (which offsets hold object references). And a
  32-bit hash of the type's name.
- **Unwind data**: every managed method and funclet has an `.eh_frame` FDE (`.pdata` on
  Windows), with an LSDA in `.dotnet_eh_table` that carries EH clauses (catch types as
  MethodTable pointers), GC info, and for unboxing stubs the address of the real method.
- **What `strip` removes**: `.symtab` and DWARF. Nothing else. The build even leaves a
  `.gnu_debuglink` behind.
- **The switches that matter**: `StackTraceSupport=false` empties the stack trace map and turns
  on aggressive body folding; `IlcTrimMetadata=false` / `IlcGenerateCompleteTypeMetadata=true`
  keep more; `IlcDisableReflection` (the "almost nothing left" mode) existed in .NET 8 and is
  gone from the .NET 10 targets.
- **Version drift**: the metadata handle encoding changed between .NET 9 and 10; on `main`
  (post .NET 11) signatures became blobs and the record set was redesigned. A reader has to
  pick the schema by header version.

One thing the sources make clear that no write-up mentions: the stack trace map *excludes*
methods that already have an InvokeMap entry (reflection-invokable ones), and bodies that were
folded into another. So "all named code addresses" is the union of the two maps.

### 2.5 GitHub tool sweep

Two generations of tools exist.

**Generation 1 (2023-2025): structure without names.** Rehydrate, crawl MethodTables, label
strings.

| tool | host | notes |
|---|---|---|
| [Washi1337/ghidra-nativeaot](https://github.com/Washi1337/ghidra-nativeaot) | Ghidra | the reference; see 2.1 |
| [Dump-GUY/ida-nativeaot](https://github.com/Dump-GUY/ida-nativeaot) (2026-06) | IDA 9.2+ | port; .NET 7-10, x64, PE and ELF; ~4900 MTs / 2500 strings on a .NET 8 sample |
| [YungBinary/binja-nativeaot](https://github.com/YungBinary/binja-nativeaot) (2026-08) | Binary Ninja | port of the port |
| [advancedmonitoring/ida-nativeaot](https://github.com/advancedmonitoring/ida-nativeaot) (2026-05) | IDA 7-9 | adds per-version FLIRT signatures built from hello-world objects |
| [ZackMount/NativeAOT-Signatures](https://github.com/ZackMount/NativeAOT-Signatures) (2024-08) | IDA | FLIRT `.sig` for .NET 8 win-x64 |

**Generation 2 (late 2024, mostly 2026): the metadata blobs.** Parse EmbeddedMetadata (313) and
join it with the stack trace map (327), TypeMap (301), InvokeMap (306), FieldAccessMap (309).

| tool | what it does | scope |
|---|---|---|
| [BadRyuner/Naotilus](https://github.com/BadRyuner/Naotilus) (2024-05) | first dated attempt: assembly/type/field/method defs, InvokeMap pointers, strings; runtime's reader copied in | .NET 8 PE; "finds about 2% of MethodTables" |
| [mineo333/aot_dotnet_tools](https://github.com/mineo333/aot_dotnet_tools) (2024-10 .. 2025-03) | stack trace method names in Binary Ninja; reader generated from the runtime's schema | .NET 8; write-up unfinished |
| [larkliy/NativeAotDumper](https://github.com/larkliy/NativeAotDumper) (2025-06) | reads a *running* process (already hydrated): types, members, strings | Windows |
| [SamboyCoding/NativeAot2IL](https://github.com/SamboyCoding/NativeAot2IL) (2026-01) | Cpp2IL author's start; "nearly nonfunctional" by his own words | .NET 10 win-x64 |
| [jevonlipsey `nativeaot_names.py`](https://github.com/jevonlipsey/sor4-43aspect) (2026-11) | ~200 lines of Python: RTR scan, 327 through 313 -> method name to RVA. Used to mod shipped games (Streets of Rage 4, Absolum) | .NET 7 / CoreRT, PE x64 |
| [rorythebreaker/netscope](https://github.com/rorythebreaker/netscope) (2026-10) | same technique, well documented; claims 3465/3465 and 2833/2833 names matching the linker map | .NET 8-10, PE only |
| [Albasha0x0/Corvus](https://github.com/Albasha0x0/Corvus) (2026-11) | MCP server: method names, MethodTable names, strings; the only one with a Mach-O locator | multi-version |
| [1-3-7/disrobe](https://github.com/1-3-7/disrobe) (2026-11) | Rust multi-format decompiler with an `aot/` module set: stack trace map, invoke map, field map, resources | .NET 10 PE; ELF "unmeasured" |
| [Structio-labs/N0xis](https://github.com/Structio-labs/N0xis) (2026-12) | Rust; file or live pid | .NET 8 and 10 PE |
| [SUT0L/aot-atlas](https://github.com/SUT0L/aot-atlas) (2026-11) | deepest feature list: types, members, dispatch cells, generic dictionaries, statics, frozen objects, unwind/EH/GC info | RTR 9.1-32.0, PE x64 only; author: tests largely LLM-written, "expect bugs" |
| [tom9011/NAOTomy](https://github.com/tom9011/NAOTomy) (2026-12-05) | broadest claims: names, generic instantiations, vtables, field offsets, statics, strings, enum constants, attributes; writes Il2CppDumper-style dummy reference DLLs with `[Address]` attributes; exports IDA/BN/Ghidra scripts. Claims 380,972 method addresses on a 190 MB binary | .NET 10/11, **win-x64 PE only** |

Not recovery tools, but relevant: [MichalStrehovsky/sizoscope](https://github.com/MichalStrehovsky/sizoscope)
(reads the `.mstat` sidecar - ground truth, not recovery);
[pedrosakuma/dotnet-native-mcp](https://github.com/pedrosakuma/dotnet-native-mcp) (needs symbols
or map files); capa / Detect-It-Easy / YARA rules that fingerprint NativeAOT
(`DotNetRuntimeDebugHeader` export, `.managed` / `hydrated` sections, `__managedcode` markers).

**The positions of the maintainers of the neighbouring projects:**

- dotnet/runtime [#93863](https://github.com/dotnet/runtime/issues/93863) (2023-12), Michal
  Strehovsky: "There's no such dumper and we don't have plans to make/maintain one."
- dnSpyEx [#280](https://github.com/dnSpyEx/dnSpy/issues/280): NativeAOT will never be supported.
- AsmResolver [#733](https://github.com/Washi1337/AsmResolver/issues/733): its ReadyToRun API
  cannot read NativeAOT (there is no .NET directory).
- **ILSpy [#3649](https://github.com/icsharpcode/ILSpy/issues/3649)** (2026-01, open): a request
  to dump NativeAOT reflection metadata or generate PDBs from it; answered with a "go ahead,
  given the existing ReadyToRun support".

Searched and found nothing: Frida/hooking frameworks specific to NativeAOT, deobfuscators or
unpackers, arm64 support in any tool, anything that goes from native code back to IL or C#.

### 2.6 Where that leaves the experiment

The stack trace map joined with the embedded metadata is the cheapest big win and five
independent implementations agree on the format. So the plan is not "discover a technique" but:

1. Replicate the generation-2 approach on the platform almost nobody covers - **Linux ELF**,
   where everything interesting sits behind dehydration.
2. **Measure** it against ground truth on a real 20 MB application instead of a hello world.
3. Go past the maps: unwind tables, EH clauses, GC descriptors, the code itself.
4. Produce something **ILSpy-shaped** rather than labels for a disassembler.
5. Chain a native decompiler (Ghidra) behind it and see what the bodies look like once every
   call target and type has a name.

### 2.7 Addendum: deep read of the closest prior art (agent report, 10:38)

A fifth research agent read the source of the tools closest to what I was about to build. Its
findings changed how I describe my own work, so they belong here rather than in a footnote.

| Tool | What it does beyond "names from the stack trace map" | Limits |
|---|---|---|
| [NAOTomy](https://github.com/tom9011/NAOTomy) (2026-12, MIT) | Same join as below (TypeMap + InvokeMap + stack trace map + FieldAccessMap + name hash), vtable and sealed-vtable slot attribution, frozen strings, and **dummy ECMA-335 assemblies** per scope with re-encoded custom attributes and `[Address]` attributes. Verified against the MSVC linker map. | win-x64 PE only, .NET 10/11 only, no rehydration |
| [aot-atlas](https://github.com/SUT0L/aot-atlas) (2026-09, no license) | The deepest one: unwind trailer, EH clauses, full GcInfo decoder (differentially tested against the runtime's), generic dictionaries via NativeLayout, control flow with receiver tracking, startup-code interpretation to find the managed range and the classlib helper table. | PE x64 only; no accuracy numbers; code cannot be reused |
| [Corvus](https://github.com/Albasha0x0/Corvus) (2026-10, Apache-2.0) | The only one that claims ELF and Mach-O with rehydration. Finds .NET 10 dispatch cells without a table (cluster of tagged relative pointers). | Mostly read from doc comments |
| [disrobe](https://github.com/1-3-7/disrobe) (2026-05, Rust) | Applies ELF relative relocations, extracts resources, lifts leaf methods to pseudo-C with managed signatures, mines constructors for field offsets. | No rehydration seen; ELF tests are synthetic |
| [dotsider](https://github.com/willibrandon/dotsider) (2026-07, MIT) | Created *because of* ILSpy #3649; clean-room metadata reader for .NET 8-11, rehydrates literal data only. | Names and strings only |

Lessons:

- **MethodTable discovery differs everywhere else.** All of these start from roots (TypeMap,
  InvokeMap, generics hashtable...) and crawl pointers. Nobody scans for the TypeManager
  indirection field as I do in 3.4. The crawl cannot find a type nothing points at; the scan can.
- **The name hash changed in .NET 11** from `Hash("Ns.Name")` to `Hash(ns) ^ Hash(name)`, and the
  header rows from 24 to 16 bytes. My harness is .NET 8-10 only; this is where it would break.
- **Nobody writes symbols back** into the binary or generates PDB/DWARF, and **nobody lifts to IL
  or C#**. ILSpy #3649 stalled exactly on "which PDB format, for which consumer?".
- The one idea that names code the maps omit is the *donor* approach of the malware analysts
  (FLIRT/WARP/instruction signatures built from a reference build with symbols).
- "REA" from the prompt is almost certainly [morluto/rea](https://github.com/morluto/rea), which
  wraps Washi's Ghidra plugin and explicitly does not claim C# reconstruction.

## 3. Experiments (10:20 - ...)

Everything below is reproducible with `TestTools/naot` (a console app, run by hand):

```
naot info   <image>              header, sections, recovery summary
naot dump   <image> <dir>        methods / types / strings / frozen objects / fields as TSV, resources as files
naot disasm <image> <name>       annotated disassembly
naot score  <image> <unstripped> compare with the symbols of an unstripped build of the same code
```

### 3.1 Ground truth, or: how to know that a recovered name is right

A recovery tool that prints 40,000 names looks impressive and proves nothing. I needed an oracle.

- The published `ilspycmd` 11.3.0.10298 (linux-x64) is the *subject*: stripped, 20.8 MB, exactly
  one symbol (`DotNetRuntimeDebugHeader`).
- I rebuilt the same commit (`fd0a28d0f`) with the same ILCompiler (10.0.16) in a Fedora container,
  with `StripSymbols=false`, a map file and an mstat file. The `__managedcode` section of my build
  has exactly the size of the published one (0x92fac6 bytes) and differs only in rip-relative
  displacements, so offsets within managed code line up 1:1. ILC is deterministic enough for that.
- `objcopy --strip-debug --strip-unneeded` of my build gives a second stripped subject whose data
  sections line up with the unstripped twin as well (needed to score MethodTables: `.hydrated`
  differs by 64 bytes between the published binary and my build).
- `score` then walks the ELF symbols of the unstripped twin: is there a recovered name at this
  address, and do its type and method name occur in the mangled symbol?

Lesson: the build had three traps unrelated to NativeAOT (lock files need the RID switch; Roslyn
strong-name signing needs SHA-1, which the container's crypto policy forbids; a leftover
zero-byte DLL after a crash). An oracle costs an hour, and it was the best hour spent.

### 3.2 Loading a stripped ELF: relocations first, then rehydration

A NativeAOT ELF is a PIE. Two things stand between the file and readable data:

1. `R_X86_64_RELATIVE` relocations (5,176 of them) - the loader maps the segments and applies them.
2. **Dehydrated data.** Almost everything with pointers in it (MethodTables, frozen objects,
   dispatch cells; 5.8 MB) is *not in the file*. Section 207 holds a 2.9 MB command stream that
   the startup code replays into the zero-filled `.hydrated` section: `Copy`, `ZeroFill`,
   `PtrReloc`, `RelPtr32Reloc` and two inline variants, with a fixup table behind the stream.

Replaying it takes about 40 lines. The by-product matters more than the bytes: **the set of
locations where a pointer was written** (relocation targets plus rehydration relocs). That set is
what makes the next steps reliable.

The module header (`RTR\0`, version 16.0 = .NET 10) is found by a signature scan over data
sections; 34 section rows give the address of every table used below.

### 3.3 The cheap 93%: stack trace map joined with embedded metadata

Section 327 maps code addresses to method handles; section 313 is the `Internal.Metadata.NativeFormat`
blob (1.16 MB, 71 assemblies with versions, 5,441 type definitions). I copied the runtime's own
MIT-licensed reader instead of writing one (`TestTools/naot/vendor/runtime`).

Result on ilspycmd: **43,855 method bodies** with declaring type, name, full signature and
assembly, in about a second. That alone names 86.7% of the 50,588 function symbols.

What the map leaves out, and why:

- methods that are already in the reflection invoke map (they are found there instead),
- bodies folded into an identical one,
- everything compiler-generated: unboxing stubs, delegate thunks, reflection invoke stubs.

### 3.4 Types: 35,081 of 35,081 MethodTables, 0 false positives

There is no table of all MethodTables. The TypeMap covers only the 5,172 types that have metadata;
ilspycmd has 35,081 (generic instantiations, arrays, canonical forms).

My approach: every MethodTable has, behind its vtable and interface list, a relative pointer to the
module's TypeManager indirection cell (section 204). So: for every 8-aligned address in `.hydrated`,
compute where that field would be from the vtable and interface counts, and check whether it
points at the cell.

The first version found 35,081 real ones **plus garbage** (an "interface" with 60,000 vtable
slots, which then mis-named thousands of functions as its virtual methods). The second version
required every vtable entry to be a code pointer and rejected 23,485 real ones. Two facts I had to
learn from the rejects:

- the vtable slot of a generic instantiation can hold a pointer to its **generic dictionary**
  (data, not code),
- interface slots may legitimately be null.

The rule that works: every non-null related-type, vtable and interface entry must sit **on a
location where a pointer was written** (3.2), and candidates that reference a non-MethodTable are
removed until nothing changes. Scored against the `_ZTV*` symbols of the unstripped twin:
found 35,081, missed 0, extra 0.

Naming them:

| Source | Count | How |
|---|---|---|
| TypeMap | 5,172 | MethodTable -> metadata handle |
| Composed | 29,898 | generic definition + arguments, array/pointer/byref + element, all read from the MethodTable itself |
| Name hash | 1 | `System.__Canon`, which has no metadata; the stored hash equals the hash of the name |
| unnamed | 10 | types with neither metadata nor structure, e.g. `StepLimitReachedException` (only ever thrown), `Boxed_TypedReference` |

Every named type agrees with its symbol (35,071 of 35,071). The stored name hash agrees with the
hash computed from the metadata name for all 5,172 TypeMap entries, so the hash is an independent
check of the TypeMap, not just a fallback.

Besides the name, each MethodTable gives: base type, interface list, instance size, GC reference
offsets (from the GCDesc in front of it), vtable with code addresses, sealed vtable, dispatch map
(interface slot -> implementing slot), finalizer.

### 3.5 From 93% to 99.99%: naming the code the maps omit

Each step was driven by the list of "not recovered" symbols that `score` prints.

| Step | Source of the name | Bodies |
|---|---|---|
| Reflection invoke map (306) | entry point of reflection-callable methods, with exact generic arguments | 1,956 |
| Unwind data | An unboxing stub's LSDA has an "associated data" pointer to the method it forwards to | 1,679 |
| VTable slots | A slot's method name is known if *any* override in the hierarchy is named: the introducing ancestor and slot index identify the method | 1,338 |
| Delegate thunks | Every delegate type overrides `Delegate.GetThunk(int)`, the only virtual `System.Delegate` adds. Its body is a `switch` compiled to a jump table whose cases return the six thunk addresses. Decode the table, name the thunks by index | 1,274 |
| Type data | finalizers; reflection `DynamicInvoke` stubs (labeled with a method that uses them) | 484 |

Final score, stripped twin against its symbols:

```
ground truth: 50588 distinct symbol addresses in managed code
  recovered a name for 50584 (99.99%); name agrees with the symbol for 50516 (99.87% of named)
MethodTables: ground truth 35081, found 35081, missed 0, extra 0
```

The 68 "disagreements" are mangling aliases (`System.Byte` is `UInt8` in ILC's mangling). The four
unnamed bodies are `__StartupCodeMain`, `MainMethodWrapper` and two folded constructors. On the
published binary the same run attributes 56,517 of 56,521 unwind ranges (methods plus their
catch/finally funclets) and 100.0% of the 9.19 MB of managed code to a named method.

Mistakes worth recording:

- Propagating slot names blindly named every delegate's `GetThunk` after `ThrowBodyRemoved()`,
  because folding puts unrelated bodies into the same slot of sibling types. A name only speaks
  for a slot if the named body belongs to the type that owns the vtable.
- Inherited vtable slots and inherited finalizers must not be attributed to the derived type.
- The scorer itself was wrong twice (it kept one symbol per address although folded bodies carry
  several; it compared `.hydrated` offsets across two builds that differ by 64 bytes). A wrong
  oracle is worse than none - both showed up as implausible numbers, not as crashes.

### 3.6 Everything that is not a method name

`naot dump` on the published ilspycmd:

| What | Count | Source |
|---|---|---|
| String literals | 10,136 | frozen object region (206): walk object by object, size from the MethodTable |
| Other frozen objects | 5,504 | same walk: 430 `RuntimeType`, 308 preallocated delegates, arrays, boxed constants |
| Embedded resources | 11 files, 157,979 bytes | sections 324/325; e.g. the Mermaid HTML template of ILSpyX, byte-identical |
| Field locations | 368 | FieldAccessMap (309): offset of instance fields, statics base of static fields |
| Interface call sites | 20,443 dispatch cells | no table in .NET 10: a cell is a pointer to the resolver stub followed by a tagged relative pointer to the interface MethodTable; the slot number terminates each run |
| Interface slot names | 597 | dispatch maps: the name of the implementing method names the interface slot |
| EH clauses | per method | LSDA: try range, handler funclet, caught type as MethodTable |

Only 368 fields have a location because the field map covers reflection-visible fields only. The
metadata has *names and types* for many more fields, but no offsets; the GC descriptor says which
offsets hold references. Field layout is where real guessing would start.

### 3.7 Reading a method body

With all of the above, a disassembly reads very differently. `naot disasm` on a small sample
(`TestTools/naot/samples/shapes`), stripped binary, nothing but the image as input:

```
; Shapes.Program.TotalArea(System.Collections.Generic.IEnumerable`1<Shapes.IShape>,Shapes.Verbosity)
;   try 0x12f928..0x12f9c6 -> handler 0x12f9e2 kind 1
  lea     r11, [rel 173060h]     ; interface System.Collections.Generic.IEnumerable`1<Shapes.IShape> slot 1 = GetEnumerator()
  call    qword [r11]
  ...
  lea     r11, [rel 172D00h]     ; interface System.Collections.IEnumerator slot 0 = MoveNext()
  call    qword [r11]
  ...
  lea     rsi, [rel 17B5B8h]     ; typeof Shapes.Rectangle
  cmp     [r15], rsi
  je      short 000000000012F965h
  lea     rsi, [rel 16EC68h]     ; "circle"
  jmp     short 000000000012F96Ch
  lea     rsi, [rel 170110h]     ; "rectangle"
  lea     rdi, [rel 16E3F0h]     ; "adding "
  call    00000000000E5DD0h      ; System.String.Concat(System.String,System.String)
  call    00000000000DF840h      ; System.Console.WriteLine(System.String)
  ...
  movsd   xmm0, [r15+10h]
  mulsd   xmm0, [r15+18h]        ; Rectangle.Area() inlined: width * height
```

This is also the honest picture of what a "decompiler" would face: the `foreach` is there, the
`finally` is there, the strings are there - but `shape.Name` and `shape.Area()` are gone. The
compiler proved that only `Circle` and `Rectangle` implement `IShape`, replaced both interface
calls by a type check and inlined the bodies. The source-level structure is not in the binary
any more; no amount of metadata brings it back.

### 3.8 What a developer can take away: the hardening variants

The sample was built three ways and scored against its own symbols:

| Variant | Method names | MethodTables found / named | String literals |
|---|---|---|---|
| default | 2,627 of 2,629 (99.9%) | 1,059 / 1,055 | 765 |
| `StackTraceSupport=false` | 536 of 2,305 (23.3%), mostly "type + slot number" | 1,013 / 1,008 | - |
| the above + `UseSystemResourceKeys`, `DebuggerSupport=false`, size optimization, body folding | 569 of 2,416 (23.6%) | 989 / 984 | 763 |

- `StackTraceSupport=false` empties the stack trace map (4 bytes) and with it almost all method
  names. What remains are entry points of reflection-visible methods and "virtual slot n of type T".
- **Type names, base types, interfaces, instance sizes and GC layouts survive every switch**: the
  hardened binary still names `Shapes.Circle : Shapes.Shape, Shapes.IShape`, 32 bytes, one
  reference at offset 8, and `Shapes.Registry<string, Shapes.Shape>`.
- String literals survive everything. `"shapes-demo: the quick brown fox"` is a `const` and sits
  in the frozen region of all three.
- `Main` stays named in all variants (it is in the invoke map).
