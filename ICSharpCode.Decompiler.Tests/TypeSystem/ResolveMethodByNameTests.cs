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

using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;

using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.Decompiler.TypeSystem.Implementation;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.TypeSystem
{
	public class GenericWithConstructors<T>
	{
		public static readonly object Marker;

		static GenericWithConstructors()
		{
			Marker = new object();
		}

		public GenericWithConstructors(T value)
		{
		}

		public T Value => default;

		public T Echo(T value) => value;

		public T Echo(T value, int count) => value;
	}

	[TestFixture]
	public class ResolveMethodByNameTests
	{
		ICompilation compilation;
		MetadataModule module;
		ParameterizedType genericOfInt;
		IType int32;
		IType @void;

		[OneTimeSetUp]
		public void FixtureSetUp()
		{
			compilation = new SimpleCompilation(TypeSystemLoaderTests.TestAssembly, TypeSystemLoaderTests.Mscorlib);
			module = (MetadataModule)compilation.MainModule;
			var definition = compilation.FindType(typeof(GenericWithConstructors<>)).GetDefinition();
			Assert.That(definition, Is.Not.Null);
			int32 = compilation.FindType(KnownTypeCode.Int32);
			@void = compilation.FindType(KnownTypeCode.Void);
			genericOfInt = new ParameterizedType(definition, [int32]);
		}

		static MethodSignature<IType> Signature(bool isInstance, IType returnType, params IType[] parameterTypes)
		{
			var header = new SignatureHeader(SignatureKind.Method, SignatureCallingConvention.Default,
				isInstance ? SignatureAttributes.Instance : SignatureAttributes.None);
			return new MethodSignature<IType>(header, returnType,
				parameterTypes.Length, 0, parameterTypes.ToImmutableArray());
		}

		[Test]
		public void StaticConstructorOfParameterizedType()
		{
			var cctor = module.ResolveMethod(genericOfInt, ".cctor", Signature(isInstance: false, @void));

			Assert.That(cctor.MetadataToken.IsNil, Is.False);
			Assert.That(cctor.IsConstructor && cctor.IsStatic);
			Assert.That(cctor.DeclaringType, Is.EqualTo(genericOfInt));
		}

		[Test]
		public void InstanceConstructorOfParameterizedType()
		{
			var ctor = module.ResolveMethod(genericOfInt, ".ctor", Signature(isInstance: true, @void, int32));

			Assert.That(ctor.MetadataToken.IsNil, Is.False);
			Assert.That(ctor.IsConstructor && !ctor.IsStatic);
			Assert.That(ctor.DeclaringType, Is.EqualTo(genericOfInt));
			Assert.That(ctor.Parameters[0].Type, Is.EqualTo(int32));
		}

		[Test]
		public void MethodOfParameterizedType()
		{
			var method = module.ResolveMethod(genericOfInt, "Echo", Signature(isInstance: true, int32, int32));

			Assert.That(method.MetadataToken.IsNil, Is.False);
			Assert.That(method.DeclaringType, Is.EqualTo(genericOfInt));
			Assert.That(method.ReturnType, Is.EqualTo(int32));
			Assert.That(method.Parameters.Select(p => p.Type), Is.EqualTo(new[] { int32 }));
		}

		[Test]
		public void AccessorOfParameterizedType()
		{
			var getter = module.ResolveMethod(genericOfInt, "get_Value", Signature(isInstance: true, int32));

			Assert.That(getter.MetadataToken.IsNil, Is.False);
			Assert.That(getter.IsAccessor);
			Assert.That(getter.DeclaringType, Is.EqualTo(genericOfInt));
			Assert.That(getter.ReturnType, Is.EqualTo(int32));
		}
	}
}
