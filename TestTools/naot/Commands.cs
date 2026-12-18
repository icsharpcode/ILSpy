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
		// Identical bodies are folded, so one address can carry several symbols; any of them is right.
		var aliases = truth.AllSymbols.ToLookup(x => x.Rva, x => x.Name);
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
			bool ok = type.StartsWith("<reflection>", StringComparison.Ordinal) ? symbol.Contains("<DynamicInvoke>") : aliases[address].Select(Sanitize).Any(sanitized => name.Source == CodeSource.VTableSlot
				? sanitized.Contains(simpleType)
				: sanitized.Contains(method) && sanitized.Contains(simpleType));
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
			int namedTables = 0, agreeTables = 0;
			var wrong = new List<string>();
			foreach (var (address, symbol) in truth.AllSymbols)
			{
				if (!symbol.StartsWith("_ZTV", StringComparison.Ordinal) || !r.Types.Tables.TryGetValue((ulong)((long)address + shift), out var mt) || mt.Name == null)
					continue;
				namedTables++;
				// compare the simple name of the type (or of the generic definition / array element)
				string simple = mt.Name;
				int lt = simple.IndexOf('<');
				if (lt > 0)
					simple = simple[..lt];
				simple = Sanitize(simple.TrimEnd('[', ']', ',', '*', '&'));
				simple = simple[(simple.LastIndexOf('_', Math.Max(0, simple.Length - 2)) + 1)..];
				if (Sanitize(symbol).Contains(simple) || Primitive(simple) is { } alias && symbol.Contains(alias))
					agreeTables++;
				else if (wrong.Count < 12)
					wrong.Add($"    0x{mt.Rva:x8} {mt.Source,-9} {mt.Name}\n               truth: {symbol}");
			}
			Console.WriteLine($"  named {namedTables}; simple name agrees with the symbol for {agreeTables} ({100.0 * agreeTables / Math.Max(1, namedTables):f2}%)");
			wrong.ForEach(Console.WriteLine);
			foreach (var g in expected.Where(a => !r.Types.Tables.ContainsKey(a) && r.Img.Contains(a, 0x40)).GroupBy(r.Types.Explain).OrderByDescending(g => g.Count()).Take(8))
				Console.WriteLine($"    {g.Count(),6} missed: {g.Key}  e.g. 0x{g.First():x}");
		}
		Console.WriteLine("  sample disagreements:");
		foreach (var d in disagreements)
			Console.WriteLine(d);
	}

	static string Primitive(string name) => name switch {
		"Byte" => "UInt8", "SByte" => "Int8", "Boolean" => "Bool", "IntPtr" => "IntPtr", "UIntPtr" => "UIntPtr", _ => null,
	};

	static string Categorize(string symbol)
	{
		foreach (var marker in new[] { "<unbox>", "__unbox_", "unbox_", "__GenericLookupFromDict", "__GenericLookupFromType", "GenericLookup", "__InstantiatingStub", "Instantiating", "__DelegateThunk", "__Stub", "__RawCalliHelper", "__CalliMarshallingMethodThunk", "_DelegateInvoke", "__DynamicInvoke", "__PInvoke", "__StartupCodeMain", "__managed__", "__ValueTypeGetFieldHelper", "__GetFieldHelper", "__SetFieldHelper", "__Canon", "___c__", "_d__", "__b__", "__g__", "__cctor", "__ctor", "$" })
			if (symbol.Contains(marker, StringComparison.Ordinal))
				return "contains " + marker;
		int sep = symbol.LastIndexOf("__", StringComparison.Ordinal);
		return sep > 0 ? "method named " + symbol[(sep + 2)..] : "other";
	}
}

static partial class Commands
{
	public static void Unnamed(Recovery r)
	{
		foreach (var t in r.Types.Tables.Values.Where(t => t.Name == null))
			Console.WriteLine($"{t.Rva:x16} {t.KindName} flags={t.Flags:x8} size={t.BaseSize} vt={t.VTable.Length} if={t.Interfaces.Length} hash={t.Hash:x8} related={t.Related:x}");
	}
}

static partial class Commands
{
	/// <summary>Escapes separators, control characters and unpaired surrogates, which string literals may contain.</summary>
	static string Tsv(string s)
	{
		if (s == null)
			return "";
		var sb = new System.Text.StringBuilder(s.Length);
		for (int i = 0; i < s.Length; i++)
		{
			char c = s[i];
			if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
				sb.Append(c).Append(s[++i]);
			else if (c == '\\')
				sb.Append("\\\\");
			else if (c < ' ' || char.IsSurrogate(c) || c == 0x7f)
				sb.Append($"\\u{(int)c:x4}");
			else
				sb.Append(c);
		}
		return sb.ToString();
	}

	/// <summary>Writes everything recovered as tab-separated tables, plus the embedded resources.</summary>
	public static void Dump(Recovery r, string dir)
	{
		Directory.CreateDirectory(dir);
		using (var w = new StreamWriter(Path.Combine(dir, "methods.tsv")))
		{
			w.WriteLine("rva\tsize\tsource\tassembly\ttype\tmember\tinstantiations");
			foreach (var n in r.Names.Values)
				w.WriteLine($"0x{n.Rva:x}\t{r.FunctionAt(n.Rva)?.Size}\t{n.Source}\t{n.Scope}\t{Tsv(n.Type)}\t{Tsv(n.Member)}\t{Tsv(n.Instantiations == null ? "" : string.Join(" | ", n.Instantiations.Distinct()))}");
		}
		using (var w = new StreamWriter(Path.Combine(dir, "types.tsv")))
		{
			w.WriteLine("rva\tkind\tbasesize\tsource\tname\tbase\tinterfaces\tvtable\trefoffsets");
			string N(ulong a) => a == 0 ? "" : r.Types.Tables.TryGetValue(a, out var t) && t.Name != null ? t.Name : $"MT_{a:x}";
			foreach (var t in r.Types.Tables.Values)
				w.WriteLine($"0x{t.Rva:x}\t{t.KindName}\t{t.BaseSize}\t{t.Source}\t{Tsv(t.Name)}\t{Tsv(t.IsParameterized || t.IsArray ? "" : N(t.Related))}\t{Tsv(string.Join(" | ", t.Interfaces.Select(N)))}\t" +
					string.Join(" ", t.VTable.Select(v => $"0x{v:x}")) + "\t" + string.Join(" ", t.RefOffsets));
		}
		var frozen = Objects.ReadFrozen(r);
		using (var w = new StreamWriter(Path.Combine(dir, "strings.tsv")))
		{
			w.WriteLine("rva\tlength\ttext");
			foreach (var o in frozen.Where(o => o.Text != null))
				w.WriteLine($"0x{o.Rva:x}\t{o.Length}\t{Tsv(o.Text)}");
		}
		using (var w = new StreamWriter(Path.Combine(dir, "frozen-objects.tsv")))
		{
			w.WriteLine("rva\tsize\tlength\ttype");
			foreach (var o in frozen.Where(o => o.Text == null))
				w.WriteLine($"0x{o.Rva:x}\t{o.Size}\t{(o.Length < 0 ? "" : o.Length)}\t{Tsv(o.Type.Name)}");
		}
		var fields = Objects.ReadFields(r);
		using (var w = new StreamWriter(Path.Combine(dir, "fields.tsv")))
		{
			w.WriteLine("owner\tname\ttype\tstorage\toffset\taddress");
			foreach (var f in fields.OrderBy(f => f.Owner, StringComparer.Ordinal).ThenBy(f => f.Offset))
				w.WriteLine($"{Tsv(f.Owner)}\t{Tsv(f.Name)}\t{Tsv(f.Type)}\t{f.Storage}\t{(f.Offset < 0 ? "" : f.Offset)}\t{(f.Address == 0 ? "" : $"0x{f.Address:x}")}");
		}
		var resources = Objects.ReadResources(r);
		foreach (var res in resources)
		{
			string target = Path.Combine(dir, "resources", res.Assembly.Split(',')[0], res.Name.Replace('/', '_').Replace('\\', '_'));
			Directory.CreateDirectory(Path.GetDirectoryName(target));
			File.WriteAllBytes(target, r.Img.Span(res.Rva, res.Length).ToArray());
		}
		Console.WriteLine($"{dir}: {r.Names.Count} named code addresses, {r.Types.Tables.Count} types, {frozen.Count(o => o.Text != null)} strings, " +
			$"{frozen.Count(o => o.Text == null)} other frozen objects, {fields.Count} field locations, {resources.Count} resources ({resources.Sum(x => (long)x.Length)} bytes)");
	}
}
