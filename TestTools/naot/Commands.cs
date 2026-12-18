// Copyright (c) 2026 Christoph Wille
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software
// without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
// to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
// PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

using System.Text;
using System.Text.RegularExpressions;

namespace NativeAotRecovery;

static partial class Commands
{
	public static void Info(Recovery r)
	{
		var (img, mod) = (r.Img, r.Mod);
		Console.WriteLine($"{img.Path}: {(img.IsPE ? "PE32+" : "ELF64")}, image size 0x{img.Size:x}, {img.RelativeRelocs} base relocations, {img.Symbols.Count} symbols");
		Console.WriteLine($"module header at 0x{mod.HeaderRva:x}, version {mod.Major}.{mod.Minor}, {mod.Sections.Count} sections" +
			(mod.Hydrated.End != 0 ? $", rehydrated 0x{mod.Hydrated.Start:x}..0x{mod.Hydrated.End:x} ({mod.Hydrated.End - mod.Hydrated.Start} bytes)" : ", not dehydrated"));
		foreach (var (id, range) in mod.Sections)
			Console.WriteLine($"  {id} {(Enum.IsDefined((RtrSection)id) ? ((RtrSection)id).ToString() : "?"),-36} 0x{range.Start:x8} {(range.End > range.Start ? range.End - range.Start : 0),9}  {img.SectionOf(range.Start)?.Name}");

		Console.WriteLine($"assemblies (scopes): {r.Md.Reader.ScopeDefinitions.Count}, type definitions: {r.TypeDefinitions.Count}");
		Console.WriteLine($"managed code 0x{r.ManagedCode.Start:x}..0x{r.ManagedCode.End:x}, unboxing stubs 0x{r.UnboxStubs.Start:x}..0x{r.UnboxStubs.End:x}");
		Console.WriteLine($"stack trace map: {r.Bodies.Count} bodies; invoke map: {r.InvokeMapEntries} entries; exact generic method instantiations: {r.ExactInstantiationEntries}");

		var managed = r.Functions.Where(f => f.Start >= r.ManagedCode.Start && f.Start < r.ManagedCode.End).ToList();
		long bytes = managed.Sum(f => (long)f.Size), namedBytes = 0;
		int named = 0, funclets = 0;
		var bySource = new SortedDictionary<CodeSource, (int Count, long Bytes)>();
		foreach (var f in managed)
		{
			if (f.Parent != 0)
				funclets++;
			if (r.NameOf(f.Start, out _) is not { } name)
				continue;
			named++;
			namedBytes += f.Size;
			bySource.TryGetValue(name.Source, out var s);
			bySource[name.Source] = (s.Count + 1, s.Bytes + f.Size);
		}
		Console.WriteLine($"unwind ranges in managed code: {managed.Count} ({funclets} funclets), {bytes} bytes");
		Console.WriteLine($"  attributed to a named method: {named} ({100.0 * named / managed.Count:f1}%), {namedBytes} bytes ({100.0 * namedBytes / bytes:f1}%)");
		foreach (var (source, s) in bySource)
			Console.WriteLine($"    {source,-18} {s.Count,6} ranges {s.Bytes,9} bytes");

		Console.WriteLine($"MethodTables: {r.Types.Tables.Count} ({r.Types.Rejected} candidates rejected); TypeMap entries whose name hash equals the stored hash: {r.Types.HashAgreed}/{r.Types.HashChecked}");
		foreach (var g in r.Types.Tables.Values.GroupBy(t => t.Source).OrderBy(g => g.Key))
			Console.WriteLine($"    {g.Key,-14} {g.Count()}");
	}

	[GeneratedRegex("[^A-Za-z0-9]")]
	private static partial Regex NonAlnum();

	static string Sanitize(string s) => NonAlnum().Replace(s, "_");

	/// <summary>
	/// Scores the recovery against the symbol table of an unstripped build of the same program.
	/// The two files may be linked differently; managed code is matched by its offset in the
	/// managed code section, which ILC lays out deterministically.
	/// </summary>
	public static void Score(Recovery r, Image truth)
	{
		var truthManaged = truth.SectionByName("__managedcode") ?? throw new InvalidDataException("ground truth has no __managedcode section");
		long delta = (long)r.ManagedCode.Start - (long)truthManaged.Rva;
		if (truthManaged.Size != r.ManagedCode.End - r.ManagedCode.Start)
			Console.WriteLine($"warning: managed code sizes differ ({truthManaged.Size} vs {r.ManagedCode.End - r.ManagedCode.Start}), offsets may not line up");

		int total = 0, named = 0, agree = 0;
		var missed = new Dictionary<string, int>();
		var missedSamples = new Dictionary<string, string>();
		var disagreements = new List<string>();
		var bySource = new SortedDictionary<CodeSource, (int Named, int Agree)>();
		foreach (var (address, symbol) in truth.Symbols)
		{
			if (address < truthManaged.Rva || address >= truthManaged.Rva + truthManaged.Size)
				continue;
			total++;
			ulong rva = (ulong)((long)address + delta);
			if (!r.Names.TryGetValue(rva, out var name))
			{
				string category = Categorize(symbol);
				missed[category] = missed.GetValueOrDefault(category) + 1;
				missedSamples.TryAdd(category, symbol);
				continue;
			}
			named++;
			// A symbol is "<assembly>_<mangled type>__<mangled method>"; the recovered name agrees
			// when its method name and the simple name of its type both occur in the symbol.
			string member = name.Member;
			int cut = member.IndexOfAny(new[] { '(', '<' }, 1);
			string method = Sanitize(cut > 0 ? member[..cut] : member);
			string type = name.Type;
			int generic = type.IndexOf('<');
			if (generic > 0)
				type = type[..generic];
			string simpleType = Sanitize(type[(type.LastIndexOf('.') + 1)..]);
			string sanitized = Sanitize(symbol);
			bool ok = name.Source == CodeSource.VTableSlot
				? sanitized.Contains(simpleType)
				: sanitized.Contains(method) && sanitized.Contains(simpleType);
			bySource.TryGetValue(name.Source, out var s);
			bySource[name.Source] = (s.Named + 1, s.Agree + (ok ? 1 : 0));
			if (ok)
				agree++;
			else if (disagreements.Count < 25)
				disagreements.Add($"    0x{rva:x8} {name.Source,-12} {name.Name}\n               truth: {symbol}");
		}
		Console.WriteLine($"ground truth: {total} distinct symbol addresses in managed code");
		Console.WriteLine($"  recovered a name for {named} ({100.0 * named / total:f2}%); name agrees with the symbol for {agree} ({100.0 * agree / Math.Max(1, named):f2}% of named)");
		foreach (var (source, s) in bySource)
			Console.WriteLine($"    {source,-18} named {s.Named,6}  agree {s.Agree,6}");
		Console.WriteLine($"  not recovered: {total - named}, by kind of symbol:");
		foreach (var (category, count) in missed.OrderByDescending(kv => kv.Value).Take(25))
			Console.WriteLine($"    {count,6}  {category,-34} e.g. {missedSamples[category]}");
		var truthHydrated = truth.SectionByName(".hydrated");
		if (truthHydrated != null && r.Mod.Hydrated.End != 0)
		{
			long shift = (long)r.Mod.Hydrated.Start - (long)truthHydrated.Rva;
			var expected = truth.AllSymbols.Where(kv => kv.Name.StartsWith("_ZTV", StringComparison.Ordinal) && kv.Rva >= truthHydrated.Rva).Select(kv => (ulong)((long)kv.Rva + shift)).ToHashSet();
			int found = expected.Count(r.Types.Tables.ContainsKey);
			Console.WriteLine($"MethodTables: ground truth {expected.Count}, found {found}, missed {expected.Count - found}, extra {r.Types.Tables.Keys.Count(k => !expected.Contains(k))}");
			foreach (var g in expected.Where(a => !r.Types.Tables.ContainsKey(a) && r.Img.Contains(a, 0x40)).GroupBy(r.Types.Explain).OrderByDescending(g => g.Count()).Take(8))
				Console.WriteLine($"    {g.Count(),6} missed: {g.Key}  e.g. 0x{g.First():x}");
		}
		Console.WriteLine("  sample disagreements:");
		foreach (var d in disagreements)
			Console.WriteLine(d);
	}

	static string Categorize(string symbol)
	{
		foreach (var marker in new[] { "<unbox>", "__unbox_", "unbox_", "__GenericLookupFromDict", "__GenericLookupFromType", "GenericLookup", "__InstantiatingStub", "Instantiating", "__DelegateThunk", "__Stub", "__RawCalliHelper", "__CalliMarshallingMethodThunk", "_DelegateInvoke", "__DynamicInvoke", "__PInvoke", "__StartupCodeMain", "__managed__", "__ValueTypeGetFieldHelper", "__GetFieldHelper", "__SetFieldHelper", "__Canon", "___c__", "_d__", "__b__", "__g__", "__cctor", "__ctor", "$" })
			if (symbol.Contains(marker, StringComparison.Ordinal))
				return "contains " + marker;
		int sep = symbol.LastIndexOf("__", StringComparison.Ordinal);
		return sep > 0 ? "method named " + symbol[(sep + 2)..] : "other";
	}
}
