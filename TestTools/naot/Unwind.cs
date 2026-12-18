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

namespace NativeAotRecovery;

/// <summary>A catch/finally/filter clause of a managed method; offsets are relative to the method start.</summary>
record EhClause(int Kind, uint TryStart, uint TryLength, uint Handler, ulong CatchType);

/// <summary>
/// One unwindable code range. For managed code, <see cref="Parent"/> is the start of the method a
/// funclet (catch/finally/filter body) belongs to, and <see cref="StubTarget"/> the method an
/// unboxing stub forwards to.
/// </summary>
sealed class Function
{
	public ulong Start;
	public uint Size;
	public ulong Lsda;
	public ulong Parent;
	public ulong StubTarget;
	public bool ReversePInvoke;
	public List<EhClause> Clauses;
	public ulong End => Start + Size;
}

/// <summary>
/// Function boundaries from the unwind tables. They survive stripping because exception handling
/// and the GC need them at run time.
/// </summary>
static class Unwind
{
	public static List<Function> Read(Image img)
	{
		var result = img.IsPE ? ReadPdata(img) : ReadEhFrame(img);
		result.Sort((a, b) => a.Start.CompareTo(b.Start));
		return result;
	}

	static ulong ReadEncoded(Image img, ref ulong p, int enc, ulong dataRel)
	{
		if (enc == 0xff)
			return 0;
		ulong at = p;
		long v;
		switch (enc & 0x0f)
		{
			case 0x00: v = (long)img.U64(p); p += 8; break;
			case 0x01: v = (long)Uleb(img, ref p); break;
			case 0x02: v = img.U16(p); p += 2; break;
			case 0x03: v = img.U32(p); p += 4; break;
			case 0x04: v = (long)img.U64(p); p += 8; break;
			case 0x0a: v = (short)img.U16(p); p += 2; break;
			case 0x0b: v = img.I32(p); p += 4; break;
			case 0x0c: v = (long)img.U64(p); p += 8; break;
			default: throw new NotSupportedException($"DWARF pointer encoding 0x{enc:x}");
		}
		switch (enc & 0x70)
		{
			case 0x00: break;
			case 0x10: v += (long)at; break;
			case 0x30: v += (long)dataRel; break;
			default: throw new NotSupportedException($"DWARF pointer encoding 0x{enc:x}");
		}
		return (ulong)v;
	}

	static ulong Uleb(Image img, ref ulong p)
	{
		ulong v = 0;
		for (int shift = 0; ; shift += 7)
		{
			byte b = img.U8(p++);
			v |= (ulong)(b & 0x7f) << shift;
			if ((b & 0x80) == 0)
				return v;
		}
	}

	static List<Function> ReadEhFrame(Image img)
	{
		var result = new List<Function>();
		var hdr = img.SectionByName(".eh_frame_hdr");
		if (hdr == null)
			return result;
		ulong p = hdr.Rva + 4;
		int tableEnc = img.U8(hdr.Rva + 3);
		ReadEncoded(img, ref p, img.U8(hdr.Rva + 1), hdr.Rva);
		ulong count = ReadEncoded(img, ref p, img.U8(hdr.Rva + 2), hdr.Rva);
		var cies = new Dictionary<ulong, (int FdeEnc, int LsdaEnc, bool HasAug)>();
		for (ulong i = 0; i < count; i++)
		{
			ReadEncoded(img, ref p, tableEnc, hdr.Rva);
			ulong fde = ReadEncoded(img, ref p, tableEnc, hdr.Rva);
			ulong ciePtr = fde + 4 - img.U32(fde + 4);
			if (!cies.TryGetValue(ciePtr, out var cie))
				cies[ciePtr] = cie = ReadCie(img, ciePtr);
			ulong q = fde + 8;
			ulong start = ReadEncoded(img, ref q, cie.FdeEnc, hdr.Rva);
			ulong range = ReadEncoded(img, ref q, cie.FdeEnc & 0x0f, hdr.Rva);
			ulong lsda = 0;
			if (cie.HasAug && Uleb(img, ref q) > 0)
				lsda = ReadEncoded(img, ref q, cie.LsdaEnc, hdr.Rva);
			result.Add(new Function { Start = start, Size = (uint)range, Lsda = lsda });
		}
		return result;
	}

	static (int, int, bool) ReadCie(Image img, ulong cie)
	{
		int version = img.U8(cie + 8);
		ulong p = cie + 9;
		var aug = new List<char>();
		for (byte b; (b = img.U8(p++)) != 0;)
			aug.Add((char)b);
		Uleb(img, ref p); // code alignment
		Uleb(img, ref p); // data alignment (sign does not matter for skipping)
		if (version == 1)
			p++;
		else
			Uleb(img, ref p);
		int fdeEnc = 0, lsdaEnc = 0xff;
		bool hasAug = aug.Count > 0 && aug[0] == 'z';
		if (hasAug)
		{
			Uleb(img, ref p);
			foreach (char c in aug.Skip(1))
			{
				if (c == 'R')
					fdeEnc = img.U8(p++);
				else if (c == 'L')
					lsdaEnc = img.U8(p++);
				else if (c == 'P')
				{
					int enc = img.U8(p++);
					ReadEncoded(img, ref p, enc & 0x7f, 0);
				}
			}
		}
		return (fdeEnc, lsdaEnc, hasAug);
	}

	static List<Function> ReadPdata(Image img)
	{
		var result = new List<Function>();
		var pdata = img.SectionByName(".pdata");
		if (pdata == null)
			return result;
		for (ulong p = pdata.Rva; p + 12 <= pdata.Rva + pdata.Size; p += 12)
		{
			uint begin = img.U32(p), end = img.U32(p + 4), unwind = img.U32(p + 8);
			if (begin == 0 && end == 0)
				continue;
			// UNWIND_INFO: version/flags, prolog size, code count, frame register, the codes, and
			// a handler RVA (aligned to 4) if a handler flag is set. ILC appends its own block behind that.
			int flags = img.U8(unwind) >> 3, codes = img.U8(unwind + 2);
			if ((flags & 4) != 0) // chained
				continue;
			ulong lsda = unwind + 4 + 2ul * (ulong)codes;
			if ((flags & 3) != 0)
				lsda = ((lsda + 3) & ~3ul) + 4;
			result.Add(new Function { Start = begin, Size = end - begin, Lsda = lsda });
		}
		return result;
	}

	/// <summary>
	/// Decodes the block ILC attaches to the unwind info of managed code: funclet-to-method links,
	/// the target of an unboxing stub, and the exception handling clauses.
	/// </summary>
	public static unsafe void ReadManagedInfo(Image img, Function f)
	{
		if (f.Lsda == 0 || !img.Contains(f.Lsda, 16))
			return;
		// ELF stores 32-bit self-relative pointers here, PE stores RVAs.
		ulong Ref(ulong at) => img.IsPE ? img.U32(at) : img.RelPtr32(at);
		ulong p = f.Lsda;
		int flags = img.U8(p++);
		f.ReversePInvoke = (flags & 0x08) != 0;
		if ((flags & 3) != 0)
		{
			// ELF: pointer to the method's block, then the distance to the method's start.
			// PE has neither; there a funclet belongs to the closest method in front of it.
			f.Parent = img.IsPE ? ulong.MaxValue : f.Start - img.U32(p + 4);
			return;
		}
		if ((flags & 0x10) != 0)
		{
			ulong data = Ref(p);
			p += 4;
			if (img.Contains(data, 8) && (img.U8(data) & 1) != 0)
				f.StubTarget = img.RelPtr32(data + 1);
		}
		if ((flags & 0x04) != 0)
		{
			ulong eh = Ref(p);
			if (!img.Contains(eh, 4))
				return;
			byte* q = img.Mem + eh;
			uint count = Internal.NativeFormat.NativePrimitiveDecoder.DecodeUnsigned(ref q);
			f.Clauses = new List<EhClause>();
			for (uint i = 0; i < count && i < 4096; i++)
			{
				uint tryStart = Internal.NativeFormat.NativePrimitiveDecoder.DecodeUnsigned(ref q);
				uint lengthAndKind = Internal.NativeFormat.NativePrimitiveDecoder.DecodeUnsigned(ref q);
				uint handler = Internal.NativeFormat.NativePrimitiveDecoder.DecodeUnsigned(ref q);
				int kind = (int)(lengthAndKind & 3);
				ulong catchType = 0;
				if (kind == 0) // typed
				{
					ulong at = (ulong)(q - img.Mem);
					catchType = Ref(at);
					q += 4;
				}
				else if (kind == 2) // filter
					Internal.NativeFormat.NativePrimitiveDecoder.DecodeUnsigned(ref q);
				f.Clauses.Add(new EhClause(kind, tryStart, lengthAndKind >> 2, handler, catchType));
			}
		}
	}
}
