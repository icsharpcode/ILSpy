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

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

using NF = Internal.Metadata.NativeFormat;

namespace NativeAotRecovery;

/// <summary>
/// Writes the recovered metadata back as ECMA-335 assemblies, one per original assembly, so that
/// tools made for .NET assemblies can browse a Native AOT image. The assemblies hold declarations
/// only: methods have no body, and a NativeCode attribute says where their machine code is.
/// </summary>
sealed class Emitter
{
	sealed class EType
	{
		public string Scope, Namespace, Name, FullName;
		public EType Enclosing;
		/// <summary>Nil for a type the metadata only refers to; such a type is known by the methods found in it.</summary>
		public NF.TypeDefinitionHandle Def;
		public bool HasDef;
		public int Row;
		public List<MethodBody> Bodies = new();
	}

	sealed class Asm
	{
		public string Scope;
		public MetadataBuilder Mb = new();
		public Dictionary<string, AssemblyReferenceHandle> AsmRefs = new();
		public Dictionary<string, EntityHandle> TypeRefs = new();
		public List<(EntityHandle Owner, GenericParameterAttributes Flags, string Name, int Index)> GenericParams = new();
		public MethodDefinitionHandle AttributeCtor;
	}

	static readonly Dictionary<string, byte> Primitives = new() {
		["System.Void"] = 0x01, ["System.Boolean"] = 0x02, ["System.Char"] = 0x03, ["System.SByte"] = 0x04, ["System.Byte"] = 0x05,
		["System.Int16"] = 0x06, ["System.UInt16"] = 0x07, ["System.Int32"] = 0x08, ["System.UInt32"] = 0x09, ["System.Int64"] = 0x0a,
		["System.UInt64"] = 0x0b, ["System.Single"] = 0x0c, ["System.Double"] = 0x0d, ["System.String"] = 0x0e,
		["System.TypedReference"] = 0x16, ["System.IntPtr"] = 0x18, ["System.UIntPtr"] = 0x19, ["System.Object"] = 0x1c,
	};
	const string CoreLib = "System.Private.CoreLib";

	readonly Recovery r;
	readonly Metadata md;
	readonly Dictionary<(string Scope, string Name), EType> types = new();
	readonly Dictionary<string, List<EType>> byScope = new();
	readonly Dictionary<string, Version> versions = new();
	readonly HashSet<string> valueTypes = new();
	readonly ILookup<string, CodeName> addresses;
	public int Assemblies, TypeCount, MethodCount, MethodsWithCode;

	NF.MetadataReader Reader => md.Reader;

	public Emitter(Recovery r)
	{
		this.r = r;
		md = r.Md;
		foreach (var s in Reader.ScopeDefinitions)
		{
			var scope = s.GetScopeDefinition(Reader);
			versions[md.Str(scope.Name)] = new Version(scope.MajorVersion, scope.MinorVersion, scope.BuildNumber, scope.RevisionNumber);
		}
		foreach (var h in r.TypeDefinitions)
		{
			var def = h.ToTypeDefinitionHandle(Reader);
			var td = def.GetTypeDefinition(Reader);
			var et = Add(md.ScopeOf(h), md.TypeName(h), md.Str(td.Name), td.EnclosingType.IsNil ? null : types[(md.ScopeOf(h), md.TypeName(td.EnclosingType))]);
			(et.Def, et.HasDef) = (def, true);
			string baseName = td.BaseType.IsNil ? "" : md.TypeName(td.BaseType);
			if (baseName == "System.ValueType" && et.FullName != "System.Enum" || baseName == "System.Enum")
				valueTypes.Add(et.FullName);
		}
		foreach (var mt in r.Types.Tables.Values)
			if (mt.IsValueType && mt.Name != null)
				valueTypes.Add(Commands.StripArguments(mt.Name));
		foreach (var b in r.Bodies)
			if (DefinitionOf(b.OwningType) is { IsNil: false } owner)
				Referenced(owner)?.Bodies.Add(b);
		addresses = r.Names.Values.ToLookup(n => Commands.StripArguments(n.Type) + "::" + MemberKey(n.Member));
	}

	EType Add(string scope, string fullName, string name, EType enclosing)
	{
		var et = new EType {
			Scope = scope, FullName = fullName, Name = name, Enclosing = enclosing,
			Namespace = enclosing == null && fullName.Length > name.Length ? fullName[..^(name.Length + 1)] : "",
		};
		types[(scope, fullName)] = et;
		if (!byScope.TryGetValue(scope, out var list))
			byScope[scope] = list = new();
		list.Add(et);
		return et;
	}

	/// <summary>The type a method's owner handle stands for once generic arguments are dropped.</summary>
	NF.Handle DefinitionOf(NF.Handle h)
	{
		for (int guard = 0; guard < 8 && !h.IsNil; guard++)
		{
			switch (h.HandleType)
			{
				case NF.HandleType.TypeDefinition:
				case NF.HandleType.TypeReference:
					return h;
				case NF.HandleType.TypeSpecification:
					h = h.ToTypeSpecificationHandle(Reader).GetTypeSpecification(Reader).Signature;
					break;
				case NF.HandleType.TypeInstantiationSignature:
					h = h.ToTypeInstantiationSignatureHandle(Reader).GetTypeInstantiationSignature(Reader).GenericType;
					break;
				default:
					return default;
			}
		}
		return default;
	}

	/// <summary>The emitted type for a definition or reference handle, created on demand for references.</summary>
	EType Referenced(NF.Handle h)
	{
		string scope = md.ScopeOf(h), full = md.TypeName(h);
		if (types.TryGetValue((scope, full), out var known) || h.HandleType != NF.HandleType.TypeReference)
			return known;
		var tr = h.ToTypeReferenceHandle(Reader).GetTypeReference(Reader);
		return Add(scope, full, md.Str(tr.TypeName), tr.ParentNamespaceOrType.HandleType == NF.HandleType.TypeReference ? Referenced(tr.ParentNamespaceOrType) : null);
	}

	/// <summary>"Name(parameter types)" without the generic argument list between them.</summary>
	static string MemberKey(string member)
	{
		int paren = member.IndexOf('(', 1);
		return paren < 0 ? member : Commands.StripArguments(member[..paren]) + member[paren..];
	}

	public void Run(string dir)
	{
		Directory.CreateDirectory(dir);
		foreach (var (scope, list) in byScope)
		{
			for (int i = 0; i < list.Count; i++)
				list[i].Row = 3 + i; // behind <Module> and the attribute type
			EmitScope(scope, list, dir);
		}
	}

	AssemblyReferenceHandle AsmRef(Asm a, string scope)
	{
		if (scope.Length == 0)
			scope = "unknown";
		if (!a.AsmRefs.TryGetValue(scope, out var handle))
			a.AsmRefs[scope] = handle = a.Mb.AddAssemblyReference(a.Mb.GetOrAddString(scope), versions.GetValueOrDefault(scope, new Version(0, 0, 0, 0)), default, default, 0, default);
		return handle;
	}

	EntityHandle Resolve(NF.Handle h, Asm a)
	{
		string scope = md.ScopeOf(h), full = md.TypeName(h);
		if (scope == a.Scope && types.TryGetValue((scope, full), out var et))
			return MetadataTokens.TypeDefinitionHandle(et.Row);
		string key = scope + "|" + full;
		if (a.TypeRefs.TryGetValue(key, out var known))
			return known;
		NF.Handle enclosing = default;
		string name;
		if (h.HandleType == NF.HandleType.TypeDefinition)
		{
			var td = h.ToTypeDefinitionHandle(Reader).GetTypeDefinition(Reader);
			if (!td.EnclosingType.IsNil)
				enclosing = td.EnclosingType;
			name = md.Str(td.Name);
		}
		else
		{
			var tr = h.ToTypeReferenceHandle(Reader).GetTypeReference(Reader);
			if (tr.ParentNamespaceOrType.HandleType == NF.HandleType.TypeReference)
				enclosing = tr.ParentNamespaceOrType;
			name = md.Str(tr.TypeName);
		}
		EntityHandle parent = enclosing.IsNil ? AsmRef(a, scope) : Resolve(enclosing, a);
		if (parent.Kind == HandleKind.TypeDefinition)
			parent = AsmRef(a, scope); // shortcut: a nested type that is only referenced, inside a type defined here, is emitted as a top-level reference
		string ns = enclosing.IsNil && full.Length > name.Length ? full[..^(name.Length + 1)] : "";
		return a.TypeRefs[key] = a.Mb.AddTypeReference(parent, ns.Length > 0 ? a.Mb.GetOrAddString(ns) : default, a.Mb.GetOrAddString(name));
	}

	void EncodeType(BlobBuilder b, NF.Handle h, Asm a)
	{
		switch (h.HandleType)
		{
			case NF.HandleType.TypeDefinition:
			case NF.HandleType.TypeReference:
				string full = md.TypeName(h);
				if (Primitives.TryGetValue(full, out byte code) && md.ScopeOf(h) == CoreLib)
				{
					b.WriteByte(code);
					break;
				}
				b.WriteByte((byte)(valueTypes.Contains(full) ? 0x11 : 0x12));
				b.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(Resolve(h, a)));
				break;
			case NF.HandleType.TypeSpecification:
				EncodeType(b, h.ToTypeSpecificationHandle(Reader).GetTypeSpecification(Reader).Signature, a);
				break;
			case NF.HandleType.TypeInstantiationSignature:
				var inst = h.ToTypeInstantiationSignatureHandle(Reader).GetTypeInstantiationSignature(Reader);
				b.WriteByte(0x15);
				EncodeType(b, inst.GenericType, a);
				b.WriteCompressedInteger(inst.GenericTypeArguments.Count);
				foreach (var arg in inst.GenericTypeArguments)
					EncodeType(b, arg, a);
				break;
			case NF.HandleType.SZArraySignature:
				b.WriteByte(0x1d);
				EncodeType(b, h.ToSZArraySignatureHandle(Reader).GetSZArraySignature(Reader).ElementType, a);
				break;
			case NF.HandleType.ArraySignature:
				var array = h.ToArraySignatureHandle(Reader).GetArraySignature(Reader);
				b.WriteByte(0x14);
				EncodeType(b, array.ElementType, a);
				b.WriteCompressedInteger(array.Rank);
				b.WriteCompressedInteger(0); // no sizes
				b.WriteCompressedInteger(0); // no lower bounds
				break;
			case NF.HandleType.PointerSignature:
				b.WriteByte(0x0f);
				EncodeType(b, h.ToPointerSignatureHandle(Reader).GetPointerSignature(Reader).Type, a);
				break;
			case NF.HandleType.ByReferenceSignature:
				b.WriteByte(0x10);
				EncodeType(b, h.ToByReferenceSignatureHandle(Reader).GetByReferenceSignature(Reader).Type, a);
				break;
			case NF.HandleType.TypeVariableSignature:
				b.WriteByte(0x13);
				b.WriteCompressedInteger(h.ToTypeVariableSignatureHandle(Reader).GetTypeVariableSignature(Reader).Number);
				break;
			case NF.HandleType.MethodTypeVariableSignature:
				b.WriteByte(0x1e);
				b.WriteCompressedInteger(h.ToMethodTypeVariableSignatureHandle(Reader).GetMethodTypeVariableSignature(Reader).Number);
				break;
			case NF.HandleType.ModifiedType:
				EncodeType(b, h.ToModifiedTypeHandle(Reader).GetModifiedType(Reader).Type, a);
				break;
			default:
				// shortcut: function pointers become native int, widen if their signatures matter
				b.WriteByte(0x18);
				break;
		}
	}

	/// <summary>A base type or interface: a plain type, or a type specification for anything constructed.</summary>
	EntityHandle TypeToken(NF.Handle h, Asm a)
	{
		if (h.HandleType is NF.HandleType.TypeDefinition or NF.HandleType.TypeReference)
			return Resolve(h, a);
		var blob = new BlobBuilder();
		EncodeType(blob, h, a);
		return a.Mb.AddTypeSpecification(a.Mb.GetOrAddBlob(blob));
	}

	EntityHandle CoreType(Asm a, string name)
	{
		if (a.Scope == CoreLib && types.TryGetValue((CoreLib, "System." + name), out var et))
			return MetadataTokens.TypeDefinitionHandle(et.Row);
		if (!a.TypeRefs.TryGetValue(CoreLib + "|System." + name, out var handle))
			a.TypeRefs[CoreLib + "|System." + name] = handle = a.Mb.AddTypeReference(AsmRef(a, CoreLib), a.Mb.GetOrAddString("System"), a.Mb.GetOrAddString(name));
		return handle;
	}

	void EmitScope(string scope, List<EType> list, string dir)
	{
		var a = new Asm { Scope = scope };
		var mb = a.Mb;
		string assemblyName = scope.Length == 0 ? "unknown" : scope;
		mb.AddModule(0, mb.GetOrAddString(assemblyName + ".dll"), mb.GetOrAddGuid(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(assemblyName)))), default, default);
		mb.AddAssembly(mb.GetOrAddString(assemblyName), versions.GetValueOrDefault(scope, new Version(0, 0, 0, 0)), default, default, 0, AssemblyHashAlgorithm.None);
		mb.AddTypeDefinition(default, default, mb.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

		// internal sealed class NativeAot.NativeCodeAttribute : Attribute { .ctor(string address, string detail) }
		mb.AddTypeDefinition(TypeAttributes.NotPublic | TypeAttributes.Sealed, mb.GetOrAddString("NativeAot"), mb.GetOrAddString("NativeCodeAttribute"),
			CoreType(a, "Attribute"), MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
		a.AttributeCtor = mb.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
			MethodImplAttributes.Runtime, mb.GetOrAddString(".ctor"), mb.GetOrAddBlob(new byte[] { 0x20, 2, 0x01, 0x0e, 0x0e }), -1, MetadataTokens.ParameterHandle(1));
		mb.AddParameter(ParameterAttributes.None, mb.GetOrAddString("address"), 1);
		mb.AddParameter(ParameterAttributes.None, mb.GetOrAddString("detail"), 2);

		foreach (var et in list)
			EmitType(et, a);

		foreach (var g in a.GenericParams.OrderBy(g => CodedIndex.TypeOrMethodDef(g.Owner)).ThenBy(g => g.Index))
			mb.AddGenericParameter(g.Owner, g.Flags, mb.GetOrAddString(g.Name), g.Index);

		var pe = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll | Characteristics.ExecutableImage), new MetadataRootBuilder(mb), new BlobBuilder());
		var image = new BlobBuilder();
		pe.Serialize(image);
		using var file = File.Create(Path.Combine(dir, assemblyName + ".dll"));
		image.WriteContentTo(file);
		Assemblies++;
		TypeCount += list.Count;
	}

	void EmitType(EType et, Asm a)
	{
		var mb = a.Mb;
		var self = MetadataTokens.TypeDefinitionHandle(et.Row);
		var fields = MetadataTokens.FieldDefinitionHandle(mb.GetRowCount(TableIndex.Field) + 1);
		var methods = MetadataTokens.MethodDefinitionHandle(mb.GetRowCount(TableIndex.MethodDef) + 1);
		var ns = et.Namespace.Length > 0 ? mb.GetOrAddString(et.Namespace) : default;
		var emitted = new HashSet<string>();
		var methodHandles = new Dictionary<int, MethodDefinitionHandle>();

		if (!et.HasDef)
		{
			mb.AddTypeDefinition(et.Enclosing == null ? TypeAttributes.Public : TypeAttributes.NestedPublic, ns, mb.GetOrAddString(et.Name), CoreType(a, "Object"), fields, methods);
			int tick = et.Name.LastIndexOf('`');
			if (tick > 0 && int.TryParse(et.Name[(tick + 1)..], out int arity))
				for (int i = 0; i < arity && i < 64; i++)
					a.GenericParams.Add((self, GenericParameterAttributes.None, "T" + i, i));
		}
		else
		{
			var td = et.Def.GetTypeDefinition(Reader);
			mb.AddTypeDefinition(td.Flags & ~(TypeAttributes.HasSecurity | TypeAttributes.RTSpecialName), ns, mb.GetOrAddString(et.Name),
				td.BaseType.IsNil ? default : TypeToken(td.BaseType, a), fields, methods);
			var interfaces = new List<EntityHandle>();
			foreach (var i in td.Interfaces)
				interfaces.Add(TypeToken(i, a));
			foreach (var i in interfaces.Distinct().OrderBy(CodedIndex.TypeDefOrRefOrSpec))
				mb.AddInterfaceImplementation(self, i);
			foreach (var g in td.GenericParameters)
			{
				var gp = g.GetGenericParameter(Reader);
				a.GenericParams.Add((self, gp.Flags, md.Str(gp.Name), gp.Number));
			}
			foreach (var fh in td.Fields)
			{
				var f = fh.GetField(Reader);
				var signature = new BlobBuilder();
				signature.WriteByte(0x06);
				EncodeType(signature, f.Signature.GetFieldSignature(Reader).Type, a);
				var flags = f.Flags & ~(FieldAttributes.HasFieldRVA | FieldAttributes.HasFieldMarshal | FieldAttributes.HasDefault);
				bool hasConstant = Constant(f.DefaultValue, out object value);
				flags = hasConstant ? flags | FieldAttributes.HasDefault : flags & ~FieldAttributes.Literal;
				var field = mb.AddFieldDefinition(flags, mb.GetOrAddString(md.Str(f.Name)), mb.GetOrAddBlob(signature));
				if (hasConstant)
					mb.AddConstant(field, value);
			}
			foreach (var mh in td.Methods)
			{
				var m = mh.GetMethod(Reader);
				string key = md.Str(m.Name) + "(" + md.Parameters(m.Signature) + ")";
				emitted.Add(key);
				var parameters = new List<(ParameterAttributes, string, int)>();
				foreach (var ph in m.Parameters)
				{
					var p = ph.GetParameter(Reader);
					parameters.Add((p.Flags & ~(ParameterAttributes.HasDefault | ParameterAttributes.HasFieldMarshal), md.Str(p.Name), p.Sequence));
				}
				var generics = new List<(GenericParameterAttributes, string, int)>();
				foreach (var g in m.GenericParameters)
				{
					var gp = g.GetGenericParameter(Reader);
					generics.Add((gp.Flags, md.Str(gp.Name), gp.Number));
				}
				const MethodAttributes Unsupported = MethodAttributes.PinvokeImpl | MethodAttributes.HasSecurity | MethodAttributes.RequireSecObject;
				methodHandles[((NF.Handle)mh).ToIntToken()] = AddMethod(a, et, md.Str(m.Name), m.Flags & ~Unsupported, m.ImplFlags, m.Signature, parameters, generics, key);
			}
		}

		// Methods the type's metadata does not list, known because their code is in the stack trace map.
		foreach (var b in et.Bodies)
		{
			string key = b.Name + "(" + md.Parameters(b.Signature) + ")";
			if (b.Signature.IsNil || !emitted.Add(key))
				continue;
			var sig = b.Signature.GetMethodSignature(Reader);
			var flags = MethodAttributes.Public | MethodAttributes.HideBySig | ((sig.CallingConvention & NF.SignatureCallingConvention.HasThis) == 0 ? MethodAttributes.Static : 0);
			if (b.Name is ".ctor" or ".cctor")
				flags |= MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;
			var generics = Enumerable.Range(0, sig.GenericParameterCount).Select(i => (GenericParameterAttributes.None, "T" + i, i)).ToList();
			AddMethod(a, et, b.Name, flags, MethodImplAttributes.IL, b.Signature, new(), generics, key);
		}

		if (et.HasDef)
		{
			var td = et.Def.GetTypeDefinition(Reader);
			bool first = true;
			foreach (var ph in td.Properties)
			{
				var p = ph.GetProperty(Reader);
				var psig = p.Signature.GetPropertySignature(Reader);
				var signature = new BlobBuilder();
				signature.WriteByte((byte)(0x08 | ((psig.CallingConvention & CallingConventions.HasThis) != 0 ? 0x20 : 0)));
				signature.WriteCompressedInteger(psig.Parameters.Count);
				EncodeType(signature, psig.Type, a);
				foreach (var parameter in psig.Parameters)
					EncodeType(signature, parameter, a);
				var property = mb.AddProperty(p.Flags & ~PropertyAttributes.HasDefault, mb.GetOrAddString(md.Str(p.Name)), mb.GetOrAddBlob(signature));
				if (first)
					mb.AddPropertyMap(self, property);
				first = false;
				foreach (var sh in p.MethodSemantics)
				{
					var semantics = sh.GetMethodSemantics(Reader);
					if (methodHandles.TryGetValue(((NF.Handle)semantics.Method).ToIntToken(), out var accessor))
						mb.AddMethodSemantics(property, (MethodSemanticsAttributes)(int)semantics.Attributes, accessor);
				}
			}
		}
		if (et.Enclosing != null)
			mb.AddNestedType(self, MetadataTokens.TypeDefinitionHandle(et.Enclosing.Row));
	}

	MethodDefinitionHandle AddMethod(Asm a, EType et, string name, MethodAttributes flags, MethodImplAttributes impl, NF.MethodSignatureHandle signatureHandle,
		List<(ParameterAttributes Flags, string Name, int Sequence)> parameters, List<(GenericParameterAttributes Flags, string Name, int Index)> generics, string key)
	{
		var mb = a.Mb;
		var sig = signatureHandle.GetMethodSignature(Reader);
		var blob = new BlobBuilder();
		blob.WriteByte((byte)(((int)sig.CallingConvention & 0x6f) | (sig.GenericParameterCount > 0 ? 0x10 : 0)));
		if (sig.GenericParameterCount > 0)
			blob.WriteCompressedInteger(sig.GenericParameterCount);
		blob.WriteCompressedInteger(sig.Parameters.Count);
		EncodeType(blob, sig.ReturnType, a);
		foreach (var p in sig.Parameters)
			EncodeType(blob, p, a);
		var method = mb.AddMethodDefinition(flags, impl, mb.GetOrAddString(name), mb.GetOrAddBlob(blob), -1, MetadataTokens.ParameterHandle(mb.GetRowCount(TableIndex.Param) + 1));
		foreach (var p in parameters.OrderBy(p => p.Sequence))
			mb.AddParameter(p.Flags, mb.GetOrAddString(p.Name), p.Sequence);
		foreach (var g in generics)
			a.GenericParams.Add((method, g.Flags, g.Name, g.Index));
		MethodCount++;
		bool located = false;
		foreach (var n in addresses[et.FullName + "::" + key])
		{
			var value = new BlobBuilder();
			value.WriteUInt16(1);
			value.WriteSerializedString($"0x{n.Rva:x}");
			value.WriteSerializedString(n.Source + (n.Type != et.FullName ? " " + n.Type : "") + (r.FunctionAt(n.Rva) is { } f ? $", {f.Size} bytes" : ""));
			value.WriteUInt16(0);
			mb.AddCustomAttribute(method, a.AttributeCtor, mb.GetOrAddBlob(value));
			located = true;
		}
		MethodsWithCode += located ? 1 : 0;
		return method;
	}

	bool Constant(NF.Handle h, out object value)
	{
		value = null;
		switch (h.HandleType)
		{
			case NF.HandleType.ConstantBooleanValue: value = h.ToConstantBooleanValueHandle(Reader).GetConstantBooleanValue(Reader).Value; return true;
			case NF.HandleType.ConstantCharValue: value = h.ToConstantCharValueHandle(Reader).GetConstantCharValue(Reader).Value; return true;
			case NF.HandleType.ConstantSByteValue: value = h.ToConstantSByteValueHandle(Reader).GetConstantSByteValue(Reader).Value; return true;
			case NF.HandleType.ConstantByteValue: value = h.ToConstantByteValueHandle(Reader).GetConstantByteValue(Reader).Value; return true;
			case NF.HandleType.ConstantInt16Value: value = h.ToConstantInt16ValueHandle(Reader).GetConstantInt16Value(Reader).Value; return true;
			case NF.HandleType.ConstantUInt16Value: value = h.ToConstantUInt16ValueHandle(Reader).GetConstantUInt16Value(Reader).Value; return true;
			case NF.HandleType.ConstantInt32Value: value = h.ToConstantInt32ValueHandle(Reader).GetConstantInt32Value(Reader).Value; return true;
			case NF.HandleType.ConstantUInt32Value: value = h.ToConstantUInt32ValueHandle(Reader).GetConstantUInt32Value(Reader).Value; return true;
			case NF.HandleType.ConstantInt64Value: value = h.ToConstantInt64ValueHandle(Reader).GetConstantInt64Value(Reader).Value; return true;
			case NF.HandleType.ConstantUInt64Value: value = h.ToConstantUInt64ValueHandle(Reader).GetConstantUInt64Value(Reader).Value; return true;
			case NF.HandleType.ConstantSingleValue: value = h.ToConstantSingleValueHandle(Reader).GetConstantSingleValue(Reader).Value; return true;
			case NF.HandleType.ConstantDoubleValue: value = h.ToConstantDoubleValueHandle(Reader).GetConstantDoubleValue(Reader).Value; return true;
			case NF.HandleType.ConstantStringValue: value = h.ToConstantStringValueHandle(Reader).GetConstantStringValue(Reader).Value; return true;
			case NF.HandleType.ConstantReferenceValue: return true;
			case NF.HandleType.ConstantEnumValue: return Constant(h.ToConstantEnumValueHandle(Reader).GetConstantEnumValue(Reader).Value, out value);
			default: return false;
		}
	}
}
