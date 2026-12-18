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

/// <summary>Where the name of a code address comes from, strongest evidence first.</summary>
enum CodeSource
{
	/// <summary>Stack trace map: the runtime's own address-to-method table.</summary>
	StackTrace,
	/// <summary>Reflection invoke map: entry point of a reflection-invokable method.</summary>
	InvokeMap,
	/// <summary>Table of exact generic method instantiations.</summary>
	ExactInstantiation,
	/// <summary>Unboxing stub whose unwind data names the method it forwards to.</summary>
	UnboxingStub,
	/// <summary>Virtual slot of a named MethodTable whose method name is known from another override of the same slot.</summary>
	VTableOverride,
	/// <summary>Virtual slot of a named MethodTable; the type is certain, the method is only a slot number.</summary>
	VTableSlot,
	/// <summary>Static constructor or finalizer referenced from type data.</summary>
	TypeData,
}

sealed class CodeName
{
	public ulong Rva;
	public string Type, Member, Scope;
	public CodeSource Source;
	public bool Hidden;
	/// <summary>Instantiations of the owning generic type known to use this body, from vtables.</summary>
	public List<string> Instantiations;
	public string Name => Type + "." + Member;
}

/// <summary>Everything recovered from one image.</summary>
sealed unsafe class Recovery
{
	public Image Img;
	public RtrModule Mod;
	public Metadata Md;
	public List<MethodBody> Bodies = new();
	public TypeRecovery Types;
	public List<Function> Functions;
	public SortedDictionary<ulong, CodeName> Names = new();
	public List<Handle> TypeDefinitions = new();
	public (ulong Start, ulong End) ManagedCode, UnboxStubs;
	public int InvokeMapEntries, ExactInstantiationEntries;

	public static Recovery Load(string path, bool useTypeMap = true)
	{
		var r = new Recovery { Img = Image.Load(path) };
		r.Mod = RtrModule.Find(r.Img) ?? throw new InvalidDataException("no NativeAOT module header (RTR) found in " + path);
		r.Md = new Metadata(r.Img, r.Mod[RtrSection.EmbeddedMetadata].Start, r.Mod[RtrSection.EmbeddedMetadata].End);
		if (r.Mod.Has(RtrSection.StackTraceMethodRvaToTokenMapping))
		{
			var st = r.Mod[RtrSection.StackTraceMethodRvaToTokenMapping];
			r.Bodies = r.Md.ReadStackTraceMap(r.Img, st.Start, st.End);
		}
		r.Functions = Unwind.Read(r.Img);
		r.FindCodeRanges();
		foreach (var f in r.Functions)
			if (f.Start >= r.ManagedCode.Start && f.Start < r.UnboxStubs.End)
				Unwind.ReadManagedInfo(r.Img, f);

		foreach (var b in r.Bodies)
		{
			if (b.OwningType.IsNil)
				continue; // hidden frame without metadata
			r.Names[b.Rva] = new CodeName {
				Rva = b.Rva, Source = CodeSource.StackTrace, Hidden = b.Hidden, Scope = r.Md.ScopeOf(b.OwningType),
				Type = r.Md.TypeName(b.OwningType),
				Member = $"{b.Name}{r.Md.GenericArgs(b.GenericArgs)}({r.Md.Parameters(b.Signature)})",
			};
			r.Md.ReturnType(b.Signature);
		}

		foreach (var s in r.Md.Reader.ScopeDefinitions)
			r.AddNamespace(s.GetScopeDefinition(r.Md.Reader).RootNamespaceDefinition);
		r.Types = new TypeRecovery(r.Img, r.Mod, r.Md);
		r.Types.Scan();
		r.Types.Name(r.TypeDefinitions.Concat(r.Md.TouchedTypes()), useTypeMap);
		r.ReadInvokeMap();
		r.ReadExactInstantiations();
		r.NameFromTypeData();
		return r;
	}

	void AddNamespace(NamespaceDefinitionHandle h)
	{
		var ns = h.GetNamespaceDefinition(Md.Reader);
		foreach (var t in ns.TypeDefinitions)
			AddType(t);
		foreach (var n in ns.NamespaceDefinitions)
			AddNamespace(n);
	}

	void AddType(TypeDefinitionHandle t)
	{
		TypeDefinitions.Add(t);
		foreach (var n in t.GetTypeDefinition(Md.Reader).NestedTypes)
			AddType(n);
	}

	void FindCodeRanges()
	{
		if (Img.SectionByName("__managedcode") is { } mc)
		{
			ManagedCode = (mc.Rva, mc.Rva + mc.Size);
			if (Img.SectionByName("__unbox") is { } ub)
				UnboxStubs = (ub.Rva, ub.Rva + ub.Size);
			return;
		}
		// shortcut: without the ELF section names (PE merges them into .text) the managed range is
		// taken from the lowest and highest method the stack trace map names; unboxing stubs are
		// placed right behind managed code.
		if (Bodies.Count == 0)
			return;
		ulong lo = Bodies[0].Rva, hi = Bodies[^1].Rva;
		var last = Functions.LastOrDefault(f => f.Start <= hi);
		ManagedCode = (lo, last?.End ?? hi);
		UnboxStubs = (ManagedCode.End, Img.SectionOf(lo) is { } text ? text.Rva + text.Size : ManagedCode.End);
	}

	public Function FunctionAt(ulong rva)
	{
		int lo = 0, hi = Functions.Count - 1;
		while (lo <= hi)
		{
			int mid = (lo + hi) / 2;
			if (Functions[mid].Start <= rva)
				lo = mid + 1;
			else
				hi = mid - 1;
		}
		return hi >= 0 && rva < Functions[hi].End ? Functions[hi] : null;
	}

	/// <summary>Follows unboxing stubs and jump thunks to the method body they forward to.</summary>
	public ulong ResolveStub(ulong rva)
	{
		for (int i = 0; i < 4; i++)
		{
			if (Names.ContainsKey(rva))
				return rva;
			if (FunctionAt(rva) is { StubTarget: not 0 } f && f.Start == rva)
				rva = f.StubTarget;
			else if (Img.Contains(rva, 16) && Img.IsCode(rva) && JumpTarget(rva) is var target and not 0)
				rva = target;
			else
				break;
		}
		return rva;
	}

	/// <summary>Target of "jmp rel32", optionally preceded by the "add rcx/rdi, 8" of an unboxing stub.</summary>
	ulong JumpTarget(ulong rva)
	{
		// 48 83 C7 08 = add rdi, 8 (SysV); 48 83 C1 08 = add rcx, 8 (Windows)
		if (Img.U8(rva) == 0x48 && Img.U8(rva + 1) == 0x83 && Img.U8(rva + 2) is 0xC7 or 0xC1 && Img.U8(rva + 3) == 8)
			rva += 4;
		return Img.U8(rva) == 0xE9 ? (ulong)((long)rva + 5 + Img.I32(rva + 1)) : 0;
	}

	void AddName(ulong entry, CodeName name)
	{
		ulong body = ResolveStub(entry);
		name.Rva = body;
		Names.TryAdd(body, name);
		if (entry != body && !Names.ContainsKey(entry))
			Names[entry] = new CodeName { Rva = entry, Type = name.Type, Member = name.Member + " [unboxing stub]", Scope = name.Scope, Source = CodeSource.UnboxingStub };
	}

	string TypeNameAt(ulong mt) => Types.Tables.TryGetValue(mt, out var t) && t.Name != null ? t.Name : $"MT_{mt:x}";

	string ScopeOfTable(ulong mt) => Types.Tables.TryGetValue(mt, out var t) && !t.MetadataHandle.IsNil ? Md.ScopeOf(t.MetadataHandle) : "";

	void ReadInvokeMap()
	{
		if (!Mod.Has(RtrSection.InvokeMap))
			return;
		var (start, end) = Mod[RtrSection.InvokeMap];
		var e = new NativeHashtable(new NativeParser(new NativeReader(Img.Mem + start, (uint)(end - start)), 0)).EnumerateAllEntries();
		for (var p = e.GetNext(); !p.IsNull; p = e.GetNext())
		{
			uint flags = p.GetUnsigned();
			var method = new Handle(HandleType.Method, (int)p.GetUnsigned()).ToMethodHandle(Md.Reader);
			ulong owner = Types.ExternalReference(RtrSection.CommonFixupsTable, p.GetUnsigned());
			ulong entry = (flags & 0x20) != 0 ? Types.ExternalReference(RtrSection.CommonFixupsTable, p.GetUnsigned()) : 0;
			if ((flags & 0x80) == 0)
				p.GetUnsigned(); // invoke stub
			string genericArgs = null;
			if ((flags & 0x02) != 0)
			{
				var args = new List<string>();
				for (uint n = p.GetSequenceCount(); n > 0; n--)
					args.Add(TypeNameAt(Types.ExternalReference(RtrSection.CommonFixupsTable, p.GetUnsigned())));
				genericArgs = "<" + string.Join(",", args) + ">";
			}
			InvokeMapEntries++;
			if (entry == 0)
				continue;
			AddName(entry, new CodeName { Type = TypeNameAt(owner), Member = Md.MethodSignature(method, genericArgs), Scope = ScopeOfTable(owner), Source = CodeSource.InvokeMap });
		}
	}

	void ReadExactInstantiations()
	{
		if (!Mod.Has(RtrSection.ExactMethodInstantiationsHashtable))
			return;
		var (start, end) = Mod[RtrSection.ExactMethodInstantiationsHashtable];
		var e = new NativeHashtable(new NativeParser(new NativeReader(Img.Mem + start, (uint)(end - start)), 0)).EnumerateAllEntries();
		for (var p = e.GetNext(); !p.IsNull; p = e.GetNext())
		{
			ulong owner = Types.ExternalReference(RtrSection.NativeReferences, p.GetUnsigned());
			var token = Handle.FromIntToken((int)p.GetUnsigned());
			var args = new List<string>();
			for (uint n = p.GetSequenceCount(); n > 0; n--)
				args.Add(TypeNameAt(Types.ExternalReference(RtrSection.NativeReferences, p.GetUnsigned())));
			ulong entry = Types.ExternalReference(RtrSection.NativeReferences, p.GetUnsigned());
			ExactInstantiationEntries++;
			if (token.HandleType != HandleType.Method)
				continue;
			AddName(entry, new CodeName {
				Type = TypeNameAt(owner), Scope = ScopeOfTable(owner), Source = CodeSource.ExactInstantiation,
				Member = Md.MethodSignature(token.ToMethodHandle(Md.Reader), "<" + string.Join(",", args) + ">"),
			});
		}
	}

	/// <summary>
	/// Uses the MethodTables as a second witness for code: finalizers, and virtual slots. A slot
	/// whose body is already named tells which instantiations of a generic type share that body;
	/// a slot whose body has no name at all still gets the type and the slot number.
	/// </summary>
	void NameFromTypeData()
	{
		// The type that introduced a virtual slot is the most distant ancestor that has it; all
		// overrides along the hierarchy implement the same method, so one named override names
		// the slot for every type below that ancestor.
		(ulong, int) SlotKey(MethodTable mt, int slot)
		{
			for (int guard = 0; guard < 64; guard++)
			{
				if (mt.IsParameterized || mt.IsArray || !Types.Tables.TryGetValue(mt.Related, out var parent) || parent.VTable.Length <= slot)
					break;
				mt = parent;
			}
			return (mt.GenericDef != 0 ? mt.GenericDef : mt.Rva, slot);
		}
		bool Inherited(MethodTable mt, int slot) => !mt.IsParameterized && !mt.IsArray
			&& Types.Tables.TryGetValue(mt.Related, out var parent) && parent.VTable.Length > slot && parent.VTable[slot] == mt.VTable[slot];

		var slotNames = new Dictionary<(ulong, int), string>();
		var pending = new List<(MethodTable Type, int Slot, ulong Body)>();
		foreach (var mt in Types.Tables.Values)
		{
			if (mt.Name == null)
				continue;
			if (mt.Finalizer != 0)
				AddName(mt.Finalizer, new CodeName { Type = mt.Name, Member = "Finalize()", Scope = ScopeOfTable(mt.Rva), Source = CodeSource.TypeData });
			for (int i = 0; i < mt.VTable.Length; i++)
			{
				ulong slot = mt.VTable[i];
				if (slot == 0 || Inherited(mt, i))
					continue;
				ulong body = ResolveStub(slot);
				if (Names.TryGetValue(body, out var known))
				{
					if (known.Source is CodeSource.StackTrace or CodeSource.InvokeMap)
						slotNames.TryAdd(SlotKey(mt, i), known.Member);
					if (mt.IsGeneric && known.Source == CodeSource.StackTrace && mt.Name.StartsWith(known.Type + "<", StringComparison.Ordinal))
						(known.Instantiations ??= new List<string>()).Add(mt.Name);
				}
				else if (body >= ManagedCode.Start && body < ManagedCode.End)
					pending.Add((mt, i, body));
			}
		}
		foreach (var (mt, slot, body) in pending)
		{
			if (Names.ContainsKey(body))
				continue;
			bool hasName = slotNames.TryGetValue(SlotKey(mt, slot), out string member);
			Names[body] = new CodeName {
				Rva = body, Type = mt.Name, Scope = ScopeOfTable(mt.Rva),
				Member = hasName ? member : $"<virtual slot {slot}>",
				Source = hasName ? CodeSource.VTableOverride : CodeSource.VTableSlot,
			};
		}
		// Stubs nothing pointed at so far: their unwind data names the method they forward to.
		foreach (var f in Functions)
			if (f.StubTarget != 0 && !Names.ContainsKey(f.Start) && Names.TryGetValue(f.StubTarget, out var target))
				Names[f.Start] = new CodeName { Rva = f.Start, Type = target.Type, Member = target.Member + " [unboxing stub]", Scope = target.Scope, Source = CodeSource.UnboxingStub };
	}

	/// <summary>The named method a code address belongs to, following funclets to their method.</summary>
	public CodeName NameOf(ulong rva, out Function function)
	{
		function = FunctionAt(rva);
		if (function == null)
			return null;
		ulong start = function.Parent != 0 ? function.Parent : function.Start;
		return Names.TryGetValue(start, out var name) ? name : null;
	}
}
