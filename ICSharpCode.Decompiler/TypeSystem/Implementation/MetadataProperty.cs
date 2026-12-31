// Copyright (c) 2018 Daniel Grunwald
// 
// Permission is hereby granted, free of charge, to any person obtaining a copy of this
// software and associated documentation files (the "Software"), to deal in the Software
// without restriction, including without limitation the rights to use, copy, modify, merge,
// publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
// to whom the Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in all copies or
// substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
// INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
// PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
// FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

using ICSharpCode.Decompiler.Util;

namespace ICSharpCode.Decompiler.TypeSystem.Implementation
{
	sealed class MetadataProperty : IProperty
	{
		const Accessibility InvalidAccessibility = (Accessibility)0xff;

		readonly MetadataModule module;
		readonly PropertyDefinitionHandle handle;
		readonly IMethod getter;
		readonly IMethod setter;
		readonly string name;
		readonly SymbolKind symbolKind;

		// lazy-loaded:
		volatile Accessibility cachedAccessiblity = InvalidAccessibility;
		IParameter[] parameters;
		IType returnType;

		internal MetadataProperty(MetadataModule module, PropertyDefinitionHandle handle)
		{
			Debug.Assert(module != null);
			Debug.Assert(!handle.IsNil);
			this.module = module;
			this.handle = handle;

			var metadata = module.metadata;
			var prop = metadata.GetPropertyDefinition(handle);
			var accessors = prop.GetAccessors();
			getter = module.GetDefinition(accessors.Getter);
			setter = module.GetDefinition(accessors.Setter);
			name = metadata.GetString(prop.Name);
			if (DetermineIsIndexer(module, handle, DeclaringTypeDefinition))
			{
				symbolKind = SymbolKind.Indexer;
			}
			else if (name.IndexOf('.') >= 0 && ImplementsIndexer(AnyAccessor))
			{
				// explicit interface implementation
				symbolKind = SymbolKind.Indexer;
			}
			else
			{
				symbolKind = SymbolKind.Property;
			}
		}

		/// <summary>
		/// Gets whether a property is an indexer: it is the default member of its declaring type
		/// and has parameters.
		/// </summary>
		/// <remarks>
		/// This reads the metadata of the property and does not create a <see cref="MetadataProperty"/>
		/// for it, so the constructor can ask about another property without constructing it.
		/// </remarks>
		internal static bool DetermineIsIndexer(MetadataModule module, PropertyDefinitionHandle handle, ITypeDefinition declaringType)
		{
			string defaultMemberName = (declaringType as MetadataTypeDefinition)?.DefaultMemberName;
			if (defaultMemberName == null)
				return false;
			var metadata = module.metadata;
			var propertyDef = metadata.GetPropertyDefinition(handle);
			if (!metadata.StringComparer.Equals(propertyDef.Name, defaultMemberName))
				return false;
			try
			{
				var signature = propertyDef.DecodeSignature(module.TypeProvider, new GenericContext(declaringType.TypeParameters));
				return signature.ParameterTypes.Length > 0;
			}
			catch (BadImageFormatException)
			{
				return false;
			}
		}

		/// <summary>
		/// Gets whether the first property accessor that <paramref name="accessor"/> explicitly
		/// implements belongs to an indexer.
		/// </summary>
		/// <remarks>
		/// The implemented accessor answers for its property. <see cref="IMethod.AccessorOwner"/>
		/// of a metadata method would construct that property, and the MethodImpl table of a
		/// malformed assembly can lead from there back to the property under construction.
		/// </remarks>
		static bool ImplementsIndexer(IMethod accessor)
		{
			if (accessor == null)
				return false;
			foreach (var member in accessor.ExplicitlyImplementedInterfaceMembers)
			{
				if (member.MemberDefinition is MetadataMethod implementedAccessor)
				{
					if (implementedAccessor.IsAccessor)
						return implementedAccessor.IsIndexerAccessor;
				}
				else if (((IMethod)member).AccessorOwner is { } unresolvedOwner)
				{
					// The accessor of a property that could not be resolved; it holds its owner.
					return unresolvedOwner.SymbolKind == SymbolKind.Indexer;
				}
			}
			return false;
		}

		public override string ToString()
		{
			return $"{MetadataTokens.GetToken(handle):X8} {DeclaringType?.ReflectionName}.{Name}";
		}

		public EntityHandle MetadataToken => handle;
		public string Name => name;

		public bool CanGet => getter != null;
		public bool CanSet => setter != null;

		public IMethod Getter => getter;
		public IMethod Setter => setter;
		IMethod AnyAccessor => getter ?? setter;

		public bool IsIndexer => symbolKind == SymbolKind.Indexer;
		public SymbolKind SymbolKind => symbolKind;

		#region Signature (ReturnType + Parameters)
		public IReadOnlyList<IParameter> Parameters {
			get {
				var parameters = LazyInit.VolatileRead(ref this.parameters);
				if (parameters != null)
					return parameters;
				DecodeSignature();
				return LazyInit.VolatileRead(ref this.parameters);
			}
		}

		public IType ReturnType {
			get {
				var returnType = LazyInit.VolatileRead(ref this.returnType);
				if (returnType != null)
					return returnType;
				DecodeSignature();
				return LazyInit.VolatileRead(ref this.returnType);
			}
		}

		public bool ReturnTypeIsRefReadOnly {
			get {
				var propertyDef = module.metadata.GetPropertyDefinition(handle);
				return propertyDef.GetCustomAttributes().HasKnownAttribute(module.metadata, KnownAttribute.IsReadOnly);
			}
		}

		private void DecodeSignature()
		{
			var propertyDef = module.metadata.GetPropertyDefinition(handle);
			var genericContext = new GenericContext(DeclaringType.TypeParameters);
			IType returnType;
			IParameter[] parameters;
			try
			{
				module.ThrowIfSignatureTooLarge(propertyDef.Signature);
				var signature = propertyDef.DecodeSignature(module.TypeProvider, genericContext);
				var accessors = propertyDef.GetAccessors();
				var declTypeDef = this.DeclaringTypeDefinition;
				ParameterHandleCollection? parameterHandles;
				Nullability nullableContext;
				if (!accessors.Getter.IsNil)
				{
					var getter = module.metadata.GetMethodDefinition(accessors.Getter);
					parameterHandles = getter.GetParameters();
					nullableContext = getter.GetCustomAttributes().GetNullableContext(module.metadata)
						?? declTypeDef?.NullableContext ?? Nullability.Oblivious;
				}
				else if (!accessors.Setter.IsNil)
				{
					var setter = module.metadata.GetMethodDefinition(accessors.Setter);
					parameterHandles = setter.GetParameters();
					nullableContext = setter.GetCustomAttributes().GetNullableContext(module.metadata)
						?? declTypeDef?.NullableContext ?? Nullability.Oblivious;
				}
				else
				{
					parameterHandles = null;
					nullableContext = declTypeDef?.NullableContext ?? Nullability.Oblivious;
				}
				// We call OptionsForEntity() for the declaring type, not the property itself,
				// because the property's accessibilty isn't stored in metadata but computed.
				// Otherwise we'd get infinite recursion, because computing the accessibility
				// requires decoding the signature for the GetBaseMembers() call.
				// Roslyn uses the same workaround (see the NullableTypeDecoder.TransformType
				// call in PEPropertySymbol).
				var typeOptions = module.OptionsForEntity(declTypeDef);
				(returnType, parameters, _) = MetadataMethod.DecodeSignature(
					module, this, signature,
					parameterHandles, nullableContext, typeOptions,
					additionalReturnTypeAttributes: propertyDef.GetCustomAttributes());
			}
			catch (BadImageFormatException)
			{
				returnType = SpecialType.UnknownType;
				parameters = Empty<IParameter>.Array;
			}
			LazyInit.GetOrSet(ref this.returnType, returnType);
			LazyInit.GetOrSet(ref this.parameters, parameters);
		}
		#endregion

		public bool IsExplicitInterfaceImplementation => AnyAccessor?.IsExplicitInterfaceImplementation ?? false;
		public IEnumerable<IMember> ExplicitlyImplementedInterfaceMembers => GetInterfaceMembersFromAccessor(AnyAccessor);

		internal static IEnumerable<IMember> GetInterfaceMembersFromAccessor(IMethod method)
		{
			if (method == null)
				return EmptyList<IMember>.Instance;
			return method.ExplicitlyImplementedInterfaceMembers.Select(m => ((IMethod)m).AccessorOwner).Where(m => m != null);
		}

		public ITypeDefinition DeclaringTypeDefinition => AnyAccessor?.DeclaringTypeDefinition;
		public IType DeclaringType => AnyAccessor?.DeclaringType;
		IMember IMember.MemberDefinition => this;
		TypeParameterSubstitution IMember.Substitution => TypeParameterSubstitution.Identity;

		#region Attributes
		public IEnumerable<IAttribute> GetAttributes()
		{
			var b = new AttributeListBuilder(module);
			var metadata = module.metadata;
			var propertyDef = metadata.GetPropertyDefinition(handle);
			if (IsIndexer && Name != "Item" && !IsExplicitInterfaceImplementation)
			{
				b.Add(KnownAttribute.IndexerName, KnownTypeCode.String, Name);
			}

			// SpecialName
			if ((propertyDef.Attributes & (PropertyAttributes.SpecialName | PropertyAttributes.RTSpecialName)) == PropertyAttributes.SpecialName)
			{
				b.Add(KnownAttribute.SpecialName);
			}

			b.Add(propertyDef.GetCustomAttributes(), symbolKind);
			return b.Build();
		}

		public bool HasAttribute(KnownAttribute attribute)
		{
			if (!attribute.IsCustomAttribute())
			{
				return GetAttributes().Any(attr => attr.AttributeType.IsKnownType(attribute));
			}
			var b = new AttributeListBuilder(module);
			var metadata = module.metadata;
			var def = metadata.GetPropertyDefinition(handle);
			return b.HasAttribute(metadata, def.GetCustomAttributes(), attribute, symbolKind);
		}

		public IAttribute GetAttribute(KnownAttribute attribute)
		{
			if (!attribute.IsCustomAttribute())
			{
				return GetAttributes().FirstOrDefault(attr => attr.AttributeType.IsKnownType(attribute));
			}
			var b = new AttributeListBuilder(module);
			var metadata = module.metadata;
			var def = metadata.GetPropertyDefinition(handle);
			return b.GetAttribute(metadata, def.GetCustomAttributes(), attribute, symbolKind);
		}
		#endregion

		#region Accessibility
		public Accessibility Accessibility {
			get {
				var acc = cachedAccessiblity;
				if (acc == InvalidAccessibility)
					return cachedAccessiblity = ComputeAccessibility();
				else
					return acc;
			}
		}

		Accessibility ComputeAccessibility()
		{
			if (IsOverride && (getter == null || setter == null))
			{
				// Overrides may override only one of the accessors, hence calculating the accessibility from
				// the declared accessors is not sufficient. We need to "copy" accessibility from the baseMember.
				// Only non-overrides can provide inherited accessibility. Filter overrides before reading
				// their accessibility, which would start this same search recursively.
				var declaringTypeDef = this.DeclaringTypeDefinition;
				foreach (IType baseType in declaringTypeDef.GetNonInterfaceBaseTypes().Reverse())
				{
					if (baseType.GetDefinition() is { } baseTypeDefinition
						&& declaringTypeDef.Equals(baseTypeDefinition))
					{
						continue;
					}
					var baseProperties = baseType.GetProperties(
						p => p.Name == name && !p.IsOverride && p.Accessibility > Accessibility.Private,
						GetMemberOptions.IgnoreInheritedMembers);
					foreach (IProperty baseMember in baseProperties)
					{
						if (!SignatureComparer.Ordinal.Equals(this, baseMember))
							continue;
						// See https://github.com/icsharpcode/ILSpy/issues/2653
						// "protected internal" (ProtectedOrInternal) accessibility is "reduced"
						// to "protected" accessibility across assembly boundaries.
						if (baseMember.Accessibility == Accessibility.ProtectedOrInternal
							&& this.ParentModule?.MetadataFile != baseMember.ParentModule?.MetadataFile)
						{
							return Accessibility.Protected;
						}
						else
						{
							return baseMember.Accessibility;
						}
					}
				}
			}
			return AccessibilityExtensions.Union(
				this.Getter?.Accessibility ?? Accessibility.None,
				this.Setter?.Accessibility ?? Accessibility.None);
		}
		#endregion

		public bool IsStatic => AnyAccessor?.IsStatic ?? false;
		public bool IsAbstract => AnyAccessor?.IsAbstract ?? false;
		public bool IsSealed => AnyAccessor?.IsSealed ?? false;
		public bool IsVirtual => AnyAccessor?.IsVirtual ?? false;
		public bool IsOverride => AnyAccessor?.IsOverride ?? false;
		public bool IsOverridable => AnyAccessor?.IsOverridable ?? false;

		public IModule ParentModule => module;
		public ICompilation Compilation => module.Compilation;

		public string FullName => $"{DeclaringType?.FullName}.{Name}";
		public string ReflectionName => $"{DeclaringType?.ReflectionName}.{Name}";
		public string Namespace => DeclaringType?.Namespace ?? string.Empty;

		public override bool Equals(object obj)
		{
			if (obj is MetadataProperty p)
			{
				return handle == p.handle && module.MetadataFile == p.module.MetadataFile;
			}
			return false;
		}

		public override int GetHashCode()
		{
			return 0x32b6a76c ^ module.MetadataFile.GetHashCode() ^ handle.GetHashCode();
		}

		bool IMember.Equals(IMember obj, TypeVisitor typeNormalization)
		{
			return Equals(obj);
		}

		public IMember Specialize(TypeParameterSubstitution substitution)
		{
			return SpecializedProperty.Create(this, substitution);
		}
	}
}
