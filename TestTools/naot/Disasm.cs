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

using Iced.Intel;

namespace NativeAotRecovery;

/// <summary>An interface call site's cell: which interface method the call dispatches to.</summary>
record DispatchCell(ulong Rva, ulong Interface, int Slot);

/// <summary>Turns an address found in code into what it stands for in .NET terms.</summary>
sealed unsafe class Annotator
{
	readonly Recovery r;
	readonly Dictionary<ulong, FrozenObject> frozen;
	readonly SortedList<ulong, StaticsBase> statics = new();
	public readonly Dictionary<ulong, DispatchCell> Cells = new();
	/// <summary>Interface method names, borrowed from the methods implementing the slot.</summary>
	public readonly Dictionary<(ulong Interface, int Slot), string> InterfaceSlots = new();
	public ulong DispatchStub;

	public Annotator(Recovery r)
	{
		this.r = r;
		frozen = Objects.ReadFrozen(r).ToDictionary(o => o.Rva);
		foreach (var x in Objects.ReadStatics(r))
			statics[x.Address] = x;
		ReadDispatchMaps();
		FindDispatchCells();
	}

	ulong InterfaceKey(ulong mt) => r.Types.Tables.TryGetValue(mt, out var t) && t.GenericDef != 0 ? t.GenericDef : mt;

	void ReadDispatchMaps()
	{
		var img = r.Img;
		foreach (var mt in r.Types.Tables.Values)
		{
			if (mt.DispatchMap == 0 || !img.Contains(mt.DispatchMap, 8))
				continue;
			// Header: counts of instance entries (class, default interface methods), then of static virtual ones.
			int count = img.U16(mt.DispatchMap) + img.U16(mt.DispatchMap + 2);
			for (int i = 0; i < count; i++)
			{
				ulong e = mt.DispatchMap + 8 + (ulong)i * 6;
				int iface = img.U16(e), slot = img.U16(e + 2), impl = img.U16(e + 4);
				if (iface >= mt.Interfaces.Length || mt.Interfaces[iface] == 0)
					continue;
				ulong target = impl < mt.VTable.Length ? mt.VTable[impl]
					: mt.SealedVTable != 0 ? img.RelPtr32(mt.SealedVTable + (ulong)(impl - mt.VTable.Length) * 4) : 0;
				if (target != 0 && r.Names.TryGetValue(r.ResolveStub(target), out var name) && name.Source is CodeSource.StackTrace or CodeSource.InvokeMap
					&& !name.Member.StartsWith('.')) // a constructor here is a folded body's other name
					InterfaceSlots.TryAdd((InterfaceKey(mt.Interfaces[iface]), slot), name.Member);
			}
		}
	}

	/// <summary>
	/// Dispatch cells have no table of their own: a cell is a pointer to the one resolver stub,
	/// followed by a tagged relative pointer to the interface. Runs of cells for the same slot
	/// end in a cell with a null stub whose second word holds the slot number.
	/// </summary>
	void FindDispatchCells()
	{
		var img = r.Img;
		ulong InterfaceOf(ulong cell)
		{
			int rel = img.I32(cell + 8);
			if ((rel & 3) != 3 || img.U32(cell + 12) != 0)
				return 0;
			return (ulong)((long)cell + 8 + (rel & ~3));
		}
		var candidates = new List<(ulong Cell, ulong Stub, ulong Interface)>();
		foreach (ulong slot in img.PointerSlots)
		{
			if (!img.Contains(slot, 16) || InterfaceOf(slot) is not (var iface and not 0))
				continue;
			if (r.Types.Tables.TryGetValue(iface, out var mt) && mt.IsInterface)
				candidates.Add((slot, img.U64(slot), iface));
		}
		if (candidates.Count == 0)
			return;
		DispatchStub = candidates.GroupBy(c => c.Stub).MaxBy(g => g.Count()).Key;
		foreach (var c in candidates.Where(c => c.Stub == DispatchStub))
		{
			ulong end = c.Cell;
			while (img.Contains(end, 16) && img.U64(end) != 0 && end - c.Cell < 16 * 64)
				end += 16;
			if (img.Contains(end, 16) && img.U64(end) == 0)
				Cells[c.Cell] = new DispatchCell(c.Cell, c.Interface, (int)(img.U64(end + 8) & 0xffff));
		}
	}

	/// <summary>Index of the last statics block at or below an address, or -1.</summary>
	int LowerBound(ulong a)
	{
		int lo = 0, hi = statics.Count - 1;
		while (lo <= hi)
		{
			int mid = (lo + hi) / 2;
			if (statics.Keys[mid] <= a)
				lo = mid + 1;
			else
				hi = mid - 1;
		}
		return hi;
	}

	string TypeName(ulong mt) => r.Types.Tables.TryGetValue(mt, out var t) && t.Name != null ? t.Name : $"MT_{mt:x}";

	static string Quote(string s) => "\"" + (s.Length > 80 ? s[..80] + "..." : s).Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\"", "\\\"") + "\"";

	/// <summary>Describes an address, or returns null when nothing is known about it.</summary>
	public string Describe(ulong a, ulong within = 0)
	{
		var img = r.Img;
		if (!img.Contains(a))
			return null;
		if (r.Types.Tables.ContainsKey(a))
			return "typeof " + TypeName(a);
		if (frozen.TryGetValue(a, out var obj))
			return obj.Text != null ? Quote(obj.Text) : "frozen " + obj.Type.Name + (obj.Length >= 0 ? $" (length {obj.Length})" : "");
		if (Cells.TryGetValue(a, out var cell))
			return $"interface {TypeName(cell.Interface)} slot {cell.Slot}" + (InterfaceSlots.TryGetValue((InterfaceKey(cell.Interface), cell.Slot), out string member) ? $" = {member}" : "");
		if (img.ImportSlots.TryGetValue(a, out string import))
			return "import " + import;
		if (img.IsCode(a))
		{
			ulong body = r.ResolveStub(a);
			var f = r.FunctionAt(body);
			if (f != null && within != 0 && (f.Parent != 0 ? f.Parent : f.Start) == within)
				return null; // a jump inside the method
			var name = r.NameOf(body, out f);
			ulong start = f == null ? body : f.Start;
			string text = name != null ? name.Name + (f.Parent != 0 ? " [funclet]" : "")
				: r.IsManaged(body) ? $"sub_{start:x}" : $"native_{start:x}";
			return body == start ? text : $"{text}+0x{body - start:x}";
		}
		if (statics.TryGetValue(a, out var block))
			return $"{block.Kind} statics of {TypeName(block.OwnerTable)}";
		if (a >= r.Mod[RtrSection.GCStaticRegion].Start && a < r.Mod[RtrSection.GCStaticRegion].End)
			return "GC statics base";
		// A field inside a block of non-GC statics; where a block ends is not recorded.
		int below = LowerBound(a);
		if (below >= 0 && statics.Values[below] is { Kind: "non-GC" } near && a - near.Address < 0x100 && img.SectionOf(a) == img.SectionOf(near.Address))
			return $"static field at +0x{a - near.Address:x} of {TypeName(near.OwnerTable)}?";
		if (img.PointerSlots.Contains(a) && Describe(img.U64(a)) is { } pointee)
			return "-> " + pointee;
		return img.SectionOf(a) is { Write: true } s ? $"static data ({s.Name})" : null;
	}

	public void Disassemble(Function method, TextWriter w)
	{
		var img = r.Img;
		var formatter = new NasmFormatter();
		formatter.Options.FirstOperandCharIndex = 8;
		formatter.Options.SpaceAfterOperandSeparator = true;
		var text = new StringOutput();
		var name = r.Names.GetValueOrDefault(method.Start);
		w.WriteLine($"; {(name != null ? $"{name.Name}   [{name.Source}, {name.Scope}]" : $"sub_{method.Start:x}")}");
		foreach (var part in r.Functions.Where(f => f.Start == method.Start || f.Parent == method.Start))
		{
			if (part.Parent != 0)
				w.WriteLine($"; funclet at 0x{part.Start:x}");
			foreach (var c in part.Clauses ?? new())
				w.WriteLine($";   try 0x{method.Start + c.TryStart:x}..0x{method.Start + c.TryStart + c.TryLength:x} -> handler 0x{method.Start + c.Handler:x}" +
					(c.Kind == 0 && c.CatchType != 0 ? $" catch {TypeName(c.CatchType)}" : $" kind {c.Kind}"));
			var decoder = Decoder.Create(64, new ByteArrayCodeReader(img.Span(part.Start, (int)part.Size).ToArray()), part.Start);
			while (decoder.IP < part.End)
			{
				decoder.Decode(out var instr);
				text.Reset();
				formatter.Format(instr, text);
				string line = text.ToString(), note = null;
				if (instr.IsIPRelativeMemoryOperand)
					note = Describe(instr.IPRelativeMemoryAddress, method.Start);
				else if (instr.Op0Kind is OpKind.NearBranch64 or OpKind.NearBranch32)
					note = Describe(instr.NearBranchTarget, method.Start);
				else if (instr.FlowControl == FlowControl.IndirectCall && instr.Op0Kind == OpKind.Memory && instr.MemoryIndex == Register.None
					&& instr.MemoryDisplacement64 is >= 0x18 and < 0x8000 && instr.MemoryDisplacement64 % 8 == 0)
					note = $"virtual slot {(instr.MemoryDisplacement64 - 0x18) / 8} if {instr.MemoryBase.ToString().ToLowerInvariant()} holds a MethodTable";
				w.WriteLine($"  {instr.IP:x8}  {line}{(note == null ? "" : new string(' ', Math.Max(1, 44 - line.Length)) + "; " + note)}");
			}
		}
		w.WriteLine();
	}
}

static partial class Commands
{
	public static void Disasm(Recovery r, string filter, int max)
	{
		var a = new Annotator(r);
		Console.WriteLine($"; {a.Cells.Count} interface dispatch cells, {a.InterfaceSlots.Count} interface slots with a known name, resolver stub at 0x{a.DispatchStub:x}");
		foreach (var f in r.Functions.Where(f => f.Parent == 0 && r.IsManaged(f.Start)
			&& (r.Names.TryGetValue(f.Start, out var n) ? n.Name.Contains(filter, StringComparison.Ordinal) : $"sub_{f.Start:x}" == filter)).Take(max))
			a.Disassemble(f, Console.Out);
	}
}
