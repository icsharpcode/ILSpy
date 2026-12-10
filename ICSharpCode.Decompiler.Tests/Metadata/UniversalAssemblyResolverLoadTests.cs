// Copyright (c) 2026 Christoph Wille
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

using ICSharpCode.Decompiler.Metadata;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.Metadata
{
	/// <summary>
	/// What the resolver does once it has found the file for a reference and that file turns
	/// out not to be a loadable module.
	/// </summary>
	[TestFixture]
	public class UniversalAssemblyResolverLoadTests
	{
		static readonly AssemblyNameReference reference
			= AssemblyNameReference.Parse("Foo, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");

		string tempDirectory;
		string referencePath;

		[SetUp]
		public void CreateUnloadableReference()
		{
			tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
			Directory.CreateDirectory(tempDirectory);
			referencePath = Path.Combine(tempDirectory, "Foo.dll");
			File.WriteAllText(referencePath, "This is not a PE image.");
		}

		[TearDown]
		public void DeleteUnloadableReference()
		{
			Directory.Delete(tempDirectory, recursive: true);
		}

		UniversalAssemblyResolver CreateResolver(bool throwOnError)
		{
			return new UniversalAssemblyResolver(Path.Combine(tempDirectory, "Main.dll"), throwOnError, ".NETCoreApp,Version=v10.0");
		}

		[Test]
		public void FailedLoadReleasesTheFile()
		{
			Assert.That(CreateResolver(throwOnError: false).Resolve(reference), Is.Null);

			// Exclusive access is refused for as long as the resolver's read handle is open.
			Assert.DoesNotThrow(() => new FileStream(referencePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
		}

		/// <summary>
		/// Stands in for a file that exists but cannot be used as a reference: a native PE image
		/// or single-file bundle host (no managed metadata), or a file the user may not read.
		/// </summary>
		sealed class ThrowingResolver(string mainAssemblyFileName, bool throwOnError, Exception exception)
			: UniversalAssemblyResolver(mainAssemblyFileName, throwOnError, ".NETCoreApp,Version=v10.0")
		{
			protected override MetadataFile LoadModuleFromFile(string fileName) => throw exception;
		}

		static readonly Exception[] unusableFileExceptions = {
			new MetadataFileNotSupportedException("PE file does not contain any managed metadata."),
			new UnauthorizedAccessException()
		};

		[TestCaseSource(nameof(unusableFileExceptions))]
		public void UnusableFileLeavesTheReferenceUnresolved(Exception exception)
		{
			var resolver = new ThrowingResolver(Path.Combine(tempDirectory, "Main.dll"), throwOnError: false, exception);

			Assert.That(resolver.Resolve(reference), Is.Null);
		}

		[TestCaseSource(nameof(unusableFileExceptions))]
		public void UnusableFileIsReportedAsResolutionError(Exception exception)
		{
			var resolver = new ThrowingResolver(Path.Combine(tempDirectory, "Main.dll"), throwOnError: true, exception);

			var error = Assert.Throws<ResolutionException>(() => resolver.Resolve(reference));
			Assert.That(error.InnerException, Is.SameAs(exception));
			Assert.That(error.ResolvedFullPath, Is.EqualTo(referencePath));
		}
	}
}
