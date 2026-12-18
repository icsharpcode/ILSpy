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

using Internal.Metadata.NativeFormat;
using Internal.NativeFormat;

namespace NativeAotRecovery;

/// <summary>How a MethodTable got its name, strongest evidence first.</summary>
enum NameSource
{
	None,
	/// <summary>The runtime's own MethodTable-to-metadata map (reflection-visible types).</summary>
	TypeMap,
	/// <summary>Built from the names of the generic definition / element type and the arguments.</summary>
	Composed,
	/// <summary>The MethodTable's name hash matches exactly one type name present in the metadata.</summary>
	Hash,
	/// <summary>Several metadata names share the hash; picked by kind (interface / value type / class).</summary>
	HashAmbiguous,
}

sealed class MethodTable
{
	public ulong Rva;
	public uint Flags, BaseSize, Hash;
	public ulong Related;
	public ulong[] VTable, Interfaces;
	public ulong GenericDef;
	public ulong[] GenericArgs = Array.Empty<ulong>();
	public ulong SealedVTable, DispatchMap, Finalizer;
	/// <summary>Offsets, relative to the object reference, of the instance fields holding object references.</summary>
	public List<int> RefOffsets = new();
	public string Name;
	/// <summary>Only set in the ablation run that withholds the TypeMap from the naming.</summary>
	public string ExpectedName;
	public NameSource Source;
	public Handle MetadataHandle;

	public int ElementType => (int)(Flags >> 26) & 0x1f;
	public uint Kind => Flags & 0x00030000;
	public bool IsGenericDef => Kind == 0x00030000;
	public bool IsParameterized => Kind == 0x00020000;
	public bool IsFunctionPointer => Kind == 0x00010000;
	public bool IsGeneric => (Flags & 0x02000000) != 0;
	public bool HasComponentSize => (Flags & 0x80000000) != 0;
	public int ComponentSize => HasComponentSize ? (int)(Flags & 0xffff) : 0;
	public bool IsInterface => ElementType == 0x15;
	public bool IsValueType => ElementType is >= 0x01 and <= 0x12;
	public bool IsArray => ElementType is 0x17 or 0x18;
	public bool HasPointers => (Flags & 0x01000000) != 0;

	public string KindName => ElementType switch {
		0x15 => "interface",
		0x10 => "struct",
		0x12 => "nullable",
		0x14 => "class",
		0x16 => "class",
		0x17 => "mdarray",
		0x18 => "array",
		0x19 => "byref",
		0x1a => "pointer",
		0x1b => "fnptr",
		_ => "primitive/enum",
	};
}

/// <summary>
/// Finds every MethodTable in the image and gives it a name.
/// </summary>
sealed unsafe class TypeRecovery
{
	readonly Image img;
	readonly RtrModule mod;
	readonly Metadata md;
	readonly bool relPtrs;
	public readonly SortedDictionary<ulong, MethodTable> Tables = new();
	public int HashChecked, HashAgreed, Rejected;

	public TypeRecovery(Image img, RtrModule mod, Metadata md)
	{
		(this.img, this.mod, this.md) = (img, mod, md);
		// ILC emits 32-bit relative pointers in its data structures everywhere but on Windows.
		relPtrs = !img.IsPE;
	}

	ulong OptPtr(ulong at) => relPtrs ? (img.I32(at) == 0 ? 0 : img.RelPtr32(at)) : img.U64(at);
	int OptSize => relPtrs ? 4 : 8;

	static bool ValidElementType(int et) => et is >= 0x01 and <= 0x10 or 0x12 or >= 0x14 and <= 0x1b;

	/// <summary>
	/// Every statically emitted MethodTable carries, right behind its interface list, a pointer to
	/// the module's TypeManager slot, whose address the module header gives away. Checking that
	/// one field at every aligned address finds all MethodTables without following any reference
	/// chain, so types nothing else points at are found too.
	/// </summary>
	public void Scan()
	{
		ulong typeManager = mod[RtrSection.TypeManagerIndirection].Start;
		foreach (var s in img.Sections)
		{
			if (s.Exec || s.Size < 0x20)
				continue;
			for (ulong a = (s.Rva + 7) & ~7ul; a + 0x20 <= s.Rva + s.Size; a += 8)
			{
				uint flags = img.U32(a);
				if (flags == 0 || !ValidElementType((int)(flags >> 26) & 0x1f) || (flags & 0x00080000) != 0)
					continue;
				int nv = img.U16(a + 0x10), ni = img.U16(a + 0x12);
				ulong opt = a + 0x18 + 8ul * (ulong)(nv + ni);
				if (!img.Contains(opt, 8) || OptPtr(opt) != typeManager || !PointersPlausible(a, nv, ni))
					continue;
				Tables[a] = Parse(a, flags, nv, ni, opt);
			}
		}
		// A MethodTable only refers to other MethodTables; drop candidates that do not, until stable.
		for (bool changed = true; changed;)
		{
			changed = false;
			foreach (var mt in Tables.Values.ToList())
			{
				if ((mt.Related == 0 || Tables.ContainsKey(mt.Related)) && mt.Interfaces.All(i => i == 0 || Tables.ContainsKey(i)))
					continue;
				Tables.Remove(mt.Rva);
				Rejected++;
				changed = true;
			}
		}
	}

	/// <summary>
	/// The TypeManager check alone is not enough: a random address combined with a random slot
	/// count often lands on the TypeManager field of a real MethodTable further down. Requiring
	/// every vtable and interface entry to sit on a location the loader would relocate (or to be
	/// null) removes those. A vtable entry is not necessarily code: instantiated generic types
	/// keep the pointer to their generic dictionary in a vtable slot.
	/// </summary>
	/// <summary>Diagnostic: why the scan does or does not accept an address as a MethodTable.</summary>
	public string Explain(ulong a)
	{
		uint flags = img.U32(a);
		int nv = img.U16(a + 0x10), ni = img.U16(a + 0x12);
		ulong opt = a + 0x18 + 8ul * (ulong)(nv + ni);
		if (!ValidElementType((int)(flags >> 26) & 0x1f))
			return $"element type {(flags >> 26) & 0x1f:x}";
		if (OptPtr(opt) != mod[RtrSection.TypeManagerIndirection].Start)
			return $"type manager field (flags {flags:x8} nv {nv} ni {ni})";
		if (img.U64(a + 8) != 0 && !img.PointerSlots.Contains(a + 8))
			return "related type not a pointer slot";
		for (int i = 0; i < nv + ni; i++)
		{
			ulong at = a + 0x18 + 8ul * (ulong)i, value = img.U64(at);
			if (value != 0 && !img.PointerSlots.Contains(at))
				return (i < nv ? "vtable" : "interface") + " entry not a pointer slot";
		}
		ulong related = img.U64(a + 8);
		if (related != 0 && !Tables.ContainsKey(related))
			return "related type rejected: " + Explain(related);
		for (int i = 0; i < ni; i++)
		{
			ulong itf = img.U64(a + 0x18 + 8ul * (ulong)(nv + i));
			if (itf != 0 && !Tables.ContainsKey(itf))
				return "interface rejected";
		}
		return "accepted";
	}

	bool PointersPlausible(ulong a, int nv, int ni)
	{
		if (nv > 4096 || ni > 1024)
			return false;
		ulong related = img.U64(a + 8);
		if (related != 0 && !img.PointerSlots.Contains(a + 8))
			return false;
		for (int i = 0; i < nv + ni; i++)
		{
			ulong at = a + 0x18 + 8ul * (ulong)i, value = img.U64(at);
			if (value != 0 && !img.PointerSlots.Contains(at))
				return false;
		}
		return true;
	}

	MethodTable Parse(ulong a, uint flags, int nv, int ni, ulong opt)
	{
		var mt = new MethodTable { Rva = a, Flags = flags, BaseSize = img.U32(a + 4), Related = img.U64(a + 8), Hash = img.U32(a + 0x14) };
		mt.VTable = new ulong[nv];
		for (int i = 0; i < nv; i++)
			mt.VTable[i] = img.U64(a + 0x18 + 8ul * (ulong)i);
		mt.Interfaces = new ulong[ni];
		for (int i = 0; i < ni; i++)
			mt.Interfaces[i] = img.U64(a + 0x18 + 8ul * (ulong)(nv + i));
		opt += (ulong)OptSize * 2; // TypeManagerIndirection, WritableData
		if ((flags & 0x00040000) != 0)
		{
			mt.DispatchMap = OptPtr(opt);
			opt += (ulong)OptSize;
		}
		if ((flags & 0x00100000) != 0)
		{
			mt.Finalizer = OptPtr(opt);
			opt += (ulong)OptSize;
		}
		if ((flags & 0x00400000) != 0)
		{
			mt.SealedVTable = OptPtr(opt);
			opt += (ulong)OptSize;
		}
		if (mt.IsGeneric)
		{
			mt.GenericDef = OptPtr(opt);
			opt += (ulong)OptSize;
			// The arity lives in the definition's base-size field. A single argument is stored
			// inline, several are stored in a shared out-of-line list.
			int arity = img.Contains(mt.GenericDef, 8) ? (ushort)img.U32(mt.GenericDef + 4) : 0;
			if (arity is > 0 and < 64)
			{
				ulong list = arity == 1 ? opt : OptPtr(opt);
				mt.GenericArgs = new ulong[arity];
				for (int i = 0; i < arity; i++)
					mt.GenericArgs[i] = OptPtr(list + (ulong)(i * OptSize));
			}
		}
		if (mt.HasPointers && !mt.HasComponentSize && !mt.IsGenericDef)
		{
			// GCDesc grows downwards from the MethodTable: a series count, then (size - BaseSize, offset) pairs.
			long series = (long)img.U64(a - 8);
			for (long i = 1; i <= series && series < 4096; i++)
			{
				long size = (long)img.U64(a - 8 - 16ul * (ulong)i) + mt.BaseSize;
				long offset = (long)img.U64(a - 16ul * (ulong)i);
				for (long o = 0; o < size && size < 0x10000; o += 8)
					mt.RefOffsets.Add((int)(offset + o));
			}
			mt.RefOffsets.Sort();
		}
		return mt;
	}

	public ulong ExternalReference(RtrSection table, uint index)
	{
		ulong start = mod[table].Start;
		return (relPtrs ? img.RelPtr32(start + index * 4ul) : img.U64(start + index * 8ul)) & ~1ul;
	}

	static int Rotl(int value, int shift) => (int)(((uint)value << shift) | ((uint)value >> (32 - shift)));

	/// <summary>The hash ILC stores in a MethodTable; for a named type it only depends on the name.</summary>
	public static int NameHash(string src)
	{
		int hash1 = 0x6DA3B944, hash2 = 0;
		for (int i = 0; i < src.Length; i += 2)
		{
			hash1 = (hash1 + Rotl(hash1, 5)) ^ src[i];
			if (i + 1 < src.Length)
				hash2 = (hash2 + Rotl(hash2, 5)) ^ src[i + 1];
		}
		hash1 += Rotl(hash1, 8);
		hash2 += Rotl(hash2, 8);
		return hash1 ^ hash2;
	}

	int TypeHash(Handle h)
	{
		var r = md.Reader;
		if (h.HandleType == HandleType.TypeDefinition)
		{
			var td = h.ToTypeDefinitionHandle(r).GetTypeDefinition(r);
			return td.EnclosingType.IsNil ? NameHash(md.TypeName(h)) : NestedHash(TypeHash(td.EnclosingType), md.Str(td.Name));
		}
		var tr = h.ToTypeReferenceHandle(r).GetTypeReference(r);
		return tr.ParentNamespaceOrType.HandleType == HandleType.TypeReference
			? NestedHash(TypeHash(tr.ParentNamespaceOrType), md.Str(tr.TypeName))
			: NameHash(md.TypeName(h));
	}

	static int NestedHash(int enclosing, string name) => (enclosing + Rotl(enclosing, 11)) ^ NameHash(name);

	/// <summary>
	/// Names the MethodTables. <paramref name="knownTypes"/> are all TypeDefinition and
	/// TypeReference handles the metadata mentions anywhere.
	/// </summary>
	public void Name(IEnumerable<Handle> knownTypes, bool useTypeMap = true)
	{
		if (mod.Has(RtrSection.TypeMap))
		{
			var (start, end) = mod[RtrSection.TypeMap];
			var reader = new NativeReader(img.Mem + start, (uint)(end - start));
			var e = new NativeHashtable(new NativeParser(reader, 0)).EnumerateAllEntries();
			for (var p = e.GetNext(); !p.IsNull; p = e.GetNext())
			{
				ulong rva = ExternalReference(RtrSection.CommonFixupsTable, p.GetUnsigned());
				var handle = Handle.FromIntToken((int)p.GetUnsigned());
				if (!Tables.TryGetValue(rva, out var mt))
					continue;
				HashChecked++;
				if ((uint)TypeHash(handle) == mt.Hash)
					HashAgreed++;
				if (useTypeMap)
					(mt.Name, mt.Source, mt.MetadataHandle) = (md.TypeName(handle), NameSource.TypeMap, handle);
				else
					mt.ExpectedName = md.TypeName(handle);
			}
		}

		var byHash = new Dictionary<uint, List<Handle>>();
		var seenNames = new HashSet<string>();
		foreach (var h in knownTypes)
		{
			if (!seenNames.Add(md.ScopeOf(h) + "!" + md.TypeName(h)))
				continue;
			uint hash = (uint)TypeHash(h);
			if (!byHash.TryGetValue(hash, out var list))
				byHash[hash] = list = new List<Handle>();
			list.Add(h);
		}

		foreach (var mt in Tables.Values)
		{
			if (mt.Source != NameSource.None || mt.IsGeneric || mt.IsParameterized || mt.IsFunctionPointer || mt.IsArray)
				continue;
			if (!byHash.TryGetValue(mt.Hash, out var candidates))
			{
				// The placeholder for "any reference type" in shared generic code is not in the metadata.
				if (mt.Hash == (uint)NameHash("System.__Canon") && mt.VTable.Length == 0)
					(mt.Name, mt.Source) = ("System.__Canon", NameSource.Hash);
				continue;
			}
			var matching = candidates.Where(c => KindMatches(mt, c)).ToList();
			if (matching.Count == 0)
				continue;
			mt.MetadataHandle = matching[0];
			mt.Name = md.TypeName(matching[0]);
			mt.Source = matching.Select(md.TypeName).Distinct().Count() == 1 ? NameSource.Hash : NameSource.HashAmbiguous;
		}

		foreach (var mt in Tables.Values)
			Compose(mt, 0);
	}

	bool KindMatches(MethodTable mt, Handle h)
	{
		if (h.HandleType != HandleType.TypeDefinition)
			return true;
		var td = h.ToTypeDefinitionHandle(md.Reader).GetTypeDefinition(md.Reader);
		bool isInterface = (td.Flags & System.Reflection.TypeAttributes.Interface) != 0;
		return isInterface == mt.IsInterface;
	}

	string Compose(MethodTable mt, int depth)
	{
		if (mt.Name != null || depth > 16)
			return mt.Name;
		string NameOf(ulong rva) => Tables.TryGetValue(rva, out var t) ? Compose(t, depth + 1) ?? $"MT_{rva:x}" : $"MT_{rva:x}";
		if (mt.IsGeneric && Tables.TryGetValue(mt.GenericDef, out var def) && Compose(def, depth + 1) is { } defName)
		{
			mt.Name = defName + "<" + string.Join(",", mt.GenericArgs.Select(NameOf)) + ">";
			mt.MetadataHandle = def.MetadataHandle;
		}
		else if (mt.IsParameterized || mt.IsArray)
		{
			string suffix = mt.ElementType switch {
				0x18 => "[]",
				0x17 => "[" + new string(',', Math.Max(0, (int)(mt.BaseSize - 0x18) / 8 - 1)) + "]",
				0x19 => "&",
				0x1a => "*",
				_ => "?",
			};
			if (mt.Related != 0 && Tables.TryGetValue(mt.Related, out var element) && Compose(element, depth + 1) is { } elementName)
				mt.Name = elementName + suffix;
		}
		if (mt.Name != null)
			mt.Source = NameSource.Composed;
		return mt.Name;
	}
}
