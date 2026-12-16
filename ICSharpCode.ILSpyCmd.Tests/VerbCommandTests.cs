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

using System.IO;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using static ICSharpCode.ILSpyCmd.Tests.CliTestRunner;

namespace ICSharpCode.ILSpyCmd.Tests
{
	/// <summary>
	/// The grouped command line, "ilspycmd &lt;verb&gt; ...". Every verb is another spelling of a
	/// mode the verb-less command line already has, so the oracle for what a verb does is the
	/// verb-less spelling of the same request; what is specific to the verbs - which options
	/// each one accepts, and how a wrong one is answered - is asserted directly.
	/// </summary>
	[TestFixture]
	public class VerbCommandTests
	{
		static readonly string testAssemblyPath = typeof(VerbCommandTests).Assembly.Location;
		const string sampleType = "ICSharpCode.ILSpyCmd.Tests.MemberOptionSample";
		const string sampleInterface = "ICSharpCode.ILSpyCmd.Tests.ArgumentParsingSampleInterface";
		const string bamlResource = "ICSharpCode.ILSpyCmd.Tests.g.resources/mainwindow.baml";
		const string sumLoopId = "M:ICSharpCode.ILSpyCmd.Tests.ILAstSample.SumLoop(System.Int32)";

		string tempDirectory;

		[SetUp]
		public void SetUp()
		{
			tempDirectory = Path.Combine(Path.GetTempPath(), "ILSpyCmdVerbs_" + Path.GetRandomFileName());
			Directory.CreateDirectory(tempDirectory);
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(tempDirectory))
				Directory.Delete(tempDirectory, recursive: true);
		}

		// Placeholder in the test case rows for the assembly path, which is only known at run time.
		const string Asm = "{asm}";

		static string[] Expand(string[] args)
		{
			return args.Select(arg => arg.Replace(Asm, testAssemblyPath)).ToArray();
		}

		[TestCase(new[] { "decompile", Asm, "-t", sampleType }, new[] { Asm, "-t", sampleType }, TestName = "Decompile")]
		[TestCase(new[] { "decompile", "-m", "P:" + sampleType + ".Answer", Asm }, new[] { Asm, "-m", "P:" + sampleType + ".Answer" }, TestName = "DecompileMember")]
		[TestCase(new[] { "decompile", "il", Asm, "-t", sampleType }, new[] { Asm, "-il", "-t", sampleType }, TestName = "DecompileIL")]
		[TestCase(new[] { "decompile", "il", Asm, "--sequence-points", "-usepdb", "-t", sampleType }, new[] { Asm, "--il-sequence-points", "-usepdb", "-t", sampleType }, TestName = "DecompileILWithSequencePoints")]
		[TestCase(new[] { "decompile", "types", "list", Asm, "--kind", "i" }, new[] { Asm, "-l", "i" }, TestName = "DecompileTypesList")]
		[TestCase(new[] { "decompile", "resources", "list", Asm }, new[] { Asm, "--list-resources" }, TestName = "DecompileResourcesList")]
		[TestCase(new[] { "decompile", "resources", "extract", bamlResource, Asm }, new[] { Asm, "--resource", bamlResource }, TestName = "DecompileResourcesExtract")]
		[TestCase(new[] { "dump", "table", "TypeDef", Asm }, new[] { Asm, "--dump-table", "TypeDef" }, TestName = "DumpTable")]
		[TestCase(new[] { "dump", "table", "Property", Asm, "--json" }, new[] { Asm, "--dump-table", "Property", "--json" }, TestName = "DumpTableAsJson")]
		[TestCase(new[] { "dump", "pdb", Asm }, new[] { Asm, "--dump-pdb" }, TestName = "DumpPdb")]
		[TestCase(new[] { "dump", "pdb", Asm, "--json" }, new[] { Asm, "--dump-pdb", "--json" }, TestName = "DumpPdbAsJson")]
		[TestCase(new[] { "dump", "package", Asm, "-o", "." }, new[] { Asm, "-d", "-o", "." }, TestName = "DumpPackageOfAFileThatIsNoBundle")]
#if DEBUG
		[TestCase(new[] { "decompile", "ilast", Asm, "-m", sumLoopId }, new[] { Asm, "--ilast", "-m", sumLoopId }, TestName = "DecompileILAst")]
		[TestCase(new[] { "decompile", "ilast", Asm, "-m", sumLoopId, "--after-transform", "1" }, new[] { Asm, "-m", sumLoopId, "--after-transform", "1" }, TestName = "DecompileILAstAfterTransform")]
#endif
		public async Task VerbDoesWhatTheVerblessSpellingDoes(string[] verbArgs, string[] legacyArgs)
		{
			var legacy = await RunAsync(Expand(legacyArgs));
			var verb = await RunAsync(Expand(verbArgs));

			Assert.That(verb.Error, Is.EqualTo(legacy.Error));
			Assert.That(verb.ExitCode, Is.EqualTo(legacy.ExitCode));
			Assert.That(verb.Output, Is.EqualTo(legacy.Output));
			// an empty comparison would prove nothing
			Assert.That(legacy.Output + legacy.Error, Is.Not.Empty);
		}

		[Test]
		public async Task DecompileProjectWritesTheSameFilesAsTheProjectOption()
		{
			string verbDirectory = Path.Combine(tempDirectory, "verb");
			string legacyDirectory = Path.Combine(tempDirectory, "legacy");

			var legacy = await RunAsync(testAssemblyPath, "-p", "--nested-directories", "-o", legacyDirectory);
			var verb = await RunAsync("decompile", "project", testAssemblyPath, "--nested-directories", "-o", verbDirectory);

			Assert.That(verb.ExitCode, Is.EqualTo(legacy.ExitCode), verb.Error);
			Assert.That(RelativeFiles(verbDirectory), Is.EqualTo(RelativeFiles(legacyDirectory)));
			Assert.That(RelativeFiles(verbDirectory), Has.Some.EndsWith(".csproj"));
		}

		static string[] RelativeFiles(string directory)
		{
			return Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
				.Select(file => Path.GetRelativePath(directory, file))
				.Order()
				.ToArray();
		}

		[Test]
		public async Task DecompileProjectNeedsAnOutputDirectory()
		{
			var result = await RunAsync("decompile", "project", testAssemblyPath);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain("--outputdir"));
		}

		[Test]
		public async Task DumpPackageNeedsAnOutputDirectory()
		{
			var result = await RunAsync("dump", "package", testAssemblyPath);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain("--outputdir"));
		}

		[Test]
		public async Task PdbGenerateWritesIntoTheOutputDirectory()
		{
			var result = await RunAsync("pdb", "generate", testAssemblyPath, "-o", tempDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(File.Exists(Path.Combine(tempDirectory, Path.GetFileNameWithoutExtension(testAssemblyPath) + ".pdb")), Is.True);
		}

		[Test]
		public async Task DiagramCreateBindsItsFilterOptions()
		{
			var result = await RunAsync("diagram", "create", testAssemblyPath, "--json-only",
				"--include", @"ICSharpCode\.ILSpyCmd\.Tests\..+",
				"--exclude", ".+MemberOptionSample",
				"--report-excluded",
				"--strip-namespaces", "System.Collections", "--strip-namespaces", "System",
				"-o", tempDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(File.Exists(Path.Combine(tempDirectory, "model.json")), Is.True, "model.json");
			string report = Path.Combine(tempDirectory, "excluded types.txt");
			Assert.That(File.Exists(report), Is.True, report);
			Assert.That(File.ReadAllText(report), Does.Contain("MemberOptionSample"));
		}

		[Test]
		public async Task TypesListWithoutKindListsEveryKind()
		{
			var result = await RunAsync("decompile", "types", "list", testAssemblyPath);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(result.Output, Does.Contain("Class " + sampleType));
			Assert.That(result.Output, Does.Contain("Interface " + sampleInterface));
		}

		/// <summary>
		/// The output directory and the update check switch belong to every verb and are accepted
		/// on either side of it.
		/// </summary>
		[TestCase(new[] { "-o", "{temp}", "decompile", "il", Asm, "-t", sampleType }, sampleType + ".il", TestName = "OutputDirectoryBeforeTheVerb")]
		[TestCase(new[] { "decompile", "-o", "{temp}", "il", Asm, "-t", sampleType }, sampleType + ".il", TestName = "OutputDirectoryBetweenTheVerbs")]
		[TestCase(new[] { "decompile", "il", Asm, "-t", sampleType, "--outputdir", "{temp}", "--disable-updatecheck" }, sampleType + ".il", TestName = "OutputDirectoryAfterTheVerb")]
		public async Task GlobalOptionsAreAcceptedAroundTheVerb(string[] args, string expectedFile)
		{
			var result = await RunAsync(Expand(args).Select(arg => arg.Replace("{temp}", tempDirectory)).ToArray());

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(File.Exists(Path.Combine(tempDirectory, expectedFile)), Is.True);
		}

		[TestCase(new[] { "decompile", "--help" }, new[] { "--type", "--languageversion", "--outputdir", "project", "il", "types", "resources" }, new[] { "--sequence-points", "--dump-table", "--project" }, TestName = "DecompileHelp")]
		[TestCase(new[] { "decompile", "il", "-h" }, new[] { "--sequence-points", "--type", "--member", "--referencepath", "--outputdir" }, new[] { "--languageversion", "--no-dead-code", "--nested-directories" }, TestName = "DecompileILHelp")]
		[TestCase(new[] { "decompile", "project", "--help" }, new[] { "--nested-directories", "--languageversion" }, new[] { "--type", "--member" }, TestName = "DecompileProjectHelp")]
		[TestCase(new[] { "dump", "table", "--help" }, new[] { "--json", "--bundle-entry", "--outputdir" }, new[] { "--type", "--languageversion", "--referencepath" }, TestName = "DumpTableHelp")]
		[TestCase(new[] { "dump", "--help" }, new[] { "table", "pdb", "package" }, new[] { "--json", "--type" }, TestName = "DumpGroupHelp")]
		[TestCase(new[] { "diagram", "create", "--help" }, new[] { "--include", "--exclude", "--report-excluded", "--docs", "--strip-namespaces" }, new[] { "--json-only", "--generate-diagrammer", "--bundle-entry" }, TestName = "DiagramCreateHelp")]
		[TestCase(new[] { "--help" }, new[] { "decompile", "dump", "pdb", "diagram", "--generate-diagrammer", "--project" }, new[] { "--sequence-points" }, TestName = "RootHelp")]
		public async Task HelpListsTheOptionsOfTheVerbOnly(string[] args, string[] expected, string[] unexpected)
		{
			var result = await RunAsync(args);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			foreach (string name in expected)
				Assert.That(result.Output, Does.Contain(name));
			foreach (string name in unexpected)
				Assert.That(result.Output, Does.Not.Contain(name));
		}

		/// <summary>
		/// The usage line of a verb names the verbs first and the input files last; the input
		/// files of the commands above it are not part of what the user types.
		/// </summary>
		[Test]
		public async Task UsageLineOfAVerbStartsWithTheVerbs()
		{
			var result = await RunAsync("dump", "table", "--help");

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(result.Output, Does.Match(@"\S+ dump table <table> <Assembly file name\(s\)>"));
			Assert.That(result.Output, Does.Not.Match(@"<Assembly file name\(s\)>\S* dump"));
		}

		[TestCase(new[] { "dump", "table", "TypeDef", Asm, "-lv", "CSharp8_0" }, "-lv", TestName = "OptionOfAnotherVerb")]
		[TestCase(new[] { "decompile", "il", Asm, "--no-dead-code" }, "--no-dead-code", TestName = "DecompilerSettingOnTheILVerb")]
		[TestCase(new[] { "decompile", Asm, "-il" }, "-il", TestName = "ModeFlagOfTheVerblessFormOnAVerb")]
		[TestCase(new[] { "diagram", "create", Asm, "--generate-diagrammer-include", "x" }, "--generate-diagrammer-include", TestName = "VerblessOptionNameOnAVerb")]
		[TestCase(new[] { "decompile", "project", Asm, "-o", ".", "-t", sampleType }, "-t", TestName = "TypeSelectionOnTheProjectVerb")]
		[TestCase(new[] { "dump" }, "dump", TestName = "GroupWithoutAVerb")]
		[TestCase(new[] { "decompile", "types" }, "types", TestName = "NestedGroupWithoutAVerb")]
		[TestCase(new[] { "decompile" }, "Assembly file name", TestName = "VerbWithoutAnAssembly")]
		[TestCase(new[] { "dump", "table", "TypeDef" }, "Assembly file name", TestName = "VerbWithItsValueButWithoutAnAssembly")]
		[TestCase(new[] { "decompile", "il", "does-not-exist.dll" }, "does-not-exist.dll", TestName = "MissingInputFile")]
		[TestCase(new[] { "decompile", Asm, "-r", "no-such-reference-dir" }, "no-such-reference-dir", TestName = "MissingReferenceDirectory")]
		[TestCase(new[] { "dump", "pdb", Asm, "-usepdb=missing.pdb" }, "missing.pdb", TestName = "MissingPdbFile")]
		[TestCase(new[] { "decompile", "il", Asm, "-t", sampleType, "-m", "P:" + sampleType + ".Answer" }, "mutually exclusive", TestName = "TypeAndMemberTogether")]
		public async Task UsageMistakeOnAVerbExitsWithUsageError(string[] args, string token)
		{
			var result = await RunAsync(Expand(args));

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE), result.Error);
			Assert.That(result.Error, Does.Contain(token));
			Assert.That(result.Error, Does.Not.Contain("Exception"));
		}
	}
}
