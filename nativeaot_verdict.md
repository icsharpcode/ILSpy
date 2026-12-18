# NativeAOT recovery: verdict

Branch `nativeaot-recovery`, 2026-12-18. This file stands in for a pull request description: the
branch is pushed for reference, not proposed for merging. The full record (prompt, sources, every
experiment with its mistakes) is [`nativeaot.md`](nativeaot.md); the tool is
[`TestTools/naot`](TestTools/naot/README.md).

Everything measured here was measured on **.NET 10, x64**. Linux ELF results are scored against
ground truth. Windows PE results are counts from an end-to-end run with no ground truth. Third-party
tools named below were **read, not run**, unless stated otherwise.

## 1. Research summary

The question came from the 2025 developer meeting (#3420), where NativeAOT was set aside as "too
much guess work in native code for basically what would be too little information for .NET
developers", and from #3649, which asks to dump NativeAOT metadata or generate PDBs.

What the survey of the last three years found:

- **Two generations of tools.** The first (Washi's `ghidra-nativeaot`, 2024-2025, and its IDA and
  Binary Ninja ports) rehydrates data and crawls MethodTables, and gets structure without names.
  The second (about a dozen GitHub projects, most from 2026) parses the embedded reflection
  metadata and the stack trace map and gets real method names. Almost all of the second
  generation is Windows x64 PE only.
- **Malware analysts mostly do not parse metadata.** Published write-ups rely on strings and on
  signatures built from a reference build with symbols (FLIRT, WARP, instruction hashes).
- **The runtime team will not provide a dumper** (dotnet/runtime #93863), and the format is an
  internal detail of the compiler that changed in every release from .NET 8 to .NET 11 without a
  version marker in the metadata blob.
- **Nobody writes symbols back into the binary, nobody generates PDB or DWARF, nobody lifts native
  code to IL or C#.** #3649 stalled on "which PDB format, for which consumer?".

What the experiments found, on the stripped `ilspycmd` 11.3 published for linux-x64 (20.8 MB),
with nothing but the file as input, in about 2 seconds:

| Recovered | Result | Checked against |
|---|---|---|
| Managed functions with type, method, signature, assembly | 50,584 of 50,588 (99.99%) | symbols of an unstripped rebuild of the same commit |
| MethodTables (types incl. generic instantiations, arrays) | 35,081 of 35,081, none extra; 35,071 named | same |
| String literals | 10,136 | not scored |
| Embedded resources | 11 files, 157,979 bytes | spot check |
| Interface call sites resolved to interface and slot | 20,443 | not scored |
| Blocks of static fields with their owning type | 9,008 | spot check of four against symbols |
| Native runtime helpers, named from a donor build | 533 of 533 with a matching runtime flavor; 592 of 622 with a mismatched one | symbols |

How much of the *original program* that is, per IL assembly that went into the build:

| Assembly | Types present | Methods with locatable code |
|---|---|---|
| ilspycmd | 100% | 98.1% |
| ICSharpCode.BamlDecompiler | 100% | 98.9% |
| ICSharpCode.Decompiler | 75.1% | 64.7% |
| Mono.Cecil | 53.4% | 35.5% |
| System.Private.Xml | 18.2% | 11.2% |

The missing part is not a recovery failure. Trimming and inlining removed it from the binary.

What the developer of the binary can take away (measured on a small sample, not on ilspycmd):

| Build | Method names | Types found / named | String literals |
|---|---|---|---|
| default | 99.9% | 1,059 / 1,055 | 765 |
| `StackTraceSupport=false` | 23.3%, mostly "type + slot number" | 1,013 / 1,008 | 764 |
| that plus size optimization, folding, `UseSystemResourceKeys`, `DebuggerSupport=false` | 23.6% | 989 / 984 | 763 |

Type names, base types, interfaces, instance sizes, GC layouts and string literals survived every
switch tried.

## 2. Approaches: taken, rejected, not done

### Taken

| Approach | Why | Outcome |
|---|---|---|
| Load the file statically: apply relative relocations, then replay the dehydration stream | Most data with pointers is not in a Linux binary until startup code writes it | Works. The by-product, the set of locations where a pointer was written, is what makes the type scan reliable |
| Copy the runtime's own metadata reader (MIT) | The format has no other reader and no specification | Works for .NET 10. Ties the tool to one runtime version |
| Stack trace map joined with embedded metadata | The runtime's own address-to-method table | 86.7% of the function symbols alone |
| Find MethodTables by scanning for the field that points at the module's TypeManager cell | There is no table of all types; crawling from roots cannot find a type nothing points at | Exact (0 missed, 0 extra) once candidates must sit on written pointers |
| Name types from the TypeMap, by composition (generic arguments, array elements), and by name hash | Only 5,172 of 35,081 types have metadata | 35,071 named, all agree with symbols |
| Reflection invoke map, unwind data of unboxing stubs, vtable slot propagation, `Delegate.GetThunk` jump tables | Each closes one category of the "not recovered" list | 86.7% to 99.99% |
| Donor matching for native code, with function starts discovered through the call graph | The image says nothing about `RhpNewFast` and friends | All correct when the donor has the same GC flavor |
| Write names back with `objcopy --add-symbol` | Nobody had tried; ordinary tools then just work | 122,059 symbols in 0.17 s, binary still runs, `gdb` and `objdump` show .NET names |
| Ghidra headless, fed by a small Java script (labels plus rehydrated data) | The prompt asked whether chaining a native decompiler helps | Run on the sample only (40 s). Output reads close to the C# source |
| Emit ECMA-335 assemblies, declarations only, with a `[NativeCode]` attribute per located method | Output that ILSpy opens without any change to ILSpy | 72 assemblies, 6,262 types, 33,194 methods; decompiles without errors |
| Ground-truth scoring against an unstripped twin | A list of 40,000 names proves nothing | Caught two bugs in the recovery and two in the scorer |

### Tried and rejected

| Approach | Why it failed |
|---|---|
| Accept every address whose TypeManager field matches as a MethodTable | Produced garbage types, one with 60,000 "vtable slots", which then mis-named thousands of functions |
| Require every vtable entry to be a code pointer | Rejected 23,485 real types: generic instantiations keep a pointer to their generic dictionary in a vtable slot, and interface slots may be null |
| Propagate a virtual slot's name from any named body in that slot | Body folding puts unrelated code into sibling types' slots; every delegate's `GetThunk` was named `ThrowBodyRemoved()` |
| Donor matching on functions as delimited by unwind data | Found 76. The C++ part of the runtime has no unwind tables, so a stripped binary does not say where its native functions start |
| Blank all call targets when comparing donor functions | Thin wrappers that differ only in the libc function they call became identical |
| PE code paths written from the runtime sources without running them | Three of three were wrong (pointer width, unwind block offset, funclet parents) |
| Guess the managed code range in a PE from the lowest and highest named method | Unnecessary: the PE debug directory still lists `.managedcode$I` and `.unbox$M` with address and size |

### Considered and not done

| Approach | Reason |
|---|---|
| Lift native code back to IL or C# | No prior art, and the sample shows why: devirtualization and inlining leave nothing to lift back to |
| Generate a PDB or DWARF | No consumer was identified; a symbol table answered the practical need |
| Write the ELF symbol table directly, with sizes | `objcopy` was enough to prove the point. Costs: native code is still misattributed by debuggers |
| Dump process memory at runtime instead of rehydrating statically | Requires executing the subject |
| Clean-room or generated metadata reader covering several runtime versions | Effort; it is the right answer for a product, see section 5 |
| GC info, generic dictionaries, field layout inference, typed prototypes for Ghidra | Time. aot-atlas shows the first two are decodable |
| .NET 8, 9, 11; arm64; Mach-O | No test subjects prepared; the disassembly-based steps are x64-specific |
| Custom attributes, events, generic constraints in the emitted assemblies | The data is in the metadata; the emitter does not write it |
| Running the existing third-party tools for comparison | Most are Windows-only and the comparison was not the question |

## 3. Useful tools

In this branch (`TestTools/naot`, needs only the .NET SDK):

| Command | Use |
|---|---|
| `naot info` | What is in the file, how much was identified and from which source |
| `naot dump` | TSV tables, extracted resources, `symbols.objcopy`, and `labels.tsv` plus `hydrated.bin` for other tools |
| `naot disasm` | Disassembly with every address annotated: method, type, string literal, interface slot, runtime helper |
| `naot emit` | ECMA-335 assemblies for ILSpy |
| `naot coverage` | Recovered content against the original IL assemblies |
| `naot score` | Recovered names against an unstripped build |
| `ghidra/NaotImport.java` | Ghidra pre/post script |

Outside this branch:

| Tool | Good for | Limits |
|---|---|---|
| [ghidra-nativeaot](https://github.com/Washi1337/ghidra-nativeaot) (Washi) | Rehydration and type hierarchy inside Ghidra; the reference for the first generation | No managed names |
| [NAOTomy](https://github.com/tom9011/NAOTomy) (MIT) | Closest to this work on Windows: names, fields, dummy assemblies with custom attributes, scripts for IDA, Binary Ninja and Ghidra | win-x64 PE, .NET 10/11, no rehydration |
| [aot-atlas](https://github.com/SUT0L/aot-atlas) | Deepest analysis: GC info, generic dictionaries, control flow, statics | PE x64 only, **no license** (ideas only), no accuracy numbers |
| [Corvus](https://github.com/Albasha0x0/Corvus) (Apache-2.0) | The only other one claiming ELF and Mach-O with rehydration | Assessed from doc comments |
| [dotsider](https://github.com/willibrandon/dotsider) (MIT) | Clean-room metadata reader for .NET 8-11, created in response to #3649 | Names and strings only |
| IDA ports with FLIRT signatures (`advancedmonitoring/ida-nativeaot`, `ZackMount/NativeAOT-Signatures`) | Naming runtime code by signature | No reflection metadata |
| Ghidra 12.2, binutils (`objcopy`, `objdump`), `gdb` | Consumers of the output | Ghidra needs a JDK, not a JRE |
| ILC switches `StripSymbols=false`, `IlcGenerateMapFile`, `IlcGenerateMstatFile` | Building a ground-truth twin or a donor | Needs the native toolchain of the target OS |

## 4. Verdict: is what can be recovered worth the tools it takes?

### The average user

The baseline is someone who opens an IL assembly in ILSpy and sees everything: every type and
member, attributes, resources, and every method body as C#.

What the same person gets from a NativeAOT binary, by layer and by what they must install:

| They get | Extra tools | Extra skill |
|---|---|---|
| Assembly list with versions; type tree; base types and interfaces; method signatures; extracted resources; a list of string literals | None beyond the tool itself. If the emitter ran first, ILSpy as it is today | None |
| For types the program reflects over: private fields, constants, properties, parameter names | Same | None |
| For all other types: only the methods that still exist as code, parameters named `P_0`, no fields | Same | Knowing why things are missing |
| What a method does, as annotated x64 disassembly | Same | Reading assembly |
| What a method does, as pseudo-C | Ghidra and a JDK, or another native decompiler | Reading native decompiler output |
| The C# source | Not available with any tool | - |

Concretely, in the emitted `ilspycmd.dll` the program class has its fields, constants and async
state machines, because the command-line parser reflects over it. In the sample, `Shapes.Circle`
is an empty class: nothing reflects over it and its methods were inlined into their callers. A
third of `ICSharpCode.Decompiler` and nine tenths of `System.Private.Xml` are simply not in the
binary. If the developer set `StackTraceSupport=false`, about three quarters of the method names
are gone as well.

**Verdict for this user: limited, and mostly not a matter of tools.** The part that needs no
extra tool, the declarations, answers "what is in this binary" well and "what does it do" not at
all. Installing Ghidra does not change that for someone who came for C#: the output is honest but
it is native-code reading, and the sample shows the compiler having replaced two interface calls
by a type check and two inlined bodies. The realistic value is that of the ReadyToRun view: an
inventory with addresses. The realistic risk is the expectation gap: a tool called ILSpy that
opens the file will be expected to show source.

### The security researcher

The baseline is someone who already has Ghidra, IDA or Binary Ninja and the skill to use them, and
who today starts a NativeAOT sample with strings and, at best, signatures from a reference build.

**Would they save time?** With stack traces left on, clearly yes, for these steps:

- *Naming.* Every managed function and every type in about 2 seconds, without building a
  reference binary. The signature route needs the exact runtime version, a build, and names only
  what the reference contains; one published write-up reports going from 34 to 3,918 identified
  functions that way.
- *Rehydration without execution.* On Linux the data is not in the file. One write-up obtained
  strings by dumping the process at the `RehydrateData` call. Replaying the stream statically
  avoids running the sample.
- *Call sites.* Interface dispatch cells resolved to interface and slot, allocations shown as
  `RhpNewFast(typeof X)`, string literals and catch types at their point of use. These are the
  things otherwise worked out by hand, one cross-reference at a time.
- *Separating the program from the framework.* Every function carries its assembly, so the 207
  methods of the application can be read without wading through 50,000 of the framework.

**Would they glean useful information when the author hardened the build?** Yes, less. In the
hardened sample the method names are gone, but the entry point, all type names with hierarchy and
layout, all string literals, the caught exception types and the allocation sites remain. That is a
better starting point than strings alone. Type data cannot be removed without breaking the
program; names in the metadata can be.

**What it costs them in tools:** the .NET SDK for the harness, nothing else they do not already
have. Only the donor step needs a native toolchain and the right runtime packages.

**What limits the value today, specific to this audience:**

- The harness was only run on **.NET 10**. Samples in the wild are also built with .NET 7, 8 and
  9, whose metadata layout differs. Until a reader per version exists, the answer for those
  samples is "use one of the Windows tools in section 3".
- **Windows PE is unscored**, and most samples are Windows PE.
- Nothing here was tested against **tampered or obfuscated** metadata. Washi's point stands:
  metadata can contain garbage, MethodTables cannot.
- Only a **Ghidra** script exists, and it applies names, not types. No struct layouts, no typed
  prototypes, no IDA or Binary Ninja integration.
- No arm64, no macOS.

**Verdict for this user: yes, it saves time and yields information they do not get otherwise,
with no installation burden.** It is the audience the output fits as it is.

### Both together

The two halves of the 2025 sentence come apart along this line. "Too much guess work" is no
longer true for locating and naming; it is true for bodies, and for the format itself, which has
to be re-learned with every runtime release. "Too little information for .NET developers" is true
for the developer who wants source and false for the analyst who wants a map.

## 5. Recommendations

1. **Do not promise decompilation.** If ILSpy does anything here, call it a viewer and model it on
   the ReadyToRun plugin: assemblies, types and members from the embedded metadata in the tree,
   annotated disassembly as the "language".
2. **Decide on the maintenance cost before writing code.** The format changed in .NET 8, 9, 10 and
   11. A viewer needs a metadata reader per supported runtime (copied per release, or generated
   from the runtime's schema as dotsider and mineo333 do) and a test binary with a ground-truth
   twin per version and platform. Without the twin there is no way to know a reader is right.
3. **Consider the cheap route first: a converter.** `naot emit` already produces assemblies that
   ILSpy opens unchanged. Shipping that as a separate tool needs no change in ILSpy and no promise
   in its name. It would need custom attributes, events and generic constraints added.
4. **Answer #3649 with the symbol-table result.** The request was a PDB; the experiment suggests a
   symbol table serves debuggers and profilers with far less effort. Worth posting there; this
   branch does not do so.
5. **Close the measurement gaps before trusting the numbers elsewhere:** score a Windows build
   against its linker map; run .NET 8, 9 and 11; rebuild ilspycmd with `StackTraceSupport=false`
   (the hardening numbers come from a 2,600-function sample).
6. **If the analyst audience matters,** the next steps in order of value are: typed prototypes and
   struct layouts for Ghidra, a symbol table with sizes, older runtime versions, arm64.
7. **Do not merge this branch as it is.** It vendors ten runtime source files for one runtime
   version, its real test (`score`) cannot run in CI, and half of what it does exists for
   Windows in NAOTomy under the MIT license. Keep it as the reference for the decision.

## 6. Caveats on this document

- One application and one sample, one runtime version, one architecture.
- Ghidra was run on the 1.4 MB sample only, never on the 20 MB binary.
- The prior-art table rests on research agents reading source and READMEs; forums such as
  unknowncheats, guidedhacking and reddit could not be searched.
- The work took about one hour of the five that were budgeted. The open items in section 2 are
  open because of scope, not because they were found to be hard.
