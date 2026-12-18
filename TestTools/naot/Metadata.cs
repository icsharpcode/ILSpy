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

using Internal.Metadata.NativeFormat;
using Internal.NativeFormat;

namespace NativeAotRecovery;

/// <summary>One compiled method body, as named by the stack trace map.</summary>
record MethodBody(ulong Rva, Handle OwningType, string Name, MethodSignatureHandle Signature, ConstantStringArrayHandle GenericArgs, bool Hidden);

/// <summary>
/// The reflection metadata blob (Internal.Metadata.NativeFormat) and the formatting of its
/// handles into C#-like names.
/// </summary>
sealed unsafe class Metadata
{
	public readonly MetadataReader Reader;
	readonly Dictionary<int, string> typeNames = new();

	public Metadata(Image img, ulong start, ulong end)
	{
		Reader = new MetadataReader((IntPtr)(img.Mem + start), checked((int)(end - start)));
	}

	/// <summary>The TypeDefinition and TypeReference handles formatted so far.</summary>
	public IEnumerable<Handle> TouchedTypes() => typeNames.Keys.Select(Handle.FromIntToken)
		.Where(h => h.HandleType is HandleType.TypeDefinition or HandleType.TypeReference).ToList();

	public string Str(ConstantStringValueHandle h) => h.IsNil ? "" : h.GetConstantStringValue(Reader).Value;

	public string ScopeOf(Handle type)
	{
		for (int guard = 0; guard < 64 && !type.IsNil; guard++)
		{
			switch (type.HandleType)
			{
				case HandleType.TypeDefinition:
					var td = type.ToTypeDefinitionHandle(Reader).GetTypeDefinition(Reader);
					type = td.EnclosingType.IsNil ? td.NamespaceDefinition : td.EnclosingType;
					break;
				case HandleType.TypeReference:
					type = type.ToTypeReferenceHandle(Reader).GetTypeReference(Reader).ParentNamespaceOrType;
					break;
				case HandleType.NamespaceDefinition:
					type = type.ToNamespaceDefinitionHandle(Reader).GetNamespaceDefinition(Reader).ParentScopeOrNamespace;
					break;
				case HandleType.NamespaceReference:
					type = type.ToNamespaceReferenceHandle(Reader).GetNamespaceReference(Reader).ParentScopeOrNamespace;
					break;
				case HandleType.ScopeDefinition:
					return Str(type.ToScopeDefinitionHandle(Reader).GetScopeDefinition(Reader).Name);
				case HandleType.ScopeReference:
					return Str(type.ToScopeReferenceHandle(Reader).GetScopeReference(Reader).Name);
				case HandleType.TypeSpecification:
					type = type.ToTypeSpecificationHandle(Reader).GetTypeSpecification(Reader).Signature;
					break;
				case HandleType.TypeInstantiationSignature:
					type = type.ToTypeInstantiationSignatureHandle(Reader).GetTypeInstantiationSignature(Reader).GenericType;
					break;
				default:
					return "";
			}
		}
		return "";
	}

	string Namespace(Handle h)
	{
		var parts = new List<string>();
		while (!h.IsNil)
		{
			string name;
			if (h.HandleType == HandleType.NamespaceDefinition)
			{
				var ns = h.ToNamespaceDefinitionHandle(Reader).GetNamespaceDefinition(Reader);
				(name, h) = (Str(ns.Name), ns.ParentScopeOrNamespace);
			}
			else if (h.HandleType == HandleType.NamespaceReference)
			{
				var ns = h.ToNamespaceReferenceHandle(Reader).GetNamespaceReference(Reader);
				(name, h) = (Str(ns.Name), ns.ParentScopeOrNamespace);
			}
			else
				break;
			if (name.Length > 0)
				parts.Add(name);
		}
		parts.Reverse();
		return string.Join(".", parts);
	}

	/// <summary>Full name of a type handle: Namespace.Outer.Inner&lt;Args&gt;, with generic arity ticks kept.</summary>
	public string TypeName(Handle h)
	{
		if (h.IsNil)
			return "?";
		if (typeNames.TryGetValue(h.ToIntToken(), out var cached))
			return cached;
		string result;
		switch (h.HandleType)
		{
			case HandleType.TypeDefinition:
			{
				var td = h.ToTypeDefinitionHandle(Reader).GetTypeDefinition(Reader);
				if (!td.EnclosingType.IsNil)
					result = TypeName(td.EnclosingType) + "." + Str(td.Name);
				else
				{
					string ns = Namespace(td.NamespaceDefinition);
					result = ns.Length > 0 ? ns + "." + Str(td.Name) : Str(td.Name);
				}
				break;
			}
			case HandleType.TypeReference:
			{
				var tr = h.ToTypeReferenceHandle(Reader).GetTypeReference(Reader);
				if (tr.ParentNamespaceOrType.HandleType == HandleType.TypeReference)
					result = TypeName(tr.ParentNamespaceOrType) + "." + Str(tr.TypeName);
				else
				{
					string ns = Namespace(tr.ParentNamespaceOrType);
					result = ns.Length > 0 ? ns + "." + Str(tr.TypeName) : Str(tr.TypeName);
				}
				break;
			}
			case HandleType.TypeSpecification:
				result = TypeName(h.ToTypeSpecificationHandle(Reader).GetTypeSpecification(Reader).Signature);
				break;
			case HandleType.TypeInstantiationSignature:
			{
				var inst = h.ToTypeInstantiationSignatureHandle(Reader).GetTypeInstantiationSignature(Reader);
				var args = new List<string>();
				foreach (var a in inst.GenericTypeArguments)
					args.Add(TypeName(a));
				result = TypeName(inst.GenericType) + "<" + string.Join(",", args) + ">";
				break;
			}
			case HandleType.SZArraySignature:
				result = TypeName(h.ToSZArraySignatureHandle(Reader).GetSZArraySignature(Reader).ElementType) + "[]";
				break;
			case HandleType.ArraySignature:
			{
				var arr = h.ToArraySignatureHandle(Reader).GetArraySignature(Reader);
				result = TypeName(arr.ElementType) + "[" + new string(',', Math.Max(0, arr.Rank - 1)) + "]";
				break;
			}
			case HandleType.PointerSignature:
				result = TypeName(h.ToPointerSignatureHandle(Reader).GetPointerSignature(Reader).Type) + "*";
				break;
			case HandleType.ByReferenceSignature:
				result = TypeName(h.ToByReferenceSignatureHandle(Reader).GetByReferenceSignature(Reader).Type) + "&";
				break;
			case HandleType.TypeVariableSignature:
				result = "!" + h.ToTypeVariableSignatureHandle(Reader).GetTypeVariableSignature(Reader).Number;
				break;
			case HandleType.MethodTypeVariableSignature:
				result = "!!" + h.ToMethodTypeVariableSignatureHandle(Reader).GetMethodTypeVariableSignature(Reader).Number;
				break;
			case HandleType.ModifiedType:
				result = TypeName(h.ToModifiedTypeHandle(Reader).GetModifiedType(Reader).Type);
				break;
			case HandleType.FunctionPointerSignature:
			{
				var sig = h.ToFunctionPointerSignatureHandle(Reader).GetFunctionPointerSignature(Reader).Signature.GetMethodSignature(Reader);
				var parts = new List<string>();
				foreach (var p in sig.Parameters)
					parts.Add(TypeName(p));
				parts.Add(TypeName(sig.ReturnType));
				result = "delegate*<" + string.Join(",", parts) + ">";
				break;
			}
			default:
				result = "?" + h.HandleType;
				break;
		}
		typeNames[h.ToIntToken()] = result;
		return result;
	}

	public string Parameters(MethodSignatureHandle h)
	{
		if (h.IsNil)
			return "";
		var parts = new List<string>();
		foreach (var p in h.GetMethodSignature(Reader).Parameters)
			parts.Add(TypeName(p));
		return string.Join(",", parts);
	}

	public string ReturnType(MethodSignatureHandle h) => h.IsNil ? "?" : TypeName(h.GetMethodSignature(Reader).ReturnType);

	public string GenericArgs(ConstantStringArrayHandle h)
	{
		if (h.IsNil)
			return "";
		var parts = new List<string>();
		foreach (var a in h.GetConstantStringArray(Reader).Value)
			parts.Add(Str(a.ToConstantStringValueHandle(Reader)));
		return "<" + string.Join(",", parts) + ">";
	}

	/// <summary>Name, generic parameter list and parameter types of a Method record, without the declaring type.</summary>
	public string MethodSignature(MethodHandle h, string genericArgs = null)
	{
		var m = h.GetMethod(Reader);
		if (genericArgs == null && m.GenericParameters.Count > 0)
		{
			var names = new List<string>();
			foreach (var g in m.GenericParameters)
				names.Add(Str(g.GetGenericParameter(Reader).Name));
			genericArgs = "<" + string.Join(",", names) + ">";
		}
		return $"{Str(m.Name)}{genericArgs}({Parameters(m.Signature)})";
	}

	public string MethodName(MethodBody m) =>
		$"{TypeName(m.OwningType)}.{m.Name}{GenericArgs(m.GenericArgs)}({Parameters(m.Signature)})";

	/// <summary>
	/// Decodes the map the runtime uses to print stack traces: a delta-encoded list of
	/// (owning type, name, signature, method instantiation, code address) records, one per
	/// compiled managed method body that is allowed to show up in a stack trace.
	/// </summary>
	public List<MethodBody> ReadStackTraceMap(Image img, ulong start, ulong end)
	{
		int count = img.I32(start);
		var result = new List<MethodBody>(count);
		byte* p = img.Mem + start + 4, pEnd = img.Mem + end;
		Handle owningType = default;
		MethodSignatureHandle signature = default;
		ConstantStringValueHandle name = default;
		ConstantStringArrayHandle methodInst = default;
		while (p < pEnd)
		{
			byte command = *p++;
			if ((command & 0x01) != 0)
				owningType = Handle.FromIntToken((int)NativePrimitiveDecoder.ReadUInt32(ref p));
			if ((command & 0x02) != 0)
				name = new Handle(HandleType.ConstantStringValue, (int)NativePrimitiveDecoder.DecodeUnsigned(ref p)).ToConstantStringValueHandle(Reader);
			if ((command & 0x04) != 0)
			{
				signature = new Handle(HandleType.MethodSignature, (int)NativePrimitiveDecoder.DecodeUnsigned(ref p)).ToMethodSignatureHandle(Reader);
				methodInst = default;
			}
			if ((command & 0x08) != 0)
			{
				signature = new Handle(HandleType.MethodSignature, (int)NativePrimitiveDecoder.DecodeUnsigned(ref p)).ToMethodSignatureHandle(Reader);
				methodInst = new Handle(HandleType.ConstantStringArray, (int)NativePrimitiveDecoder.DecodeUnsigned(ref p)).ToConstantStringArrayHandle(Reader);
			}
			ulong rva = (ulong)(p - img.Mem) + (ulong)(long)*(int*)p;
			p += 4;
			result.Add(new MethodBody(rva, owningType, Str(name), signature, methodInst, (command & 0x10) != 0));
		}
		if (result.Count != count)
			throw new InvalidDataException($"stack trace map: header says {count} entries, decoded {result.Count}");
		result.Sort((a, b) => a.Rva.CompareTo(b.Rva));
		return result;
	}
}
