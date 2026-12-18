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

using System.Runtime.InteropServices;
using System.Text;

using Internal.NativeFormat;

namespace NativeAotRecovery;

/// <summary>An object ILC allocated at compile time: a string literal, or a preinitialized static.</summary>
sealed class FrozenObject
{
	/// <summary>Address of the object reference (the MethodTable pointer), as code sees it.</summary>
	public ulong Rva;
	public MethodTable Type;
	public int Length = -1;
	public string Text;
	public int Size;
}

record Resource(string Assembly, string Name, ulong Rva, int Length);

/// <summary>
/// A field the reflection field map knows. For instance fields <see cref="Offset"/> is relative to
/// the object reference; for non-GC statics <see cref="Address"/> is the field itself; for GC and
/// thread statics <see cref="Address"/> is the statics block and <see cref="Offset"/> lies within it.
/// </summary>
record FieldLocation(ulong OwnerTable, string Owner, string Name, string Type, string Storage, int Offset, ulong Address);

/// <summary>Start of the static fields of one type; <see cref="Kind"/> is "non-GC", "GC" or "thread".</summary>
record StaticsBase(ulong Address, ulong OwnerTable, string Kind, ulong ClassConstructor);

static unsafe class Objects
{
	/// <summary>
	/// Which type a block of static fields belongs to. Two tables know: the class constructor
	/// context map (types with a lazily run static constructor; the constructor's address sits
	/// right in front of the type's non-GC statics) and the statics table of generic instantiations.
	/// </summary>
	public static List<StaticsBase> ReadStatics(Recovery r)
	{
		var result = new List<StaticsBase>();
		NativeHashtable.AllEntriesEnumerator Entries(RtrSection id)
		{
			var (start, end) = r.Mod[id];
			return new NativeHashtable(new NativeParser(new NativeReader(r.Img.Mem + start, (uint)(end - start)), 0)).EnumerateAllEntries();
		}
		if (r.Mod.Has(RtrSection.CCtorContextMap))
		{
			var e = Entries(RtrSection.CCtorContextMap);
			for (var p = e.GetNext(); !p.IsNull; p = e.GetNext())
			{
				ulong type = r.Types.ExternalReference(RtrSection.CommonFixupsTable, p.GetUnsigned());
				ulong statics = r.Types.ExternalReference(RtrSection.CommonFixupsTable, p.GetUnsigned());
				ulong cctor = r.Img.Contains(statics - 8, 8) && r.Img.PointerSlots.Contains(statics - 8) ? r.Img.U64(statics - 8) : 0;
				result.Add(new StaticsBase(statics, type, "non-GC", cctor));
			}
		}
		if (r.Mod.Has(RtrSection.StaticsInfoHashtable) && r.Mod.Has(RtrSection.NativeStatics))
		{
			var e = Entries(RtrSection.StaticsInfoHashtable);
			for (var p = e.GetNext(); !p.IsNull; p = e.GetNext())
			{
				ulong type = r.Types.ExternalReference(RtrSection.NativeReferences, p.GetUnsigned());
				// a bag: (kind, value) pairs up to kind 0
				for (uint kind = p.GetUnsigned(); kind != 0; kind = p.GetUnsigned())
				{
					uint value = p.GetUnsigned();
					string name = kind switch { 0x42 => "non-GC", 0x43 => "GC", 0x49 => "thread", _ => null };
					if (name != null)
						result.Add(new StaticsBase(r.Types.ExternalReference(RtrSection.NativeStatics, value), type, name, 0));
				}
			}
		}
		return result;
	}

	/// <summary>
	/// Walks the frozen object region: objects lie back to back, each an object header, a
	/// MethodTable pointer and the contents, so every object's size follows from its type.
	/// </summary>
	public static List<FrozenObject> ReadFrozen(Recovery r)
	{
		var result = new List<FrozenObject>();
		var (start, end) = r.Mod[RtrSection.FrozenObjectRegion];
		var img = r.Img;
		for (ulong p = start; p + 16 <= end;)
		{
			ulong reference = p + 8;
			if (!r.Types.Tables.TryGetValue(img.U64(reference), out var mt))
			{
				p += 8; // padding, or the terminating null
				continue;
			}
			var obj = new FrozenObject { Rva = reference, Type = mt };
			long size = mt.BaseSize;
			if (mt.HasComponentSize)
			{
				obj.Length = (int)img.U32(reference + 8);
				size += (long)obj.Length * mt.ComponentSize;
				if (mt.BaseSize == 22 && mt.ComponentSize == 2 && img.Contains(reference + 12, (ulong)obj.Length * 2))
					obj.Text = new string((char*)(img.Mem + reference + 12), 0, obj.Length);
			}
			obj.Size = (int)Math.Max(24, (size + 7) & ~7);
			result.Add(obj);
			p += (ulong)obj.Size;
		}
		return result;
	}

	public static List<FieldLocation> ReadFields(Recovery r)
	{
		var result = new List<FieldLocation>();
		if (!r.Mod.Has(RtrSection.FieldAccessMap))
			return result;
		var (start, end) = r.Mod[RtrSection.FieldAccessMap];
		var md = r.Md;
		var e = new NativeHashtable(new NativeParser(new NativeReader(r.Img.Mem + start, (uint)(end - start)), 0)).EnumerateAllEntries();
		for (var p = e.GetNext(); !p.IsNull; p = e.GetNext())
		{
			uint flags = p.GetUnsigned();
			ulong owner = r.Types.ExternalReference(RtrSection.CommonFixupsTable, p.GetUnsigned());
			var field = new Internal.Metadata.NativeFormat.Handle(Internal.Metadata.NativeFormat.HandleType.Field, (int)p.GetUnsigned()).ToFieldHandle(md.Reader).GetField(md.Reader);
			int storage = (int)(flags & 3), offset = -1;
			ulong address = 0;
			if (storage == 0 || (flags & 0x20) != 0)
				offset = (int)p.GetUnsigned();
			else
			{
				address = r.Types.ExternalReference(RtrSection.CommonFixupsTable, p.GetUnsigned());
				if (storage != 1)
					offset = (int)p.GetUnsigned();
			}
			string ownerName = r.Types.Tables.TryGetValue(owner, out var mt) && mt.Name != null ? mt.Name : $"MT_{owner:x}";
			result.Add(new FieldLocation(owner, ownerName, md.Str(field.Name), md.TypeName(field.Signature.GetFieldSignature(md.Reader).Type),
				storage switch { 0 => "instance", 1 => "static", 2 => "gcstatic", _ => "threadstatic" }, offset, address));
		}
		return result;
	}

	public static List<Resource> ReadResources(Recovery r)
	{
		var result = new List<Resource>();
		if (!r.Mod.Has(RtrSection.ResourceIndex))
			return result;
		var (start, end) = r.Mod[RtrSection.ResourceIndex];
		ulong data = r.Mod[RtrSection.ResourceData].Start;
		var e = new NativeHashtable(new NativeParser(new NativeReader(r.Img.Mem + start, (uint)(end - start)), 0)).EnumerateAllEntries();
		for (var p = e.GetNext(); !p.IsNull; p = e.GetNext())
		{
			string assembly = p.GetString(), name = p.GetString();
			uint offset = p.GetUnsigned(), length = p.GetUnsigned();
			result.Add(new Resource(assembly, name, data + offset, (int)length));
		}
		return result;
	}
}
