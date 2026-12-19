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
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Threading.Tasks;

using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.Tests.Helpers;
using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.Decompiler.TypeSystem.Implementation;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.TypeSystem
{
	/// <summary>
	/// A reference to a method of a generic type whose assembly is missing still names the type
	/// arguments and gives the signature in terms of the type parameters, so the method's types
	/// are known exactly. The type arguments here are type parameters of the caller at a
	/// different index, which shows up any confusion between the two sets of type parameters.
	/// </summary>
	[TestFixture]
	public sealed class UnresolvedMethodReferenceTests : IDisposable
	{
		const string MainIL = @"
.assembly extern System.Runtime
{
  .ver 8:0:0:0
}
.assembly extern Missing { }
.assembly Main { }

.class public auto ansi beforefieldinit Caller`2<class A, valuetype .ctor ([System.Runtime]System.ValueType) B>
       extends [System.Runtime]System.Object
{
  .method public hidebysig static void SecondTypeParameter(valuetype [Missing]One`1<!B> o) cil managed
  {
    .locals init (!B V_0)
    ldarga.s o
    call instance !0 valuetype [Missing]One`1<!B>::Get()
    stloc.0
    ldloc.0
    ldloc.0
    call void [Missing]Sink::Use<!B>(!!0, !!0)
    ret
  }
  .method public hidebysig static void SwappedTypeParameters(valuetype [Missing]Two`2<!B, !A> o) cil managed
  {
    .locals init (!B V_0)
    ldarga.s o
    call instance !0 valuetype [Missing]Two`2<!B, !A>::get_First()
    stloc.0
    ldloc.0
    ldloc.0
    call void [Missing]Sink::Use<!B>(!!0, !!0)
    ret
  }
  .method public hidebysig static void MethodTypeParameter<T>(valuetype [Missing]One`1<!!T> o) cil managed
  {
    ldarga.s o
    ldc.i4.0
    call instance !0 valuetype [Missing]One`1<!!T>::Convert<int32>(!!0)
    pop
    ret
  }
}
";

		string directory;
		PEFile module;

		[OneTimeSetUp]
		public async Task SetUp()
		{
			directory = Path.Combine(Path.GetTempPath(), "ILSpy-UnresolvedMethodReference-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(directory);
			string sourceFile = Path.Combine(directory, "Main.il");
			File.WriteAllText(sourceFile, MainIL);
			module = new PEFile(await Tester.AssembleIL(sourceFile, AssemblerOptions.Library).ConfigureAwait(false));
		}

		public void Dispose()
		{
			module?.Dispose();
			Tester.RepeatOnIOError(() => Directory.Delete(directory, recursive: true));
		}

		DecompilerTypeSystem CreateTypeSystem() => new DecompilerTypeSystem(module, new NothingResolver());

		/// <summary>Resolves the reference to the named method in the context of the method that calls it.</summary>
		IMethod Resolve(string caller, string name)
		{
			var typeSystem = CreateTypeSystem();
			var context = typeSystem.MainModule.TypeDefinitions.SelectMany(t => t.Methods).Single(m => m.Name == caller);
			var genericContext = new GenericContext(
				context.DeclaringTypeDefinition.TypeParameters, context.TypeParameters);
			var metadata = module.Metadata;
			if (name == "Convert")
			{
				return Enumerable.Range(1, metadata.GetTableRowCount(TableIndex.MethodSpec))
					.Select(row => typeSystem.MainModule.ResolveMethod(
						MetadataTokens.MethodSpecificationHandle(row), genericContext))
					.Single(m => m.Name == name);
			}
			var reference = metadata.MemberReferences.Single(
				h => metadata.GetString(metadata.GetMemberReference(h).Name) == name);
			return typeSystem.MainModule.ResolveMethod(reference, genericContext);
		}

		[Test]
		public void TypeArgumentAtAnotherIndexIsKept()
		{
			var method = Resolve("SecondTypeParameter", "Get");

			Assert.That(method.ReturnType.ReflectionName, Is.EqualTo("`1"));
			Assert.That(method.DeclaringType.ReflectionName, Is.EqualTo("One`1[[`1]]"));
		}

		[Test]
		public void SwappedTypeArgumentsAreNotSwappedBack()
		{
			var method = Resolve("SwappedTypeParameters", "get_First");

			Assert.That(method.ReturnType.ReflectionName, Is.EqualTo("`1"));
			Assert.That(method.DeclaringType.ReflectionName, Is.EqualTo("Two`2[[`1],[`0]]"));
			Assert.That(method.AccessorOwner.ReturnType.ReflectionName, Is.EqualTo("`1"));
			Assert.That(method.AccessorOwner.DeclaringType.ReflectionName, Is.EqualTo("Two`2[[`1],[`0]]"));
		}

		[Test]
		public void MethodTypeArgumentDoesNotReplaceTypeParameterOfTheCaller()
		{
			var method = Resolve("MethodTypeParameter", "Convert");

			Assert.That(method.ReturnType.ReflectionName, Is.EqualTo("``0"));
			Assert.That(method.DeclaringType.ReflectionName, Is.EqualTo("One`1[[``0]]"));
			Assert.That(method.Parameters.Single().Type.ReflectionName, Is.EqualTo("System.Int32"));
		}

		[Test]
		public void SignatureInTermsOfTheTypeArgumentsIsKept()
		{
			var typeSystem = CreateTypeSystem();
			var caller = typeSystem.MainModule.TypeDefinitions.Single(t => t.Name == "Caller");
			var typeArgument = caller.TypeParameters[1];
			var declaringType = new ParameterizedType(new UnknownType("", "One", 1), new[] { typeArgument });

			var method = typeSystem.MainModule.ResolveMethod(declaringType, "Get",
				new MethodSignature<IType>(
					new SignatureHeader(SignatureKind.Method, SignatureCallingConvention.Default, SignatureAttributes.Instance),
					returnType: typeArgument,
					requiredParameterCount: 0,
					genericParameterCount: 0,
					parameterTypes: ImmutableArray<IType>.Empty));

			Assert.That(method.ReturnType, Is.EqualTo(typeArgument));
			Assert.That(method.DeclaringType, Is.EqualTo(declaringType));
		}

		[Test]
		public void CallersDecompileWithoutErrors()
		{
			var decompiler = new CSharpDecompiler(CreateTypeSystem(), new DecompilerSettings());

			string code = decompiler.DecompileWholeModuleAsString();

			Assert.That(code, Does.Contain("B val = o.Get();"));
			Assert.That(code, Does.Contain("B first = o.First;"));
		}

		class NothingResolver : IAssemblyResolver
		{
			/// <inheritdoc/>
			public IDisposable BeginSnapshot() => null;
			public MetadataFile Resolve(IAssemblyReference reference) => null;
			public MetadataFile ResolveModule(MetadataFile mainModule, string moduleName) => null;
			public Task<MetadataFile> ResolveAsync(IAssemblyReference reference) => Task.FromResult<MetadataFile>(null);
			public Task<MetadataFile> ResolveModuleAsync(MetadataFile mainModule, string moduleName) => Task.FromResult<MetadataFile>(null);
		}
	}
}
