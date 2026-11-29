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

using System.IO;
using System.Threading.Tasks;

using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.ILSpyX;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests;

[TestFixture]
public class AssemblyListModuleResolutionTests
{
	[Test]
	public async Task PathLikeModuleNamesAreNotProbed()
	{
		string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
		string mainDirectory = Path.Combine(root, "main");
		Directory.CreateDirectory(mainDirectory);
		string mainFile = Path.Combine(mainDirectory, "main.dll");
		File.Copy(typeof(AssemblyListModuleResolutionTests).Assembly.Location, mainFile);
		string outsideModule = Path.Combine(root, "Canary.netmodule");
		File.Copy(typeof(AssemblyListModuleResolutionTests).Assembly.Location, outsideModule);

		try
		{
			var assemblyList = new AssemblyList();
			using var loadedAssembly = new LoadedAssembly(assemblyList, mainFile);
			// Resolver construction starts framework detection; finish it before cleanup can delete the file.
			await loadedAssembly.GetTargetFrameworkIdAsync();
			using var mainModule = new PEFile(mainFile);
			var resolver = loadedAssembly.GetAssemblyResolver(loadOnDemand: true);

			Assert.That(resolver.ResolveModule(mainModule, "../Canary.netmodule"), Is.Null);
			Assert.That(assemblyList.GetAssemblies(), Is.Empty);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}
}
