// Copyright (c) 2026 Vadim Lazuk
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
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Threading;

using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.Metadata
{
	[TestFixture]
	public class ModuleHeaderEscapingTests
	{
		static PEFile BuildAssembly(string moduleName)
		{
			var metadata = new MetadataBuilder();
			metadata.AddModule(0, metadata.GetOrAddString(moduleName),
				metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
			metadata.AddAssembly(metadata.GetOrAddString("Test"), new Version(1, 0, 0, 0),
				default, default, 0, AssemblyHashAlgorithm.None);
			metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"),
				baseType: default, fieldList: MetadataTokens.FieldDefinitionHandle(1),
				methodList: MetadataTokens.MethodDefinitionHandle(1));

			var peBlob = new BlobBuilder();
			new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(),
				new MetadataRootBuilder(metadata), ilStream: new BlobBuilder()).Serialize(peBlob);
			return new PEFile(moduleName, new MemoryStream(peBlob.ToArray()));
		}

		static string DisassembleModuleHeader(PEFile peFile)
		{
			var writer = new StringWriter();
			using var output = new PlainTextOutput(writer);
			var disassembler = new ReflectionDisassembler(output, CancellationToken.None);
			disassembler.WriteModuleHeader(peFile, skipMVID: true);
			return writer.ToString();
		}

		[Test]
		public void ModuleNameThatIsNotAnILIdentifierIsQuoted()
		{
			string il = DisassembleModuleHeader(BuildAssembly("my-lib.dll"));
			StringAssert.Contains(".module 'my-lib.dll'", il);
		}

		[Test]
		public void ModuleNameLineBreakIsEscaped()
		{
			string il = DisassembleModuleHeader(BuildAssembly("Lib.dll\n.mresource public 'x' { }"));
			StringAssert.Contains(".module 'Lib.dll\\n.mresource public \\'x\\' { }'", il);
		}
	}
}
