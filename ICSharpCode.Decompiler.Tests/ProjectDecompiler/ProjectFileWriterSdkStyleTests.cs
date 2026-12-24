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

using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.ProjectDecompiler;

[TestFixture]
public sealed class ProjectFileWriterSdkStyleTests
{
	/// <summary>
	/// Everything the export wrote to disk has to be reachable from the project file, or the
	/// exported project cannot rebuild. XAML recovered from BAML is the case that hurts: it lands
	/// in "Page" items, and a WPF project without them compiles no XAML at all.
	/// </summary>
	[Test]
	public void ItemTypesOtherThanEmbeddedResourceAreListed()
	{
		ProjectItemInfo[] files = [
			new ProjectItemInfo("Page", "Themes/Generic.xaml")
				.With("Generator", "MSBuild:Compile")
				.With("SubType", "Designer"),
			new ProjectItemInfo("Compile", "Program.cs"),
		];

		string project = WriteProjectFile(files);

		using (Assert.EnterMultipleScope())
		{
			Assert.That(project, Does.Contain(@"<Page Include=""Themes/Generic.xaml"" Generator=""MSBuild:Compile"" SubType=""Designer"" />"),
				"the XAML file is a project item, metadata included");
			Assert.That(project, Does.Contain(@"<Page Remove=""Themes/Generic.xaml"" />"),
				"the SDK's own **/*.xaml glob would otherwise make the explicit item a duplicate");
			Assert.That(project.IndexOf(@"<Page Remove", StringComparison.Ordinal),
				Is.LessThan(project.IndexOf(@"<Page Include", StringComparison.Ordinal)),
				"the remove has to precede the include, or it takes the include with it");
			Assert.That(project, Does.Not.Contain("Program.cs"),
				"source files come in through the SDK's default Compile glob");
		}
	}

	/// <summary>
	/// The SDK's default "**/*.resx" glob claims every converted .resx file, so its item carries
	/// nothing the build could not derive from the path - except the LogicalName, the only place
	/// the original resource name survives once the file name no longer maps back to it (the
	/// designer resources of a generic form, a sanitized name). Skipping the item with the glob
	/// drops that name (issue #4438), and including the item without removing the globbed copy
	/// first duplicates the item so the project does not build at all (NETSDK1022). Files with
	/// any other extension the glob does not claim, so they keep their items as they are.
	/// </summary>
	[Test]
	public void ConvertedResxItemsKeepTheirLogicalName()
	{
		ProjectItemInfo[] files = [
			new ProjectItemInfo("EmbeddedResource", "Ns.Form1.resx").With("LogicalName", "Ns.Form1`1.resources"),
			new ProjectItemInfo("EmbeddedResource", "a_b.resx").With("LogicalName", "a+b.resources"),
			// the converter always emits a lower-case extension, but hosts can write their own
			// items and the glob is compared case-insensitively against them
			new ProjectItemInfo("EmbeddedResource", "Weird.ResX").With("LogicalName", "w.resources"),
			new ProjectItemInfo("EmbeddedResource", "images/logo.png").With("LogicalName", "images/logo.png"),
		];

		string project = WriteProjectFile(files);

		using (Assert.EnterMultipleScope())
		{
			Assert.That(project, Does.Contain(@"<EmbeddedResource Include=""Ns.Form1.resx"" LogicalName=""Ns.Form1`1.resources"" />"),
				"the .resx item is listed with the original resource name as LogicalName");
			Assert.That(project, Does.Contain(@"<EmbeddedResource Remove=""Ns.Form1.resx"" />"),
				"the SDK's own **/*.resx glob would otherwise make the explicit item a duplicate");
			Assert.That(project.IndexOf(@"<EmbeddedResource Remove=""Ns.Form1.resx""", StringComparison.Ordinal),
				Is.LessThan(project.IndexOf(@"<EmbeddedResource Include=""Ns.Form1.resx""", StringComparison.Ordinal)),
				"the remove has to precede the include, or it takes the include with it");
			Assert.That(project, Does.Contain(@"<EmbeddedResource Include=""a_b.resx"" LogicalName=""a+b.resources"" />"),
				"a sanitized file name pins its original name the same way");
			Assert.That(project, Does.Contain(@"<EmbeddedResource Remove=""Weird.ResX"" />"),
				"the glob matches the extension case-insensitively");
			Assert.That(project, Does.Contain(@"<EmbeddedResource Include=""Weird.ResX"" LogicalName=""w.resources"" />"));
			Assert.That(project, Does.Contain(@"<EmbeddedResource Include=""images/logo.png"" LogicalName=""images/logo.png"" />"),
				"files the glob does not claim keep their items unchanged");
			Assert.That(project, Does.Not.Contain(@"<EmbeddedResource Remove=""images/logo.png"""),
				"files the glob does not claim need no removal");
		}
	}

	static string WriteProjectFile(ProjectItemInfo[] files)
	{
		StringWriter output = new();
		ProjectFileWriterSdkStyle.Default.Write(output, new TestProjectInfoProvider(), files,
			new PEFile("ICSharpCode.Decompiler.dll"));
		return output.ToString();
	}

	sealed class TestProjectInfoProvider : IProjectInfoProvider
	{
		public IAssemblyResolver AssemblyResolver { get; } = new UniversalAssemblyResolver(null, false, null);
		public IAssemblyReferenceClassifier AssemblyReferenceClassifier { get; } = new AssemblyReferenceClassifier();
		public IDecompilerTypeSystem TypeSystem => null;
		public LanguageVersion LanguageVersion => LanguageVersion.Latest;
		public bool CheckForOverflowUnderflow => false;
		public Guid ProjectGuid { get; } = Guid.NewGuid();
		public string TargetDirectory { get; } = Environment.CurrentDirectory;
		public string StrongNameKeyFile => null;
	}
}
