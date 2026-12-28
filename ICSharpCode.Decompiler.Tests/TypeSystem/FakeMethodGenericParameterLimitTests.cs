// Copyright (c) 2026 Siegfried Pammer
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
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.Decompiler.TypeSystem.Implementation;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.TypeSystem
{
	/// <summary>
	/// Checks bounds and error reporting for unresolved generic method references.
	/// </summary>
	[TestFixture]
	public class FakeMethodGenericParameterLimitTests
	{
		[Test]
		public void AcceptsGenericMethodWithMaximumTypeParameterCount()
		{
			using var assembly = BuildAssembly("FakeMethod");
			var compilation = new SimpleCompilation(assembly, MinimalCorlib.Instance);
			var method = ResolveMissingGenericMethod(compilation, ushort.MaxValue);

			Assert.That(method.TypeParameters.Count, Is.EqualTo(ushort.MaxValue));
		}

		[Test]
		public void TypeParametersAreCreatedOnFirstAccess()
		{
			using var assembly = BuildAssembly("FakeMethod");
			var compilation = new SimpleCompilation(assembly, MinimalCorlib.Instance);
			// Resolve once up front, so that one-time initialization is not counted below.
			ResolveMissingGenericMethod(compilation, 1);

			long before = GC.GetAllocatedBytesForCurrentThread();
			var method = ResolveMissingGenericMethod(compilation, ushort.MaxValue);
			long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

			// One type parameter object per claimed entry would take several megabytes.
			Assert.That(allocated, Is.LessThan(64 * 1024));
			Assert.That(method.TypeParameters.Count, Is.EqualTo(ushort.MaxValue));
		}

		[Test]
		public void TypeParameterUsedInTheSignatureIsTheOneInTheList()
		{
			using var assembly = BuildAssembly("FakeMethod");
			var compilation = new SimpleCompilation(assembly, MinimalCorlib.Instance);
			var method = ResolveMissingGenericMethod(compilation, ushort.MaxValue,
				returnType: DummyTypeParameter.GetMethodTypeParameter(40000));

			var typeParameter = method.TypeParameters[40000];
			Assert.That(typeParameter.Index, Is.EqualTo(40000));
			Assert.That(typeParameter.Owner, Is.SameAs(method));
			Assert.That(method.TypeParameters[40000], Is.SameAs(typeParameter));
			Assert.That(method.ReturnType, Is.SameAs(typeParameter));
			Assert.That(method.TypeParameters.Skip(39999).First().Index, Is.EqualTo(39999));
		}

		[TestCase(false)]
		[TestCase(true)]
		public void SpecializingDoesNotCreateTheTypeParameters(bool withMethodTypeArguments)
		{
			using var assembly = BuildAssembly("FakeMethod");
			var compilation = new SimpleCompilation(assembly, MinimalCorlib.Instance);
			var int32 = new[] { compilation.FindType(KnownTypeCode.Int32) };
			var substitution = new TypeParameterSubstitution(int32, withMethodTypeArguments ? int32 : null);
			// Specialize once up front, so that one-time initialization is not counted below.
			ResolveMissingGenericMethod(compilation, 1).Specialize(substitution);
			var method = ResolveMissingGenericMethod(compilation, ushort.MaxValue);

			long before = GC.GetAllocatedBytesForCurrentThread();
			var specialized = method.Specialize(substitution);
			long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

			Assert.That(specialized, Is.InstanceOf<SpecializedMethod>());
			// One type parameter object per entry would take several megabytes.
			Assert.That(allocated, Is.LessThan(64 * 1024));
			Assert.That(specialized.TypeParameters.Count, Is.EqualTo(ushort.MaxValue));
		}

		[Test]
		public void SpecializedMethodWithoutTypeArgumentsUsesItsOwnTypeParameters()
		{
			using var assembly = BuildAssembly("FakeMethod");
			var compilation = new SimpleCompilation(assembly, MinimalCorlib.Instance);
			var method = ResolveMissingGenericMethod(compilation, ushort.MaxValue,
				returnType: DummyTypeParameter.GetMethodTypeParameter(40000));

			var specialized = method.Specialize(
				new TypeParameterSubstitution(new[] { compilation.FindType(KnownTypeCode.Int32) }, null));

			var typeParameter = specialized.TypeParameters[40000];
			Assert.That(typeParameter.Index, Is.EqualTo(40000));
			Assert.That(typeParameter.Owner, Is.SameAs(specialized));
			Assert.That(typeParameter, Is.Not.SameAs(method.TypeParameters[40000]));
			Assert.That(specialized.TypeParameters[40000], Is.SameAs(typeParameter));
			Assert.That(specialized.TypeArguments[40000], Is.SameAs(typeParameter));
			Assert.That(specialized.ReturnType, Is.SameAs(typeParameter));
			Assert.That(typeParameter.TypeConstraints.Single().Type.IsKnownType(KnownTypeCode.Object), Is.True);
		}

		[Test]
		public void SpecializedMethodWithTypeArgumentsSubstitutesThem()
		{
			using var assembly = BuildAssembly("FakeMethod");
			var compilation = new SimpleCompilation(assembly, MinimalCorlib.Instance);
			var int32 = compilation.FindType(KnownTypeCode.Int32);
			var method = ResolveMissingGenericMethod(compilation, ushort.MaxValue,
				returnType: DummyTypeParameter.GetMethodTypeParameter(0));

			var specialized = method.Specialize(new TypeParameterSubstitution(null, new[] { int32 }));

			Assert.That(specialized.ReturnType, Is.SameAs(int32));
			Assert.That(specialized.TypeArguments, Is.EqualTo(new[] { int32 }));
			Assert.That(specialized.TypeParameters[40000].Index, Is.EqualTo(40000));
			Assert.That(specialized.TypeParameters[40000].Owner, Is.SameAs(specialized));
		}

		[TestCase(ushort.MaxValue + 1)]
		[TestCase(0x1fffffff)]
		public void RejectsGenericMethodWithMoreTypeParametersThanMetadataCanDeclare(int genericParameterCount)
		{
			using var assembly = BuildAssembly("FakeMethod");
			var compilation = new SimpleCompilation(assembly, MinimalCorlib.Instance);

			Assert.That(() => ResolveMissingGenericMethod(compilation, genericParameterCount), Throws.TypeOf<BadImageFormatException>());
		}

		[Test]
		public void OversizedAttributeConstructorProducesAnErrorAttribute()
		{
			using var assembly = BuildAssemblyWithOversizedAttributeConstructor();
			var compilation = new SimpleCompilation(assembly, MinimalCorlib.Instance);
			var attribute = compilation.MainModule.GetAssemblyAttributes().Single(a => a.AttributeType.Name == "FooAttribute");

			Assert.That(attribute.Constructor, Is.Null);
			Assert.That(attribute.HasDecodeErrors, Is.True);
			Assert.That(attribute.AttributeType.Name, Is.EqualTo("FooAttribute"));

			var field = compilation.MainModule.TopLevelTypeDefinitions.Single(t => t.Name == "C").Fields.Single();
			var knownAttribute = field.GetAttribute(KnownAttribute.FixedBuffer);

			Assert.That(knownAttribute, Is.Not.Null);
			Assert.That(knownAttribute.HasDecodeErrors, Is.True);
			Assert.That(knownAttribute.FixedArguments, Is.Empty);

			var resolver = new UniversalAssemblyResolver(assembly.FileName, false, assembly.Metadata.DetectTargetFrameworkId());
			var decompiler = new CSharpDecompiler(assembly, resolver, new DecompilerSettings());

			string output = decompiler.DecompileWholeModuleAsString();

			Assert.That(output, Does.Contain("[assembly: Foo(/*Could not decode attribute arguments.*/)]"));
			Assert.That(output, Does.Contain("[FixedBuffer(/*Could not decode attribute arguments.*/)]"));
		}

		static IMethod ResolveMissingGenericMethod(ICompilation compilation, int genericParameterCount, IType returnType = null)
		{
			var signature = new MethodSignature<IType>(
				new SignatureHeader(SignatureKind.Method, SignatureCallingConvention.Default, SignatureAttributes.Generic),
				returnType ?? compilation.FindType(KnownTypeCode.Void), requiredParameterCount: 0, genericParameterCount,
				ImmutableArray<IType>.Empty);
			return ((MetadataModule)compilation.MainModule).ResolveMethod(
				compilation.FindType(KnownTypeCode.Object), "NoSuchMethod", signature);
		}

		/// <summary>
		/// Builds an assembly containing only the required module type.
		/// </summary>
		static PEFile BuildAssembly(string name, Action<MetadataBuilder, AssemblyDefinitionHandle> addMetadata = null)
		{
			var metadata = new MetadataBuilder();
			metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"),
				metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
			var assembly = metadata.AddAssembly(metadata.GetOrAddString(name), new Version(1, 0, 0, 0),
				default, default, 0, AssemblyHashAlgorithm.None);
			metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"),
				baseType: default, fieldList: MetadataTokens.FieldDefinitionHandle(1),
				methodList: MetadataTokens.MethodDefinitionHandle(1));
			addMetadata?.Invoke(metadata, assembly);

			var peBlob = new BlobBuilder();
			new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(),
				new MetadataRootBuilder(metadata), ilStream: new BlobBuilder()).Serialize(peBlob);
			return new PEFile(name + ".dll", new MemoryStream(peBlob.ToArray()));
		}

		static PEFile BuildAssemblyWithOversizedAttributeConstructor()
		{
			return BuildAssembly("OversizedAttribute", (metadata, assembly) => {
				var mscorlib = metadata.AddAssemblyReference(metadata.GetOrAddString("mscorlib"),
					new Version(4, 0, 0, 0), default, default, 0, default);
				var attributeType = metadata.AddTypeReference(mscorlib,
					metadata.GetOrAddString("Example"), metadata.GetOrAddString("FooAttribute"));
				// A generic instance method signature without parameters that returns void
				// and claims one generic parameter more than metadata can declare.
				var signature = new BlobBuilder();
				signature.WriteByte(0x30);
				signature.WriteCompressedInteger(ushort.MaxValue + 1);
				signature.WriteByte(0);
				signature.WriteByte(0x01);
				var signatureBlob = metadata.GetOrAddBlob(signature);
				var constructor = metadata.AddMemberReference(attributeType,
					metadata.GetOrAddString(".ctor"), signatureBlob);
				var value = new BlobBuilder();
				value.WriteUInt16(1);
				value.WriteUInt16(0);
				var valueBlob = metadata.GetOrAddBlob(value);
				metadata.AddCustomAttribute(assembly, constructor, valueBlob);

				var fieldSignature = new BlobBuilder();
				fieldSignature.WriteByte(0x06);
				fieldSignature.WriteByte(0x08);
				var field = metadata.AddFieldDefinition(FieldAttributes.Public, metadata.GetOrAddString("f"),
					metadata.GetOrAddBlob(fieldSignature));
				metadata.AddTypeDefinition(TypeAttributes.Public, default, metadata.GetOrAddString("C"),
					metadata.AddTypeReference(mscorlib, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object")),
					fieldList: field, methodList: MetadataTokens.MethodDefinitionHandle(1));
				var fixedBufferType = metadata.AddTypeReference(mscorlib,
					metadata.GetOrAddString("System.Runtime.CompilerServices"), metadata.GetOrAddString("FixedBufferAttribute"));
				var fixedBufferConstructor = metadata.AddMemberReference(fixedBufferType,
					metadata.GetOrAddString(".ctor"), signatureBlob);
				metadata.AddCustomAttribute(field, fixedBufferConstructor, valueBlob);
			});
		}
	}
}
