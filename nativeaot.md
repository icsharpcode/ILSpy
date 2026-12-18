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
