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
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;

using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.ProjectDecompiler;

[TestFixture]
public sealed class MSBuildEscapingTests
{
	/// <summary>
	/// A decompiled assembly names its own resources, and the exported project repeats those names
	/// in LogicalName metadata. MSBuild expands property references and property functions inside
	/// attribute values, so an unquoted name of the form "$([System.IO.File]::ReadAllText(...))" is
	/// evaluated as soon as the project is opened or built - by the person who decompiled the
	/// assembly because they did not trust it.
	/// </summary>
	[TestCase(true)]
	[TestCase(false)]
	public void ResourceNamesCannotSmuggleMSBuildSyntaxIntoTheProjectFile(bool sdkStyleProject)
	{
		const string hostile = "$([System.IO.File]::ReadAllText('x'));@(Y)";
		const string quoted = "%24%28[System.IO.File]::ReadAllText%28%27x%27%29%29%3B%40%28Y%29";

		IProjectFileWriter writer = sdkStyleProject ? ProjectFileWriterSdkStyle.Default : ProjectFileWriterDefault.Instance;
		StringWriter output = new();
		writer.Write(output, new ProjectInfo(), new[] {
			new ProjectItemInfo("EmbeddedResource", "logo.png").With("LogicalName", hostile),
			new ProjectItemInfo("Page", "view.xaml").With("LogicalName", hostile)
		}, new PEFile("ICSharpCode.Decompiler.dll"));

		using (Assert.EnterMultipleScope())
		{
			Assert.That(output.ToString(), Does.Contain(quoted));
			Assert.That(output.ToString(), Does.Not.Contain(hostile));
		}
	}

	/// <summary>
	/// The escape form is MSBuild's own, and covers exactly the characters MSBuild reads as syntax.
	/// Text without any of them has to come back untouched, or every ordinary name in an exported
	/// project would be rewritten.
	/// </summary>
	[TestCase("plain/name.png", ExpectedResult = "plain/name.png")]
	[TestCase("", ExpectedResult = "")]
	[TestCase("100%off", ExpectedResult = "100%25off")]
	[TestCase("%*?@$();'", ExpectedResult = "%25%2A%3F%40%24%28%29%3B%27")]
	[TestCase("a b/资源-[x]{y}.png", ExpectedResult = "a b/资源-[x]{y}.png")]
	public string QuotingCoversTheCharactersMSBuildReadsAsSyntax(string value)
	{
		return MSBuildEscaping.Escape(value);
	}

	/// <summary>
	/// Only what MSBuild cannot quote for a tool command line is replaced: a trailing backslash
	/// and line breaks. A double quote stays, and a run of n backslashes before one is written as
	/// 2n-1, which MSBuild's quoting turns into the 2n+1 the compiler reads back as n. A backslash
	/// anywhere else is ordinary and stays.
	/// </summary>
	[TestCase("a \"b\\", ExpectedResult = "a \"b_")]
	[TestCase("x\\\\", ExpectedResult = "x\\_")]
	[TestCase("a\\\"b", ExpectedResult = "a\\\"b")]
	[TestCase("a\\\\\"b", ExpectedResult = "a\\\\\\\"b")]
	[TestCase("a\\\\\\\"b\\c", ExpectedResult = "a\\\\\\\\\\\"b\\c")]
	[TestCase("a\r\n/analyzer:x.dll\t", ExpectedResult = "a__/analyzer:x.dll%09")]
	[TestCase("", ExpectedResult = "")]
	[TestCase("Images\\logo 100%.png", ExpectedResult = "Images\\logo 100%25.png")]
	public string ItemMetadataLosesWhatToolCommandLinesCannotQuote(string value)
	{
		return MSBuildEscaping.EscapeItemMetadata(value);
	}

	/// <summary>
	/// HintPath is item metadata as well: the Csc task appends it to "/reference:". It names a file
	/// that exists, so an offending character cannot be replaced. A reference whose file name holds
	/// a line break is written without a HintPath.
	/// </summary>
	[TestCase(true)]
	[TestCase(false)]
	public void ReferencedFileNamesCannotSmuggleCompilerOptionsIntoHintPath(bool sdkStyleProject)
	{
		IProjectFileWriter writer = sdkStyleProject ? ProjectFileWriterSdkStyle.Default : ProjectFileWriterDefault.Instance;

		string Export(string referencedFileName)
		{
			StringWriter output = new();
			string path = Path.Combine(Environment.CurrentDirectory, "lib", referencedFileName);
			using PEFile referenced = new(path, File.OpenRead("ICSharpCode.Decompiler.dll"), PEStreamOptions.PrefetchEntireImage);
			ProjectInfo project = new() {
				AssemblyResolver = new FixedResolver(referenced),
				AssemblyReferenceClassifier = new NoGacClassifier()
			};
			writer.Write(output, project, Array.Empty<ProjectItemInfo>(), new PEFile("ICSharpCode.Decompiler.dll"));
			return output.ToString();
		}

		string hostile = Export("x\n-analyzer:y.dll\n-nowarn:z.dll");
		using (Assert.EnterMultipleScope())
		{
			Assert.That(Export("Dep.dll"), Does.Contain("Dep.dll</HintPath>"));
			Assert.That(hostile, Does.Contain("<Reference Include="));
			Assert.That(hostile, Does.Not.Contain("HintPath"));
			Assert.That(hostile, Does.Not.Contain("-analyzer:"));
		}
	}

	/// <summary>
	/// A path keeps its HintPath unless it holds a line break, which ends the "/reference:"
	/// argument, or a character that makes .NET Framework MSBuild throw instead of leaving the
	/// reference unresolved. A colon, an asterisk and a question mark are ordinary in Unix names.
	/// </summary>
	[TestCase("lib/Dep.dll", ExpectedResult = "lib/Dep.dll")]
	[TestCase("C:\\Program Files\\Dep (x86)\\Dep.dll", ExpectedResult = "C:\\Program Files\\Dep %28x86%29\\Dep.dll")]
	[TestCase("Builds 12:11/Dep.dll", ExpectedResult = "Builds 12:11/Dep.dll")]
	[TestCase("lib/a*b?.dll", ExpectedResult = "lib/a%2Ab%3F.dll")]
	[TestCase("lib/x\n-analyzer.dll", ExpectedResult = null)]
	[TestCase("lib/a\"b.dll", ExpectedResult = null)]
	[TestCase("lib/a<b.dll", ExpectedResult = null)]
	[TestCase("lib/a>b.dll", ExpectedResult = null)]
	[TestCase("lib/a|b.dll", ExpectedResult = null)]
	public string HintPathIsOmittedForWhatBuildsCannotTake(string path)
	{
		return MSBuildEscaping.EscapeHintPath(path);
	}

	[Test]
	public void PathLikeAssemblyNamesBecomeSingleProjectName()
	{
		Assert.That(MSBuildEscaping.EscapeAssemblyName("../../tmp/evil"), Is.EqualTo("_._tmp_evil"));
	}

	[Test]
	public void EscapedValuesRoundTripThroughMSBuildEncoding()
	{
		const string value = "literal%$(HOME);@(Items)*?";
		Assert.That(MSBuildEscaping.Unescape(MSBuildEscaping.Escape(value)), Is.EqualTo(value));
	}

	sealed class ProjectInfo : IProjectInfoProvider
	{
		public IAssemblyResolver AssemblyResolver { get; init; } = new UniversalAssemblyResolver(null, false, null);
		public IAssemblyReferenceClassifier AssemblyReferenceClassifier { get; init; } = new AssemblyReferenceClassifier();
		public IDecompilerTypeSystem TypeSystem => null;
		public LanguageVersion LanguageVersion => LanguageVersion.CSharp1;
		public bool CheckForOverflowUnderflow => false;
		public Guid ProjectGuid { get; } = Guid.NewGuid();
		public string TargetDirectory => Environment.CurrentDirectory;
		public string StrongNameKeyFile => null;
	}

	/// <summary>Resolves every reference to the same module.</summary>
	sealed class FixedResolver(MetadataFile file) : IAssemblyResolver
	{
		public MetadataFile Resolve(IAssemblyReference reference) => file;
		public MetadataFile ResolveModule(MetadataFile mainModule, string moduleName) => null;
		public Task<MetadataFile> ResolveAsync(IAssemblyReference reference) => Task.FromResult(file);
		public Task<MetadataFile> ResolveModuleAsync(MetadataFile mainModule, string moduleName) => Task.FromResult<MetadataFile>(null);
		public IDisposable BeginSnapshot() => null;
	}

	sealed class NoGacClassifier : AssemblyReferenceClassifier
	{
		public override bool IsGacAssembly(IAssemblyReference reference) => false;
	}
}
