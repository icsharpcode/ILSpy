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

/// <summary>
/// Names the native part of an image (runtime, GC, statically linked native libraries) from a
/// donor: any unstripped NativeAOT binary built with the same runtime version. That code comes out
/// of the same prebuilt static libraries, so functions are identical up to the addresses they refer to.
/// </summary>
static class Donor
{
	const int PrefixLength = 16;

	/// <summary>
	/// The bytes of whole instructions from <paramref name="start"/> that cover at least
	/// <paramref name="length"/> bytes, with everything position-dependent blanked: rip-relative
	/// displacements and branches that leave the range. Null if the bytes do not decode.
	/// </summary>
	static byte[] Masked(Image img, ulong start, int length, bool exact, List<ulong> targets = null)
	{
		if (!img.Contains(start, (ulong)length + 15))
			return null;
		byte[] bytes = img.Span(start, length + 15).ToArray();
		var decoder = Decoder.Create(64, new ByteArrayCodeReader(bytes), start);
		ulong end = start + (ulong)length;
		while (decoder.IP < end)
		{
			decoder.Decode(out var instr);
			if (instr.IsInvalid)
				return null;
			var offsets = decoder.GetConstantOffsets(instr);
			int at = (int)(instr.IP - start);
			if (instr.IsIPRelativeMemoryOperand && offsets.HasDisplacement)
				Blank(bytes, at + offsets.DisplacementOffset, offsets.DisplacementSize, img.ImportSlots.GetValueOrDefault(instr.IPRelativeMemoryAddress));
			else if (instr.Op0Kind is OpKind.NearBranch64 && offsets.HasImmediate && (instr.NearBranchTarget < start || instr.NearBranchTarget >= end))
			{
				Blank(bytes, at + offsets.ImmediateOffset, offsets.ImmediateSize, ImportBehind(img, instr.NearBranchTarget));
				targets?.Add(instr.NearBranchTarget);
			}
		}
		if (exact && decoder.IP != end)
			return null;
		return bytes[..(int)(decoder.IP - start)];
	}

	/// <summary>
	/// Replaces an address by zeros, or by a hash of the imported symbol it stands for: wrappers
	/// around library calls differ in nothing but the function they call.
	/// </summary>
	static void Blank(byte[] bytes, int offset, int size, string import)
	{
		uint hash = 0;
		foreach (char c in import ?? "")
			hash = (hash ^ c) * 16777619;
		for (int i = 0; i < size; i++)
			bytes[offset + i] = (byte)(hash >> (8 * (i & 3)));
	}

	/// <summary>The import a PLT stub ("jmp [rip+slot]", optionally after endbr64) forwards to.</summary>
	static string ImportBehind(Image img, ulong stub)
	{
		if (!img.Contains(stub, 16))
			return null;
		if (img.U32(stub) == 0xFA1E0FF3)
			stub += 4;
		if (img.U8(stub) == 0xF2)
			stub++;
		return img.U16(stub) == 0x25FF ? img.ImportSlots.GetValueOrDefault((ulong)((long)stub + 6 + img.I32(stub + 2))) : null;
	}

	public static int Apply(Recovery r, Image donor)
	{
		static bool Native(Image img, ulong rva) => img.SectionOf(rva) is { Exec: true, Name: not ("__managedcode" or "__unbox") };
		var img = r.Img;
		bool NativeTarget(ulong rva) => img.IsCode(rva) && !r.IsManaged(rva);

		// Donor functions by the blanked bytes of their first instructions.
		// ILC puts some generated helpers (generic lookups) next to the runtime; their names belong to the donor's own types.
		var starts = donor.Symbols.Where(x => Native(donor, x.Key) && !x.Value.Contains('<') && !x.Value.StartsWith("__GenericLookup", StringComparison.Ordinal)).Select(x => x.Key).Order().ToList();
		var byPrefix = new Dictionary<string, List<(ulong Rva, byte[] Bytes)>>();
		for (int i = 0; i < starts.Count; i++)
		{
			// Assembly helpers often carry no size; they end where the next symbol starts.
			ulong size = donor.SymbolSizes.GetValueOrDefault(starts[i], i + 1 < starts.Count ? starts[i + 1] - starts[i] : 0);
			if (size is < PrefixLength or > 1 << 20 || Masked(donor, starts[i], (int)size, exact: true) is not { } bytes)
				continue;
			string key = Convert.ToHexString(Masked(donor, starts[i], PrefixLength, exact: false));
			if (!byPrefix.TryGetValue(key, out var list))
				byPrefix[key] = list = new();
			list.Add((starts[i], bytes));
		}

		// Function starts in the stripped image are not marked. Seeds are whatever managed code calls
		// and whatever data points at; every matched function contributes the functions it calls.
		var work = new Stack<ulong>();
		foreach (var f in r.Functions.Where(f => r.IsManaged(f.Start)))
		{
			var targets = new List<ulong>();
			Masked(img, f.Start, (int)f.Size, exact: false, targets);
			foreach (ulong t in targets.Where(NativeTarget))
				work.Push(t);
		}
		foreach (ulong slot in img.PointerSlots)
			if (img.Contains(slot, 8) && NativeTarget(img.U64(slot)))
				work.Push(img.U64(slot));

		var visited = new HashSet<ulong>();
		int named = 0;
		while (work.TryPop(out ulong start))
		{
			if (!visited.Add(start) || r.Names.ContainsKey(start) || Masked(img, start, PrefixLength, exact: false) is not { } prefix
				|| !byPrefix.TryGetValue(Convert.ToHexString(prefix), out var candidates))
				continue;
			var matches = new List<(ulong Rva, List<ulong> Targets)>();
			foreach (var (rva, bytes) in candidates)
			{
				var targets = new List<ulong>();
				if (Masked(img, start, bytes.Length, exact: true, targets) is { } mine && mine.AsSpan().SequenceEqual(bytes))
					matches.Add((rva, targets));
			}
			// Several donor functions with identical code: the name would be a coin toss.
			if (matches.Count != 1)
				continue;
			r.Names[start] = new CodeName { Rva = start, Type = "", Member = donor.Symbols[matches[0].Rva], Scope = "", Source = CodeSource.Donor };
			named++;
			foreach (ulong t in matches[0].Targets.Where(NativeTarget))
				work.Push(t);
		}
		return named;
	}
}
