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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Threading;

using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.Decompiler.TypeSystem.Implementation;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.TypeSystem
{
	[TestFixture]
	public class ExplicitPropertyImplementationTests
	{
		[Test]
		public void ImplementationOfIndexerIsIndexer()
		{
			var assembly = new TestAssembly();
			var i = assembly.AddType("I", isInterface: true);
			assembly.AddDefaultMemberAttribute(i, "Item");
			var getItem = assembly.AddProperty("Item", "get_Item", parameterCount: 1);
			var getOther = assembly.AddProperty("Other", "get_Other", parameterCount: 1);
			assembly.AddType("C");
			assembly.Implement(assembly.AddProperty("I.Item", "I.get_Item", parameterCount: 1), getItem);
			assembly.Implement(assembly.AddProperty("I.Other", "I.get_Other", parameterCount: 1), getOther);

			var c = Load(assembly).MainModule.TopLevelTypeDefinitions.Single(t => t.Name == "C");
			Assert.That(c.Properties.Select(p => (p.Name, p.SymbolKind)),
				Is.EqualTo(new[] { ("I.Item", SymbolKind.Indexer), ("I.Other", SymbolKind.Property) }));
		}

		[Test]
		public void ImplementationOfUnresolvedIndexerIsIndexer()
		{
			var assembly = new TestAssembly();
			assembly.AddType("C");
			assembly.Implement(assembly.AddProperty("I.Item", "I.get_Item", parameterCount: 1),
				assembly.AddUnresolvedGetter("I", "get_Item", parameterCount: 1));
			assembly.Implement(assembly.AddProperty("I.Value", "I.get_Value"),
				assembly.AddUnresolvedGetter("I", "get_Value"));

			var c = Load(assembly).MainModule.TopLevelTypeDefinitions.Single(t => t.Name == "C");
			Assert.That(c.Properties.Select(p => (p.Name, p.SymbolKind)),
				Is.EqualTo(new[] { ("I.Item", SymbolKind.Indexer), ("I.Value", SymbolKind.Property) }));
		}

		[Test]
		public void ChainOfImplementationsNeedsNoStackPerProperty()
		{
			// One class per property: every getter implements the getter of the next class.
			const int length = 5000;
			var assembly = new TestAssembly();
			for (int i = 0; i < length; i++)
			{
				assembly.AddType("C" + i);
				var getter = assembly.AddProperty("I.P", "get_P");
				if (i < length - 1)
					assembly.Implement(getter, MetadataTokens.MethodDefinitionHandle(MetadataTokens.GetRowNumber(getter) + 1));
			}
			var compilation = Load(assembly);

			// A stack this small holds only a few hundred nested property constructors.
			SymbolKind[] kinds = null;
			Exception exception = null;
			var thread = new Thread(() => {
				try
				{
					kinds = compilation.MainModule.TopLevelTypeDefinitions
						.SelectMany(t => t.Properties).Select(p => p.SymbolKind).ToArray();
				}
				catch (Exception ex)
				{
					exception = ex;
				}
			}, maxStackSize: 256 * 1024);
			thread.Start();
			thread.Join();

			Assert.That(exception, Is.Null);
			Assert.That(kinds, Is.EqualTo(Enumerable.Repeat(SymbolKind.Property, length)));
		}

		static ICompilation Load(TestAssembly assembly)
		{
			return new SimpleCompilation(assembly.ToPEFile(), TypeSystemLoaderTests.Mscorlib);
		}

		/// <summary>
		/// Builds an assembly of types whose only members are int properties with a getter.
		/// </summary>
		sealed class TestAssembly
		{
			readonly MetadataBuilder metadata = new MetadataBuilder();
			TypeDefinitionHandle currentType;
			bool currentTypeHasProperties;

			public TestAssembly()
			{
				metadata.AddModule(0, metadata.GetOrAddString("test.dll"),
					metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
				metadata.AddAssembly(metadata.GetOrAddString("test"), new Version(1, 0, 0, 0),
					default, default, 0, AssemblyHashAlgorithm.None);
				metadata.AddTypeDefinition(default, default,
					metadata.GetOrAddString("<Module>"), baseType: default,
					fieldList: MetadataTokens.FieldDefinitionHandle(1), methodList: MetadataTokens.MethodDefinitionHandle(1));
			}

			/// <summary>
			/// Adds a type. The properties added after it belong to it.
			/// </summary>
			public TypeDefinitionHandle AddType(string name, bool isInterface = false)
			{
				var attributes = TypeAttributes.Public | TypeAttributes.Abstract;
				if (isInterface)
					attributes |= TypeAttributes.Interface;
				currentType = metadata.AddTypeDefinition(attributes, default, metadata.GetOrAddString(name), baseType: default,
					fieldList: MetadataTokens.FieldDefinitionHandle(1),
					methodList: MetadataTokens.MethodDefinitionHandle(metadata.GetRowCount(TableIndex.MethodDef) + 1));
				currentTypeHasProperties = false;
				return currentType;
			}

			/// <summary>
			/// Adds a property to the type added last.
			/// </summary>
			/// <returns>The getter of the property.</returns>
			public MethodDefinitionHandle AddProperty(string name, string getterName, int parameterCount = 0)
			{
				var getterSignature = new BlobBuilder();
				new BlobEncoder(getterSignature).MethodSignature(isInstanceMethod: true)
					.Parameters(parameterCount, returnType => returnType.Type().Int32(), parameters => AddInt32Parameters(parameters, parameterCount));
				var getter = metadata.AddMethodDefinition(
					MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Abstract | MethodAttributes.HideBySig
						| MethodAttributes.NewSlot | MethodAttributes.SpecialName,
					MethodImplAttributes.IL, metadata.GetOrAddString(getterName), metadata.GetOrAddBlob(getterSignature),
					bodyOffset: -1, parameterList: MetadataTokens.ParameterHandle(metadata.GetRowCount(TableIndex.Param) + 1));

				var propertySignature = new BlobBuilder();
				new BlobEncoder(propertySignature).PropertySignature(isInstanceProperty: true)
					.Parameters(parameterCount, returnType => returnType.Type().Int32(), parameters => AddInt32Parameters(parameters, parameterCount));
				var property = metadata.AddProperty(PropertyAttributes.None, metadata.GetOrAddString(name), metadata.GetOrAddBlob(propertySignature));
				if (!currentTypeHasProperties)
				{
					metadata.AddPropertyMap(currentType, property);
					currentTypeHasProperties = true;
				}
				metadata.AddMethodSemantics(property, MethodSemanticsAttributes.Getter, getter);
				return getter;
			}

			/// <summary>
			/// Adds a MethodImpl row to the type added last.
			/// </summary>
			public void Implement(MethodDefinitionHandle body, EntityHandle declaration)
			{
				metadata.AddMethodImplementation(currentType, body, declaration);
			}

			public void AddDefaultMemberAttribute(TypeDefinitionHandle type, string memberName)
			{
				var mscorlib = metadata.AddAssemblyReference(metadata.GetOrAddString("mscorlib"), new Version(4, 0, 0, 0),
					default, default, 0, default);
				var attributeType = metadata.AddTypeReference(mscorlib,
					metadata.GetOrAddString("System.Reflection"), metadata.GetOrAddString("DefaultMemberAttribute"));
				var signature = new BlobBuilder();
				new BlobEncoder(signature).MethodSignature(isInstanceMethod: true)
					.Parameters(1, returnType => returnType.Void(), parameters => parameters.AddParameter().Type().String());
				var constructor = metadata.AddMemberReference(attributeType,
					metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(signature));
				var value = new BlobBuilder();
				new BlobEncoder(value).CustomAttributeSignature(
					fixedArguments => fixedArguments.AddArgument().Scalar().Constant(memberName),
					namedArguments => namedArguments.Count(0));
				metadata.AddCustomAttribute(type, constructor, metadata.GetOrAddBlob(value));
			}

			/// <summary>
			/// Adds a reference to a getter of a type in an assembly that cannot be resolved.
			/// </summary>
			public MemberReferenceHandle AddUnresolvedGetter(string typeName, string getterName, int parameterCount = 0)
			{
				var missing = metadata.AddAssemblyReference(metadata.GetOrAddString("Missing"), new Version(1, 0, 0, 0),
					default, default, 0, default);
				var type = metadata.AddTypeReference(missing, default, metadata.GetOrAddString(typeName));
				var signature = new BlobBuilder();
				new BlobEncoder(signature).MethodSignature(isInstanceMethod: true)
					.Parameters(parameterCount, returnType => returnType.Type().Int32(), parameters => AddInt32Parameters(parameters, parameterCount));
				return metadata.AddMemberReference(type, metadata.GetOrAddString(getterName), metadata.GetOrAddBlob(signature));
			}

			static void AddInt32Parameters(ParametersEncoder parameters, int count)
			{
				for (int i = 0; i < count; i++)
					parameters.AddParameter().Type().Int32();
			}

			public PEFile ToPEFile()
			{
				var peBlob = new BlobBuilder();
				new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(),
					new MetadataRootBuilder(metadata), ilStream: new BlobBuilder()).Serialize(peBlob);
				return new PEFile("test.dll", new MemoryStream(peBlob.ToArray()));
			}
		}
	}
}
