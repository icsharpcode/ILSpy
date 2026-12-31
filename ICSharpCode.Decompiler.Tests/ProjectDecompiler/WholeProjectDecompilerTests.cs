// Copyright (c) 2025 Daniel Grunwald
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
using System.IO;
using System.Linq;
using System.Resources;
using System.Xml.Linq;

using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.CSharp.Transforms;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.ProjectDecompiler;

[TestFixture]
public sealed class WholeProjectDecompilerTests
{
	[TestCase("Box", "Box.cs")]
	[TestCase("Box`1", "Box.cs")]
	[TestCase("Pair`2", "Pair.cs")]
	public void GenericTypePathsMatchPdbDocumentNames(string typeName, string fileName)
	{
		Assert.That(WholeProjectDecompiler.GetProjectFileNameForType("Shapes", typeName, ".cs", true),
			Is.EqualTo(Path.Combine("Shapes", fileName)));
	}

	[Test]
	public void GenericAndNonGenericTypesShareProjectFile()
	{
		var compilation = CSharpCompilation.Create("Shapes",
			new[] { CSharpSyntaxTree.ParseText("namespace Shapes { class Box { } class Box<T> { } class Pair<T, U> { } }") },
			new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
		using MemoryStream assembly = new();
		var result = compilation.Emit(assembly);
		Assert.That(result.Success, Is.True, () => string.Join(Environment.NewLine, result.Diagnostics));
		assembly.Position = 0;
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.Settings.UseNestedDirectoriesForNamespaces = true;
		decompiler.DecompileProject(new PEFile("Shapes.dll", assembly), targetDirectory, new StringWriter());
		AssertDirectoryDoesntExist(targetDirectory);

		Assert.That(decompiler.Files.Keys, Does.Contain(Path.Combine(targetDirectory, "Shapes", "Box.cs")));
		Assert.That(decompiler.Files.Keys, Does.Contain(Path.Combine(targetDirectory, "Shapes", "Pair.cs")));
		Assert.That(decompiler.Files.Keys, Does.Not.Contain(Path.Combine(targetDirectory, "Shapes", "Box_1.cs")));
	}

	[Test]
	public void ResourceBacktickNamesRemainDistinctAndKeepLogicalNames()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null)) {
			CaptureResources = true
		};
		using var assembly = CreateAssemblyWithResources(
			("Test.resources", "data`1.txt"),
			("Test.resources", "data`2.txt"));
		decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, new StringWriter());
		AssertDirectoryDoesntExist(targetDirectory);

		Assert.That(decompiler.ResourceItems.Select(i => i.FileName), Is.EquivalentTo(new[] { "data.txt", "data_2.txt" }));
		Assert.That(decompiler.ResourceItems.Select(i => i.AdditionalProperties?["LogicalName"]),
			Is.EquivalentTo(new[] { "data`1.txt", "data`2.txt" }));
	}

	[TestCase("views/window%601.baml", "views/window`1.xaml")]
	public void WpfResourceKeepsBamlExtensionForHandler(string resourceName, string logicalName)
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null)) {
			CaptureResources = true
		};
		using var assembly = CreateAssemblyWithResources(("Test.g.resources", resourceName));
		decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, new StringWriter());
		AssertDirectoryDoesntExist(targetDirectory);

		Assert.That(decompiler.WrittenResources, Is.EqualTo(new[] { Path.Combine("views", "window.baml") }));
		var item = decompiler.ResourceItems.Single();
		Assert.That(item.ItemType, Is.EqualTo("Page"));
		Assert.That(item.FileName, Is.EqualTo(Path.Combine("views", "window.xaml")));
		Assert.That(item.AdditionalProperties?["LogicalName"], Is.EqualTo(logicalName));
	}

	[Test]
	public void LegacyTypePathMethodForwardsToProjectPathMethod()
	{
#pragma warning disable CS0618
		string path = WholeProjectDecompiler.GetFileNameForType("obj", "Example", ".cs", true);
#pragma warning restore CS0618
		Assert.That(path, Is.EqualTo(WholeProjectDecompiler.GetProjectFileNameForType("obj", "Example", ".cs", true)));
	}

	[Test]
	public void UseNestedDirectoriesForNamespacesTrueWorks()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.Settings.UseNestedDirectoriesForNamespaces = true;
		decompiler.DecompileProject(new PEFile("ICSharpCode.Decompiler.dll"), targetDirectory);
		AssertDirectoryDoesntExist(targetDirectory);

		string projectDecompilerDirectory = Path.Combine(targetDirectory, "ICSharpCode", "Decompiler", "CSharp", "ProjectDecompiler");
		string projectDecompilerFile = Path.Combine(projectDecompilerDirectory, $"{nameof(WholeProjectDecompiler)}.cs");

		using (Assert.EnterMultipleScope())
		{
			Assert.That(decompiler.Files.ContainsKey(projectDecompilerFile), Is.True);
			Assert.That(decompiler.Directories.Contains(projectDecompilerDirectory), Is.True);
		}
	}

	[Test]
	public void UseNestedDirectoriesForNamespacesFalseWorks()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.Settings.UseNestedDirectoriesForNamespaces = false;
		decompiler.DecompileProject(new PEFile("ICSharpCode.Decompiler.dll"), targetDirectory);
		AssertDirectoryDoesntExist(targetDirectory);

		string projectDecompilerDirectory = Path.Combine(targetDirectory, "ICSharpCode.Decompiler.CSharp.ProjectDecompiler");
		string projectDecompilerFile = Path.Combine(projectDecompilerDirectory, $"{nameof(WholeProjectDecompiler)}.cs");

		using (Assert.EnterMultipleScope())
		{
			Assert.That(decompiler.Files.ContainsKey(projectDecompilerFile), Is.True);
			Assert.That(decompiler.Directories.Contains(projectDecompilerDirectory), Is.True);
		}
	}

	/// <summary>
	/// Everything an export can fail at - decompiling a source file, creating one, the assembly-info
	/// file, a resource - is reported and skipped; the export itself always runs to completion, so a
	/// single unsupported member cannot cost the user the whole project (issue #3510).
	/// </summary>
	[Test]
	public void FailuresDoNotAbortTheExport()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.ConfigureDecompiler = d => d.AstTransforms.Add(new ThrowingAstTransform(nameof(WholeProjectDecompiler)));
		decompiler.FailResourceEnumeration = true;
		decompiler.FailFileCreationFor = new[] { nameof(TargetServices) + ".cs", "AssemblyInfo.cs" };

		StringWriter projectFileWriter = new();
		decompiler.DecompileProject(new PEFile("ICSharpCode.Decompiler.dll"), targetDirectory, projectFileWriter);
		AssertDirectoryDoesntExist(targetDirectory);

		string failedFile = Path.Combine(targetDirectory, "ICSharpCode.Decompiler.CSharp.ProjectDecompiler", $"{nameof(WholeProjectDecompiler)}.cs");
		using (Assert.EnterMultipleScope())
		{
			Assert.That(decompiler.Errors.Select(e => e.InnerException?.Message), Is.EquivalentTo(new[] {
				ThrowingAstTransform.Failure,
				TestFriendlyProjectDecompiler.ResourceFailure,
				TestFriendlyProjectDecompiler.FileCreationFailure + nameof(TargetServices) + ".cs",
				TestFriendlyProjectDecompiler.FileCreationFailure + "AssemblyInfo.cs",
			}));
			Assert.That(decompiler.Files[failedFile].ToString(), Does.Contain(ThrowingAstTransform.Failure),
				"the error text takes the place of the file's contents");
			Assert.That(decompiler.Files, Has.Count.GreaterThan(100), "all other files are still written");
			Assert.That(projectFileWriter.ToString(), Does.Contain("<Project"), "the project file is still written");
		}
	}

	/// <summary>
	/// A resource that cannot be written must cost that resource alone. Recovering around the
	/// enumeration cannot do this - an iterator is finished once it throws - so the export has to
	/// recover per resource, and this pins that.
	/// </summary>
	[Test]
	public void OneFailingResourceDoesNotDropTheOthers()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.FailResourceWriting = true;

		StringWriter projectFileWriter = new();
		// Two embedded .resources containers and nothing else, so both go through WriteResourceToFile
		// and the test never touches the disk. String entries keep each container in one piece.
		using var assembly = CreateAssemblyWithResources(() => "value", ("First.resources", "key"), ("Second.resources", "key"));
		decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, projectFileWriter);
		AssertDirectoryDoesntExist(targetDirectory);

		using (Assert.EnterMultipleScope())
		{
			Assert.That(decompiler.WrittenResources, Has.Count.EqualTo(2),
				"the resource after the failing one is still written");
			Assert.That(decompiler.Errors.Select(e => e.InnerException?.Message),
				Is.EqualTo(new[] { TestFriendlyProjectDecompiler.ResourceFailure }));
		}
	}

	/// <summary>
	/// WPF's build tasks key every Page and Resource item in "&lt;AssemblyName&gt;.g.resources" by its
	/// relative path, lower-cased and URI-escaped, so a folder named "My Folder" arrives as
	/// "my%20folder". The escapes have to be decoded before the name becomes a file name -
	/// treating them literally produces a directory called "my_20folder" (issue #3315). Only the
	/// WPF-generated containers are escaped; a percent sign in any other .resources file is part
	/// of the name.
	/// </summary>
	[Test]
	public void WpfResourceIdsAreUnescapedBeforeSanitizing()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.CaptureResources = true;

		using var assembly = CreateAssemblyWithResources(
			("Test.g.resources", "my%20folder/window.baml"),
			// satellite assemblies hold the localized pages in "<AssemblyName>.g.<culture>.resources"
			("Test.g.de-DE.resources", "my%20folder/other.baml"),
			("Test.resources", "100%25off/window.baml"));
		decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, new StringWriter());
		AssertDirectoryDoesntExist(targetDirectory);

		Assert.That(decompiler.WrittenResources, Is.EquivalentTo(new[] {
			Path.Combine("my_folder", "window.baml"),
			Path.Combine("my_folder", "other.baml"),
			// not a WPF container, so "%25" is three characters of the name and not an escaped '%'
			Path.Combine("100_25off", "window.baml"),
		}));
	}

	/// <summary>
	/// Sanitizing is not injective: invalid filename characters can produce the same output path,
	/// and an assembly can be crafted to aim any number of entries at one name.
	/// Colliding entries used to overwrite each other silently, costing the export their contents
	/// with nothing written to the error list. Each one now gets a file of its own; the item still
	/// carries the true name, so all of them survive a rebuild.
	/// </summary>
	[Test]
	public void ResourcesThatSanitizeToTheSameNameGetSeparateFiles()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.CaptureResources = true;

		using var assembly = CreateAssemblyWithResources(
			("Test.g.resources", "a%3Fb/logo.png"),
			("Test.g.resources", "a%2Ab/logo.png"),
			("Test.g.resources", "a%7Cb/logo.png"),
			// the same name in a second container is a different resource and needs its own file too
			("Test.g.de-DE.resources", "a%3Fb/logo.png"));
		decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, new StringWriter());
		AssertDirectoryDoesntExist(targetDirectory);

		// Entries come back in the order the .resources format stores them, not the order they were
		// written in, so which entry draws which suffix is not fixed - only that the four of them
		// occupy four files and keep their four names.
		using (Assert.EnterMultipleScope())
		{
			Assert.That(decompiler.WrittenResources, Is.EquivalentTo(new[] {
				Path.Combine("a_b", "logo.png"),
				Path.Combine("a_b", "logo_2.png"),
				Path.Combine("a_b", "logo_3.png"),
				Path.Combine("a_b", "logo_4.png"),
			}));
			Assert.That(decompiler.ResourceItems.Select(i => i.AdditionalProperties?["LogicalName"]),
				Is.EquivalentTo(new[] { "a?b/logo.png", "a*b/logo.png", "a|b/logo.png", "a?b/logo.png" }));
		}
	}

	[TestCase("Directory.Build.props")]
	[TestCase("directory.build.TARGETS")]
	[TestCase("Test.csproj.user")]
	[TestCase("Other.csproj")]
	[TestCase("Other.sln")]
	[TestCase("NuGet.config")]
	[TestCase("global.json")]
	[TestCase("obj/Test.csproj.x.props", "obj/Test.csproj.x.props.bin")]
	[TestCase("sub/Other.vbproj")]
	[TestCase("Directory.Build.props.", "Directory.Build.props.bin")]
	[TestCase("obj./project.assets.json", "obj/project.assets.json.bin")]
	[TestCase("Settings.json", "Settings.json")]
	[TestCase("objects/data.json", "objects/data.json")]
	[TestCase("HEAD")]
	[TestCase("head")]
	[TestCase("sub/.git/HEAD", "sub/git/HEAD.bin")]
	[TestCase("sub/.git", "sub/git")]
	[TestCase("config", "config")]
	[TestCase("objects/info/exclude", "objects/info/exclude")]
	[TestCase("HEAD.txt", "HEAD.txt")]
	[TestCase("Strings.resx", "Strings.resx")]
	[TestCase("OTEL_DIAGNOSTICS.json")]
	public void ResourcesDoNotGetNamesThatBuildToolsPickUp(string name, string? expected = null)
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.CaptureResources = true;

		using var assembly = CreateAssemblyWithResources(("Test.resources", name));
		decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, new StringWriter());
		AssertDirectoryDoesntExist(targetDirectory);

		var item = decompiler.ResourceItems.Single();
		using (Assert.EnterMultipleScope())
		{
			Assert.That(item.FileName, Is.EqualTo((expected ?? name + ".bin").Replace('/', Path.DirectorySeparatorChar)));
			Assert.That(item.AdditionalProperties?["LogicalName"], Is.EqualTo(name));
		}
	}

	[TestCase("Directory.Build.props", "Directory.Build.props.bin")]
	[TestCase("Directory.Build/props", "Directory.Build.props.bin")]
	[TestCase("Directory.Build\\props", "Directory.Build.props.bin")]
	[TestCase("Directory.Build.props/", "Directory.Build.props.bin")]
	[TestCase("Directory.Build.targets\\", "Directory.Build.targets.bin")]
	[TestCase("other.csproj/", "other.csproj.bin")]
	[TestCase("images/logo.png", "images.logo.png")]
	[TestCase("HEAD", "HEAD.bin")]
	[TestCase("HEAD/", "HEAD.bin")]
	[TestCase("OTEL_DIAGNOSTICS/json", "OTEL_DIAGNOSTICS.json.bin")]
	public void ManifestResourcesDoNotGetNamesThatBuildToolsPickUp(string name, string expected)
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		Directory.CreateDirectory(targetDirectory);
		try
		{
			TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
			decompiler.CaptureResources = true;
			using var assembly = CreateAssembly(new ResourceDescription(name,
				() => new MemoryStream(new byte[] { 1, 2, 3 }), isPublic: true));

			decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, new StringWriter());

			var item = decompiler.ResourceItems.Single();
			using (Assert.EnterMultipleScope())
			{
				Assert.That(item.FileName, Is.EqualTo(expected));
				Assert.That(item.AdditionalProperties?["LogicalName"], Is.EqualTo(name));
				Assert.That(File.Exists(Path.Combine(targetDirectory, expected)), Is.True);
			}
		}
		finally
		{
			Directory.Delete(targetDirectory, recursive: true);
		}
	}

	[TestCase("omni\u017Fharp.json")]
	[TestCase("global.j\u017Fon")]
	public void ManifestResourceUnicodeAliasesAreInert(string name)
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		Directory.CreateDirectory(targetDirectory);
		try
		{
			TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
			decompiler.CaptureResources = true;
			using var assembly = CreateAssembly(new ResourceDescription(name,
				() => new MemoryStream(new byte[] { 1, 2, 3 }), isPublic: true));

			decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, new StringWriter());

			var item = decompiler.ResourceItems.Single();
			using (Assert.EnterMultipleScope())
			{
				Assert.That(item.FileName, Does.EndWith(".bin"));
				Assert.That(item.AdditionalProperties?["LogicalName"], Is.EqualTo(name));
			}
		}
		finally
		{
			Directory.Delete(targetDirectory, recursive: true);
		}
	}

	/// <summary>
	/// The Csc task appends LogicalName to the compiler's "/resource:" switch. MSBuild quotes the
	/// value there, but not correctly for every value: an even run of backslashes before a double
	/// quote, a trailing backslash (on Unix, ToolTask turns the backslash MSBuild doubled into a
	/// slash) and line breaks in a response file all end the argument early, and the rest of the
	/// name is read as compiler options such as "/analyzer:", which loads a DLL the export has
	/// just written. What MSBuild hands the task, the unescaped metadata, must therefore hold none
	/// of them, in both project formats, for manifest resources and for entries of .resources
	/// containers. Every other name, double quotes and control characters included, must come
	/// back unchanged so the rebuilt assembly keeps its resource names.
	/// </summary>
	[TestCase(true)]
	[TestCase(false)]
	public void ResourceNamesCannotInjectCompilerOptions(bool sdkStyleProject)
	{
		string[] hostile = {
			"a \"b\\",
			" /analyzer:analyzer.dll /nowarn:q\\",
			"public /analyzer:analyzer.dll /nowarn:x\\\\",
			"a\\\\\" /analyzer:analyzer.dll /nowarn:\\\\\"b",
			"a x\n/analyzer:analyzer.dll\r\n/nowarn:",
		};
		string[] harmless = {
			"a \"b_",
			" /analyzer:analyzer.dll /nowarn:q_",
			"public /analyzer:analyzer.dll /nowarn:x\\_",
			"a\\\\\\\" /analyzer:analyzer.dll /nowarn:\\\\\\\"b",
			"a x_/analyzer:analyzer.dll__/nowarn:",
		};
		string[] ordinary = {
			"Test.Properties.Resources.resources", "Images\\logo 100%.png", "my folder/a,b.txt",
			"say \"hi\".txt", "one\\\"backslash", "tab\there\u0001"
		};

		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		Directory.CreateDirectory(targetDirectory);
		try
		{
			IProjectFileWriter writer = sdkStyleProject ? ProjectFileWriterSdkStyle.Default : ProjectFileWriterDefault.Instance;
			TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null), writer);
			decompiler.CaptureResources = true;
			using var assembly = CreateAssembly(hostile.Concat(ordinary)
				.Select(name => new ResourceDescription(name, () => new MemoryStream(new byte[] { 1, 2, 3 }), isPublic: true))
				.Append(ContainerResource("Container.resources", hostile.Concat(ordinary)))
				.ToArray());

			StringWriter projectFile = new();
			decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, projectFile);

			// metadata is an attribute in the SDK-style format and a child element in the other
			var logicalNames = XDocument.Parse(projectFile.ToString()).Descendants()
				.Where(e => e.Name.LocalName == "EmbeddedResource" && e.Attribute("Include") != null)
				.Select(e => e.Attribute("LogicalName")?.Value ?? e.Elements().Single(c => c.Name.LocalName == "LogicalName").Value)
				.Select(MSBuildEscaping.Unescape)
				.ToList();

			using (Assert.EnterMultipleScope())
			{
				Assert.That(logicalNames, Has.None.EndsWith("\\"));
				Assert.That(logicalNames, Has.None.Matches<string>(name => name.Contains('\r') || name.Contains('\n')));
				Assert.That(logicalNames, Is.EquivalentTo(harmless.Concat(harmless).Concat(ordinary).Concat(ordinary)));
			}
		}
		finally
		{
			Directory.Delete(targetDirectory, recursive: true);
		}
	}

	static ResourceDescription ContainerResource(string name, IEnumerable<string> entryNames)
	{
		MemoryStream contents = new();
		using (ResourceWriter writer = new(contents))
		{
			foreach (var entry in entryNames)
				writer.AddResource(entry, new MemoryStream(new byte[] { 1, 2, 3 }));
		}
		byte[] bytes = contents.ToArray();
		return new ResourceDescription(name, () => new MemoryStream(bytes), isPublic: true);
	}

	/// <summary>
	/// A rebuilt WPF project only resolves its own pack URIs when every entry of
	/// "&lt;AssemblyName&gt;.g.resources" comes back under the resource ID it had before. The file on
	/// disk cannot carry that ID - it is sanitized, and the ID is escaped - so each item pins it
	/// with a LogicalName holding the decoded name, which is what the WPF build tasks escape again.
	/// Entries no handler claimed have to be Resource items as well: as EmbeddedResource they would
	/// rebuild into a manifest resource of their own instead of landing in ".g.resources".
	/// </summary>
	[Test]
	public void WpfResourceEntriesCarryTheirOriginalResourceIdAsLogicalName()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		TestFriendlyProjectDecompiler decompiler = new(new UniversalAssemblyResolver(null, false, null));
		decompiler.CaptureResources = true;

		using var assembly = CreateAssemblyWithResources(
			("Test.g.resources", "my%20folder/window.baml"),
			("Test.g.resources", "resource%20test/logo.png"),
			("Test.resources", "plain%25folder/logo.png"));
		decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory, new StringWriter());
		AssertDirectoryDoesntExist(targetDirectory);

		Assert.That(decompiler.ResourceItems.Select(i => (i.ItemType, i.FileName, i.AdditionalProperties?["LogicalName"])),
			Is.EquivalentTo(new[] {
				// the build re-derives the .baml extension from the Page item type
				("Page", Path.Combine("my_folder", "window.xaml"), "my folder/window.xaml"),
				("Resource", Path.Combine("resource_test", "logo.png"), "resource test/logo.png"),
				// not a WPF container, so the name is neither escaped nor a Resource item
				("EmbeddedResource", Path.Combine("plain_25folder", "logo.png"), "plain%25folder/logo.png"),
			}));
	}

	/// <summary>
	/// A ".resources" entry of a WPF ".g.resources" container is a binary blob the WPF build
	/// stores byte for byte: a table converted to .resx XML would return to the container as XML
	/// in place of the blob, and the .resx file would stay in the SDK's **/*.resx glob, building
	/// a manifest resource the original assembly never had (issue #4439). The entry has to be
	/// exported raw, under a Resource item that pins the original ID.
	/// </summary>
	[TestCase("x%601.resources", "x`1.resources")]
	// A plain name goes down the same conversion path and loses its blob the same way; it only
	// needs no sanitizing, so the entry and the LogicalName agree.
	[TestCase("x.resources", "x.resources")]
	public void WpfContainerResourcesEntriesAreExportedRaw(string entryName, string entryId)
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		Directory.CreateDirectory(targetDirectory);
		try
		{
			WholeProjectDecompiler decompiler = new(new DecompilerSettings {
				UseSdkStyleProjectFormat = true,
			}, new UniversalAssemblyResolver(null, false, null), projectWriter: null,
				assemblyReferenceClassifier: null, debugInfoProvider: null);

			// The entry holds a valid binary .resources table, so on uncorrected code the export
			// decodes it and writes the .resx conversion in its place.
			byte[] table;
			using (var contents = new MemoryStream())
			{
				using (ResourceWriter writer = new(contents))
				{
					writer.AddResource("Message", "bonjour");
				}
				table = contents.ToArray();
			}
			using var assembly = CreateAssemblyWithResources(() => new MemoryStream(table),
				("Test.g.resources", entryName));
			decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory);

			string project = File.ReadAllText(Path.Combine(targetDirectory, "Test.csproj"));
			string rawPath = Path.Combine(targetDirectory, "x.resources");
			using (Assert.EnterMultipleScope())
			{
				Assert.That(File.Exists(Path.Combine(targetDirectory, "x.resx")), Is.False,
					"the container entry is not converted into a .resx file");
				Assert.That(File.Exists(rawPath), Is.True, "the entry is exported under its own file");
				Assert.That(File.Exists(rawPath) ? File.ReadAllBytes(rawPath) : null, Is.EqualTo(table),
					"the entry is written byte for byte");
				Assert.That(project, Does.Contain(@"<Resource Include=""x.resources"""),
					"the entry is referenced as a WPF Resource item, which the build embeds raw into the container");
				Assert.That(project, Does.Contain($@"LogicalName=""{entryId}"""),
					"the Resource item pins the original entry ID");
				Assert.That(project, Does.Not.Contain("EmbeddedResource"),
					"nothing includes the file as an EmbeddedResource, which would rebuild the entry a second time");
			}
		}
		finally
		{
			Directory.Delete(targetDirectory, recursive: true);
		}
	}

	/// <summary>
	/// The guard for the WPF container fix: a plain ".resources" manifest resource of a
	/// non-WPF assembly is a table of its own, and converting it to a readable .resx file is
	/// the established export behavior. Only entries inside a WPF container must stay raw.
	/// </summary>
	[Test]
	public void TopLevelResourcesTableStillConvertsToResx()
	{
		string targetDirectory = Path.Combine(Environment.CurrentDirectory, Path.GetRandomFileName());
		Directory.CreateDirectory(targetDirectory);
		try
		{
			WholeProjectDecompiler decompiler = new(new DecompilerSettings {
				UseSdkStyleProjectFormat = true,
			}, new UniversalAssemblyResolver(null, false, null), projectWriter: null,
				assemblyReferenceClassifier: null, debugInfoProvider: null);

			using var assembly = CreateAssemblyWithResources(() => "bonjour", ("Labels.resources", "Message"));
			decompiler.DecompileProject(new PEFile("Test.dll", assembly), targetDirectory);

			using (Assert.EnterMultipleScope())
			{
				Assert.That(File.Exists(Path.Combine(targetDirectory, "Labels.resx")), Is.True,
					"the decodable table is converted into a readable .resx file");
				Assert.That(File.Exists(Path.Combine(targetDirectory, "Labels.resx"))
					? File.ReadAllText(Path.Combine(targetDirectory, "Labels.resx")) : null,
					Does.Contain("bonjour"));
				Assert.That(File.Exists(Path.Combine(targetDirectory, "Labels.resources")), Is.False,
					"the binary form is replaced by its .resx conversion");
			}
		}
		finally
		{
			Directory.Delete(targetDirectory, recursive: true);
		}
	}

	/// <summary>
	/// Emits an assembly carrying one embedded .resources container per distinct container name in
	/// <paramref name="resources"/>, each holding the stream-valued entries named for it. Streams
	/// are what makes the export write the entries out as individual files.
	/// </summary>
	static Stream CreateAssemblyWithResources(params (string ContainerName, string EntryName)[] resources)
		=> CreateAssemblyWithResources(() => new MemoryStream(new byte[] { 1, 2, 3 }), resources);

	/// <summary>
	/// As above, with every entry holding a value of its own from <paramref name="entryValue"/>.
	/// A container with an entry that is not a stream is exported as a single file.
	/// </summary>
	static Stream CreateAssemblyWithResources(Func<object> entryValue, params (string ContainerName, string EntryName)[] resources)
	{
		var compilation = CSharpCompilation.Create("Test",
			new[] { CSharpSyntaxTree.ParseText("[assembly: System.Runtime.Versioning.TargetFramework(\".NETCoreApp,Version=v8.0\")] class C { }") },
			new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

		MemoryStream assembly = new();
		var result = compilation.Emit(assembly, manifestResources: resources.GroupBy(r => r.ContainerName).Select(container => {
			MemoryStream contents = new();
			using (ResourceWriter writer = new(contents))
			{
				foreach (var entry in container)
				{
					writer.AddResource(entry.EntryName, entryValue());
				}
			}
			byte[] bytes = contents.ToArray();
			return new ResourceDescription(container.Key, () => new MemoryStream(bytes), isPublic: true);
		}).ToArray());
		Assert.That(result.Success, Is.True, () => string.Join(Environment.NewLine, result.Diagnostics));
		assembly.Position = 0;
		return assembly;
	}

	static Stream CreateAssembly(params ResourceDescription[] manifestResources)
	{
		var compilation = CSharpCompilation.Create("Test",
			new[] { CSharpSyntaxTree.ParseText("[assembly: System.Runtime.Versioning.TargetFramework(\".NETCoreApp,Version=v8.0\")] class C { }") },
			new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

		MemoryStream assembly = new();
		var result = compilation.Emit(assembly, manifestResources: manifestResources);
		Assert.That(result.Success, Is.True, () => string.Join(Environment.NewLine, result.Diagnostics));
		assembly.Position = 0;
		return assembly;
	}

	sealed class ThrowingAstTransform(string typeName) : IAstTransform
	{
		public const string Failure = "Simulated AST transform failure";

		public void Run(AstNode rootNode, TransformContext context)
		{
			if (rootNode.Descendants.OfType<TypeDeclaration>().Any(td => td.Name == typeName))
				throw new InvalidOperationException(Failure);
		}
	}

	static void AssertDirectoryDoesntExist(string directory)
	{
		if (Directory.Exists(directory))
		{
			Directory.Delete(directory, recursive: true);
			Assert.Fail("Directory should not have been created.");
		}
	}

	sealed class TestFriendlyProjectDecompiler(IAssemblyResolver assemblyResolver, IProjectFileWriter? projectWriter = null)
		: WholeProjectDecompiler(new DecompilerSettings(), assemblyResolver, projectWriter, null, null)
	{
		public Dictionary<string, StringWriter> Files { get; } = [];
		public HashSet<string> Directories { get; } = [];
		public Action<CSharpDecompiler>? ConfigureDecompiler { get; set; }

		protected override CSharpDecompiler CreateDecompiler(DecompilerTypeSystem ts)
		{
			var decompiler = base.CreateDecompiler(ts);
			ConfigureDecompiler?.Invoke(decompiler);
			return decompiler;
		}

		protected override TextWriter CreateFile(string path)
		{
			if (FailFileCreationFor.Any(name => path.EndsWith(name, StringComparison.Ordinal)))
				throw new IOException(FileCreationFailure + Path.GetFileName(path));
			StringWriter writer = new();
			lock (Files)
			{
				Files[path] = writer;
			}
			return writer;
		}

		protected override void CreateDirectory(string path)
		{
			lock (Directories)
			{
				Directories.Add(path);
			}
		}

		protected override IEnumerable<ProjectItemInfo> WriteMiscellaneousFilesInProject(PEFile module) => [];

		public const string ResourceFailure = "Simulated resource failure";
		public const string FileCreationFailure = "Simulated file creation failure: ";

		public bool FailResourceEnumeration { get; set; }

		public bool FailResourceWriting { get; set; }

		public string[] FailFileCreationFor { get; set; } = Array.Empty<string>();

		public List<string> WrittenResources { get; } = [];

		public List<ProjectItemInfo> ResourceItems { get; } = [];

		// Resources are skipped unless a test asks for them, so the tests that only care about
		// source files neither touch the disk nor pay for decoding them.
		public bool CaptureResources { get; set; }

		protected override IEnumerable<ProjectItemInfo> WriteResourceFilesInProject(MetadataFile module)
		{
			if (FailResourceWriting || CaptureResources)
			{
				ResourceItems.AddRange(base.WriteResourceFilesInProject(module));
				return ResourceItems;
			}
			return FailResourceEnumeration
				? Enumerable.Range(0, 1).Select<int, ProjectItemInfo>(_ => throw new InvalidOperationException(ResourceFailure))
				: [];
		}

		// Fails on the first resource only, so the test can tell "recovered per resource" from
		// "gave up on the rest of them".
		protected override IEnumerable<ProjectItemInfo> WriteResourceToFile(string fileName, string resourceName, Stream entryStream)
		{
			if (FailResourceWriting && WrittenResources.Count == 0)
			{
				WrittenResources.Add(fileName);
				throw new InvalidOperationException(ResourceFailure);
			}
			WrittenResources.Add(fileName);
			// Stands in for the BAML resource-file handlers the real hosts plug in: a .baml entry
			// is decompiled into a .xaml file referenced by a <Page> item, and those handlers
			// attach no LogicalName. Everything else keeps the base class' behaviour of naming the
			// resource entry as it is stored in the assembly.
			return fileName.EndsWith(".baml", StringComparison.OrdinalIgnoreCase)
				? new[] { new ProjectItemInfo("Page", Path.ChangeExtension(fileName, ".xaml")) }
				: new[] { new ProjectItemInfo("EmbeddedResource", fileName).With("LogicalName", resourceName) };
		}
	}
}
