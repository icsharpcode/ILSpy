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

/// <summary>Section ids of the NativeAOT module header (ReadyToRunSectionType in dotnet/runtime).</summary>
enum RtrSection
{
	GCStaticRegion = 201,
	ThreadStaticRegion = 202,
	TypeManagerIndirection = 204,
	EagerCctor = 205,
	FrozenObjectRegion = 206,
	DehydratedData = 207,
	ThreadStaticOffsetRegion = 208,
	ImportAddressTables = 212,
	ModuleInitializerList = 213,
	// 300 + ReflectionMapBlob
	TypeMap = 301,
	ArrayMap = 302,
	PointerTypeMap = 303,
	FunctionPointerTypeMap = 304,
	InvokeMap = 306,
	VirtualInvokeMap = 307,
	CommonFixupsTable = 308,
	FieldAccessMap = 309,
	CCtorContextMap = 310,
	ByRefTypeMap = 311,
	EmbeddedMetadata = 313,
	UnboxingAndInstantiatingStubMap = 315,
	StructMarshallingStubMap = 316,
	DelegateMarshallingStubMap = 317,
	GenericVirtualMethodTable = 318,
	InterfaceGenericVirtualMethodTable = 319,
	TypeTemplateMap = 321,
	GenericMethodsTemplateMap = 322,
	ResourceIndex = 324,
	ResourceData = 325,
	StackTraceEmbeddedMetadata = 326,
	StackTraceMethodRvaToTokenMapping = 327,
	NativeLayoutInfo = 330,
	NativeReferences = 331,
	GenericsHashtable = 332,
	NativeStatics = 333,
	StaticsInfoHashtable = 334,
	GenericMethodsHashtable = 335,
	ExactMethodInstantiationsHashtable = 336,
	ExternalTypeMap = 340,
	ProxyTypeMap = 341,
}

/// <summary>
/// The module header ILC emits ("RTR" signature) and the typed sections it lists. Locating it
/// needs no symbols: the signature plus the fixed entry size are distinctive enough to scan for.
/// </summary>
sealed unsafe class RtrModule
{
	public Image Image;
	public ulong HeaderRva;
	public int Major, Minor;
	public SortedDictionary<int, (ulong Start, ulong End)> Sections = new();
	public (ulong Start, ulong End) Hydrated;

	public static RtrModule Find(Image img)
	{
		foreach (var s in img.Sections)
		{
			if (s.Exec || s.FileSize < 16)
				continue;
			for (ulong p = (s.Rva + 3) & ~3ul; p + 16 <= s.Rva + s.FileSize; p += 4)
			{
				if (img.U32(p) != 0x00525452 || img.U8(p + 14) != 24 || img.U8(p + 15) != 1)
					continue;
				int count = img.U16(p + 12);
				if (count == 0 || count > 200 || !img.Contains(p + 16, (ulong)count * 24))
					continue;
				var m = new RtrModule { Image = img, HeaderRva = p, Major = img.U16(p + 4), Minor = img.U16(p + 6) };
				bool ok = true;
				for (int i = 0; i < count && ok; i++)
				{
					ulong row = p + 16 + (ulong)i * 24;
					int id = img.I32(row);
					ulong start = img.U64(row + 8), end = (img.I32(row + 4) & 1) != 0 ? img.U64(row + 16) : 0;
					ok = id is >= 100 and < 400 && img.Contains(start) && end <= img.Size;
					m.Sections[id] = (start, end);
				}
				if (!ok)
					continue;
				m.Rehydrate();
				return m;
			}
		}
		return null;
	}

	public bool Has(RtrSection id) => Sections.ContainsKey((int)id);
	public (ulong Start, ulong End) this[RtrSection id] => Sections.TryGetValue((int)id, out var r) ? r : default;

	/// <summary>
	/// Replays the startup routine that expands the compressed, relocation-free image of the
	/// writable data (StartupCodeHelpers.RehydrateData). MethodTables, frozen objects and static
	/// bases only exist in the image after this ran.
	/// </summary>
	void Rehydrate()
	{
		if (!Has(RtrSection.DehydratedData))
			return;
		var (start, end) = this[RtrSection.DehydratedData];
		var img = Image;
		ulong dest = img.RelPtr32(start), destStart = dest;
		ulong cur = start + 4;
		while (cur < end)
		{
			byte b = img.U8(cur++);
			int command = b & 7, payload = b >> 3;
			int extra = payload - 28;
			if (extra > 0)
			{
				payload = img.U8(cur++);
				if (extra > 1)
					payload += img.U8(cur++) << 8;
				if (extra > 2)
					payload += img.U8(cur++) << 16;
				payload += 28;
			}
			switch (command)
			{
				case 0: // Copy
					Buffer.MemoryCopy(img.Mem + cur, img.Mem + dest, payload, payload);
					dest += (ulong)payload;
					cur += (ulong)payload;
					break;
				case 1: // ZeroFill
					dest += (ulong)payload;
					break;
				case 2: // RelPtr32Reloc
					*(int*)(img.Mem + dest) = (int)(long)(img.RelPtr32(end + (ulong)payload * 4) - dest);
					dest += 4;
					break;
				case 3: // PtrReloc
					*(ulong*)(img.Mem + dest) = img.RelPtr32(end + (ulong)payload * 4);
					img.PointerSlots.Add(dest);
					dest += 8;
					break;
				case 4: // InlineRelPtr32Reloc
					for (; payload > 0; payload--, dest += 4, cur += 4)
						*(int*)(img.Mem + dest) = (int)(long)(img.RelPtr32(cur) - dest);
					break;
				case 5: // InlinePtrReloc
					for (; payload > 0; payload--, dest += 8, cur += 4)
					{
						*(ulong*)(img.Mem + dest) = img.RelPtr32(cur);
						img.PointerSlots.Add(dest);
					}
					break;
				default:
					throw new InvalidDataException($"unknown dehydration command {command} at 0x{cur:x}");
			}
		}
		Hydrated = (destStart, dest);
	}
}
