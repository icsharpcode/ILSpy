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

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace NativeAotRecovery;

record Section(string Name, ulong Rva, ulong Size, ulong FileSize, bool Exec, bool Write);

/// <summary>
/// An ELF64 or PE32+ file mapped the way the OS loader would map it, with base relocations
/// applied against a load address of zero. Every pointer stored in <see cref="Mem"/> is therefore
/// an RVA, and every address this tool prints is an RVA.
/// </summary>
sealed unsafe class Image
{
	public string Path;
	public byte[] File;
	public bool IsPE;
	public ulong PreferredBase;
	public byte* Mem;
	public ulong Size;
	public List<Section> Sections = new();
	/// <summary>PE only: linker section contributions, finer than <see cref="Sections"/>, if the file still lists them.</summary>
	public List<Section> Contributions = new();
	public int RelativeRelocs;
	/// <summary>Every location known to hold an absolute pointer: relocation targets and rehydrated pointers.</summary>
	public HashSet<ulong> PointerSlots = new();
	/// <summary>Slots the dynamic loader fills with the address of an imported symbol.</summary>
	public Dictionary<ulong, string> ImportSlots = new();
	/// <summary>Symbols that survive in the file (ELF .dynsym/.symtab, PE exports).</summary>
	public Dictionary<ulong, string> Symbols = new();
	/// <summary>All of them, including several names for one address.</summary>
	public List<(ulong Rva, string Name)> AllSymbols = new();
	/// <summary>Size the symbol table records for the symbol at an address, where it records one.</summary>
	public Dictionary<ulong, ulong> SymbolSizes = new();

	public static Image Load(string path)
	{
		var img = new Image { Path = path, File = System.IO.File.ReadAllBytes(path) };
		if (img.File[0] == 0x7f && img.File[1] == (byte)'E')
			img.LoadElf();
		else if (img.File[0] == 'M' && img.File[1] == 'Z')
			img.LoadPE();
		else
			throw new InvalidDataException("neither ELF nor PE: " + path);
		return img;
	}

	public bool Contains(ulong rva, ulong len = 1) => rva < Size && len <= Size - rva;
	public byte U8(ulong rva) => Mem[Check(rva, 1)];
	public ushort U16(ulong rva) => *(ushort*)(Mem + Check(rva, 2));
	public uint U32(ulong rva) => *(uint*)(Mem + Check(rva, 4));
	public int I32(ulong rva) => *(int*)(Mem + Check(rva, 4));
	public ulong U64(ulong rva) => *(ulong*)(Mem + Check(rva, 8));
	public ulong RelPtr32(ulong rva) => (ulong)((long)rva + I32(rva));
	public ReadOnlySpan<byte> Span(ulong rva, int len) => new(Mem + Check(rva, (ulong)len), len);

	ulong Check(ulong rva, ulong len)
	{
		if (!Contains(rva, len))
			throw new InvalidDataException($"read of {len} bytes at 0x{rva:x} is outside the image");
		return rva;
	}

	public Section SectionOf(ulong rva)
	{
		foreach (var s in Sections)
			if (rva >= s.Rva && rva - s.Rva < s.Size)
				return s;
		return null;
	}

	public Section SectionByName(string name) => Sections.FirstOrDefault(s => s.Name == name);
	public bool IsCode(ulong rva) => SectionOf(rva) is { Exec: true };

	void Allocate(ulong size)
	{
		Size = size;
		Mem = (byte*)NativeMemory.AllocZeroed((nuint)size + 16);
	}

	ulong F64(int o) => BinaryPrimitives.ReadUInt64LittleEndian(File.AsSpan(o));
	uint F32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(File.AsSpan(o));
	ushort F16(int o) => BinaryPrimitives.ReadUInt16LittleEndian(File.AsSpan(o));

	string CStr(ulong rva)
	{
		int n = 0;
		while (Mem[rva + (ulong)n] != 0)
			n++;
		return Encoding.UTF8.GetString(Mem + rva, n);
	}

	void LoadElf()
	{
		if (File[4] != 2 || File[5] != 1)
			throw new InvalidDataException("only little-endian ELF64 is supported");
		int phoff = (int)F64(0x20), shoff = (int)F64(0x28);
		int phentsize = F16(0x36), phnum = F16(0x38), shentsize = F16(0x3A), shnum = F16(0x3C), shstrndx = F16(0x3E);
		var loads = new List<(ulong off, ulong va, ulong filesz, ulong memsz, uint flags)>();
		ulong dynamicVa = 0, dynamicSize = 0;
		for (int i = 0; i < phnum; i++)
		{
			int p = phoff + i * phentsize;
			uint type = F32(p);
			if (type == 1)
				loads.Add((F64(p + 8), F64(p + 16), F64(p + 32), F64(p + 40), F32(p + 4)));
			else if (type == 2)
				(dynamicVa, dynamicSize) = (F64(p + 16), F64(p + 40));
		}
		Allocate(loads.Max(l => l.va + l.memsz));
		foreach (var l in loads)
			File.AsSpan((int)l.off, (int)l.filesz).CopyTo(new Span<byte>(Mem + l.va, (int)l.filesz));

		if (shoff != 0 && shnum != 0)
		{
			int strtab = (int)F64(shoff + shstrndx * shentsize + 24);
			for (int i = 0; i < shnum; i++)
			{
				int s = shoff + i * shentsize;
				ulong flags = F64(s + 8);
				if ((flags & 2) == 0 || (flags & 0x400) != 0) // not SHF_ALLOC, or SHF_TLS (not at its link address)
					continue;
				int nameOff = strtab + (int)F32(s);
				int nameEnd = Array.IndexOf(File, (byte)0, nameOff);
				string name = Encoding.ASCII.GetString(File, nameOff, nameEnd - nameOff);
				ulong size = F64(s + 32);
				Sections.Add(new Section(name, F64(s + 16), size, F32(s + 4) == 8 ? 0 : size, (flags & 4) != 0, (flags & 1) != 0));
			}
			ReadElfSymtab(shoff, shentsize, shnum);
		}
		else
		{
			// shortcut: without section headers the segments stand in for sections, so the
			// name-based lookups (__managedcode, .hydrated) fall back to their heuristics.
			foreach (var l in loads)
				Sections.Add(new Section("LOAD", l.va, l.memsz, l.filesz, (l.flags & 1) != 0, (l.flags & 2) != 0));
		}

		ulong rela = 0, relasz = 0, jmprel = 0, pltrelsz = 0, symtab = 0, strtabVa = 0;
		for (ulong d = dynamicVa; d < dynamicVa + dynamicSize; d += 16)
		{
			long tag = (long)U64(d);
			ulong val = U64(d + 8);
			switch (tag)
			{
				case 7: rela = val; break;
				case 8: relasz = val; break;
				case 23: jmprel = val; break;
				case 2: pltrelsz = val; break;
				case 6: symtab = val; break;
				case 5: strtabVa = val; break;
				case 36: throw new NotSupportedException("DT_RELR packed relocations are not implemented");
			}
		}
		ushort machine = F16(0x12);
		uint relative = machine == 183 ? 1027u : 8u; // R_AARCH64_RELATIVE : R_X86_64_RELATIVE
		foreach (var (start, size) in new[] { (rela, relasz), (jmprel, pltrelsz) })
		{
			for (ulong r = start; r < start + size; r += 24)
			{
				ulong offset = U64(r), info = U64(r + 8);
				long addend = (long)U64(r + 16);
				if ((uint)info == relative)
				{
					*(ulong*)(Mem + offset) = (ulong)addend;
					PointerSlots.Add(offset);
					RelativeRelocs++;
				}
				else if (symtab != 0 && (info >> 32) != 0)
				{
					ImportSlots[offset] = CStr(strtabVa + U32(symtab + (info >> 32) * 24));
				}
			}
		}
	}

	void ReadElfSymtab(int shoff, int shentsize, int shnum)
	{
		for (int i = 0; i < shnum; i++)
		{
			int s = shoff + i * shentsize;
			uint type = F32(s + 4);
			if (type != 2 && type != 11) // SHT_SYMTAB, SHT_DYNSYM
				continue;
			int off = (int)F64(s + 24), size = (int)F64(s + 32);
			int strOff = (int)F64(shoff + (int)F32(s + 40) * shentsize + 24);
			for (int e = off; e < off + size; e += 24)
			{
				ulong value = F64(e + 8);
				int symType = File[e + 4] & 0xf;
				if (F16(e + 6) == 0 || value == 0 || symType > 2) // undefined, or section/file/TLS symbol
					continue;
				int nameOff = strOff + (int)F32(e);
				int nameEnd = Array.IndexOf(File, (byte)0, nameOff);
				if (nameEnd > nameOff)
				{
					string name = Encoding.UTF8.GetString(File, nameOff, nameEnd - nameOff);
					Symbols.TryAdd(value, name);
					AllSymbols.Add((value, name));
					if (F64(e + 16) is var symSize and not 0)
						SymbolSizes[value] = symSize;
				}
			}
		}
	}

	void LoadPE()
	{
		IsPE = true;
		int pe = (int)F32(0x3c);
		int nsec = F16(pe + 6), optSize = F16(pe + 20), opt = pe + 24;
		if (F16(opt) != 0x20b)
			throw new InvalidDataException("only PE32+ is supported");
		PreferredBase = F64(opt + 24);
		Allocate(F32(opt + 56));
		int sec = opt + optSize;
		for (int i = 0; i < nsec; i++, sec += 40)
		{
			string name = Encoding.ASCII.GetString(File, sec, 8).TrimEnd('\0');
			uint vsize = F32(sec + 8), va = F32(sec + 12), rawSize = F32(sec + 16), raw = F32(sec + 20), ch = F32(sec + 36);
			uint copy = Math.Min(vsize, rawSize);
			File.AsSpan((int)raw, (int)copy).CopyTo(new Span<byte>(Mem + va, (int)copy));
			Sections.Add(new Section(name, va, vsize, copy, (ch & 0x20000000) != 0, (ch & 0x80000000) != 0));
		}
		// Base relocation directory is data directory 5; DIR64 entries hold PreferredBase + RVA.
		uint relocRva = F32(opt + 112 + 5 * 8), relocSize = F32(opt + 112 + 5 * 8 + 4);
		for (ulong b = relocRva; b < relocRva + relocSize;)
		{
			uint page = U32(b), blockSize = U32(b + 4);
			if (blockSize < 8)
				break;
			for (ulong e = b + 8; e < b + blockSize; e += 2)
			{
				ushort entry = U16(e);
				if (entry >> 12 == 10)
				{
					*(ulong*)(Mem + page + (entry & 0xfffu)) -= PreferredBase;
					PointerSlots.Add(page + (entry & 0xfffu));
					RelativeRelocs++;
				}
			}
			b += blockSize;
		}
		// Debug directory is data directory 6. Its entry of type 13 is the linker's list of section
		// contributions, which survives in release builds and still says where ".managedcode$I"
		// and ".unbox$M" went inside the merged .text section.
		uint dbgRva = F32(opt + 112 + 6 * 8), dbgSize = F32(opt + 112 + 6 * 8 + 4);
		for (ulong d = dbgRva; d + 28 <= dbgRva + dbgSize && Contains(d, 28); d += 28)
		{
			if (U32(d + 12) != 13)
				continue;
			ulong p = U32(d + 20) + 4ul, end = U32(d + 20) + (ulong)U32(d + 16);
			while (p + 9 <= end && Contains(p, 9))
			{
				ulong nameEnd = p + 8;
				while (nameEnd < end && U8(nameEnd) != 0)
					nameEnd++;
				Contributions.Add(new Section(Encoding.ASCII.GetString(Span(p + 8, (int)(nameEnd - p - 8))), U32(p), U32(p + 4), U32(p + 4), false, false));
				p = (nameEnd + 4) & ~3ul;
			}
		}
		// Export directory is data directory 0.
		uint expRva = F32(opt + 112);
		if (expRva != 0)
		{
			uint count = U32(expRva + 24), funcs = U32(expRva + 28), names = U32(expRva + 32), ords = U32(expRva + 36);
			for (uint i = 0; i < count; i++)
				Symbols.TryAdd(U32(funcs + 4u * U16(ords + 2 * i)), CStr(U32(names + 4 * i)));
		}
	}
}
