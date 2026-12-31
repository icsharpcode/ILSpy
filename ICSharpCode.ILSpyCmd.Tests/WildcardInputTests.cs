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
using System.Threading.Tasks;

using NUnit.Framework;

using static ICSharpCode.ILSpyCmd.Tests.CliTestRunner;

namespace ICSharpCode.ILSpyCmd.Tests
{
	/// <summary>
	/// Wildcard patterns in the input file arguments are expanded by ilspycmd itself, because
	/// cmd.exe and PowerShell leave them to the program.
	/// </summary>
	[TestFixture]
	public class WildcardInputTests
	{
		static readonly string testAssemblyPath = typeof(WildcardInputTests).Assembly.Location;
		const string sampleType = "ICSharpCode.ILSpyCmd.Tests.MemberOptionSample";

		string tempDirectory;
		string outputDirectory;

		[SetUp]
		public void SetUp()
		{
			tempDirectory = Path.Combine(Path.GetTempPath(), "ILSpyCmdWildcard_" + Path.GetRandomFileName());
			Directory.CreateDirectory(tempDirectory);
			outputDirectory = Path.Combine(tempDirectory, "out");
			// Control characters in file names are only escaped for a terminal.
			ILSpyCmdProgram.TerminalOverride = true;
		}

		[TearDown]
		public void TearDown()
		{
			ILSpyCmdProgram.TerminalOverride = null;
			if (Directory.Exists(tempDirectory))
				Directory.Delete(tempDirectory, recursive: true);
		}

		string AddAssembly(string relativePath)
		{
			string path = InTemp(relativePath);
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.Copy(testAssemblyPath, path);
			return path;
		}

		string InTemp(string relativePath) => Path.Combine(tempDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));

		static int CountOccurrences(string text, string value) => text.Split(value).Length - 1;

		[Test]
		public async Task PatternListsEveryMatch()
		{
			AddAssembly("in/a.dll");
			AddAssembly("in/b.dll");
			File.WriteAllText(InTemp("in/a.pdb"), "not a module");
			File.WriteAllText(InTemp("in/notes.txt"), "not a module");

			var result = await RunAsync(InTemp("in/*"), "-l", "c");

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(CountOccurrences(result.Output, "Class " + sampleType + Environment.NewLine), Is.EqualTo(2));
		}

		[Test]
		public async Task PatternForPdbFilesFindsThem()
		{
			AddAssembly("in/sub/a.dll");
			File.Copy(Path.ChangeExtension(typeof(ILSpyCmdProgram).Assembly.Location, ".pdb"), InTemp("in/sub/a.pdb"));

			var result = await RunAsync(InTemp("in/**/*.pdb"), "--dump-table", "Document");

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(result.Output, Does.Contain("IlspyCmdProgram.cs"));
		}

		[Test]
		public async Task DoubleStarFindsAssembliesInSubdirectories()
		{
			AddAssembly("in/a.dll");
			AddAssembly("in/sub/deeper/b.dll");

			var result = await RunAsync(InTemp("in/**/*.dll"), "-l", "c", "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(File.Exists(Path.Combine(outputDirectory, "a.list.txt")));
			Assert.That(File.Exists(Path.Combine(outputDirectory, "b.list.txt")));
		}

		[Test]
		public async Task PatternWithOneMatchBehavesLikeThatFile()
		{
			// One input decides how -p names the project: the project file goes straight into
			// the output directory, with no solution around it.
			AddAssembly("in/single.dll");

			var result = await RunAsync(InTemp("in/*.dll"), "-p", "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(File.Exists(Path.Combine(outputDirectory, "single.csproj")));
			Assert.That(Directory.GetFiles(outputDirectory, "*.sln"), Is.Empty);
		}

		[Test]
		public async Task PatternWithoutMatchIsReportedAsUsageError()
		{
			AddAssembly("in/a.dll");

			var result = await RunAsync(InTemp("in/a.dll"), InTemp("in/nomatch*.dll"), "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(InTemp("in/nomatch*.dll")));
			Assert.That(result.Error, Does.Not.Contain("Exception"));
			Assert.That(Directory.Exists(outputDirectory), Is.False, "nothing may be written when a pattern fails");
		}

		[Test]
		public async Task PatternThatIsNotExpandedIsReportedAsUsageError()
		{
			var result = await RunAsync(InTemp("in/*/../*.dll"));

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(InTemp("in/*/../*.dll")));
			Assert.That(result.Error, Does.Contain("'..'"));
			Assert.That(result.Error, Does.Not.Contain("Exception"));
		}

		[Test]
		public async Task OptionValueWithWildcardIsNotExpanded()
		{
			// The tests run in the output directory, which contains files "*.dll" would match.
			Assert.That(Directory.GetFiles(Environment.CurrentDirectory, "*.dll"), Is.Not.Empty);

			var result = await RunAsync(testAssemblyPath, "--resource", "*.dll");

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_DATAERR));
			Assert.That(result.Error, Does.Contain("Resource '*.dll' not found."));
		}

		[Test]
		public async Task InputsThatMapToTheSameOutputFileFailBeforeAnythingIsWritten()
		{
			string first = AddAssembly("in/x/lib.dll");
			string second = AddAssembly("in/y/lib.dll");

			var result = await RunAsync(InTemp("in/*/lib.dll"), "-il", "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(first));
			Assert.That(result.Error, Does.Contain(second));
			Assert.That(result.Error, Does.Contain(Path.Combine(outputDirectory, "lib.il")));
			Assert.That(Directory.Exists(outputDirectory), Is.False);
		}

		[Test]
		public async Task InputsThatMapToTheSameProjectDirectoryFailBeforeAnythingIsWritten()
		{
			string first = AddAssembly("in/x/lib.dll");
			string second = AddAssembly("in/y/lib.dll");

			var result = await RunAsync(InTemp("in/**/*.dll"), "-p", "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(first));
			Assert.That(result.Error, Does.Contain(second));
			Assert.That(Directory.GetFiles(outputDirectory, "*", SearchOption.AllDirectories), Is.Empty);
		}

		[Test]
		public async Task InputsWithDifferentNamesDoNotCollide()
		{
			AddAssembly("in/x/a.dll");
			AddAssembly("in/y/b.dll");

			var result = await RunAsync(InTemp("in/*/*.dll"), "-l", "c", "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(Directory.GetFiles(outputDirectory).Select(Path.GetFileName), Is.EquivalentTo(new[] { "a.list.txt", "b.list.txt" }));
		}

		[Test]
		public async Task ExceedingTheMatchCapFailsTheWholeCommand()
		{
			AddAssembly("in/real.dll");
			for (int i = 0; i < 1000; i++)
				File.WriteAllText(InTemp($"in/{i}.dll"), "");

			var result = await RunAsync(InTemp("in/*.dll"), "-l", "c", "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(InTemp("in/*.dll")));
			Assert.That(result.Error, Does.Contain("1000"));
			Assert.That(Directory.Exists(outputDirectory), Is.False);
		}

		[Test]
		[Platform(Exclude = "Win", Reason = "the working directory of a process cannot be deleted on Windows")]
		public async Task AbsoluteInputIsProcessedWhenTheWorkingDirectoryNoLongerExists()
		{
			string input = AddAssembly("in/a.dll");
			string originalDirectory = Environment.CurrentDirectory;
			string deletedDirectory = InTemp("deleted");
			Directory.CreateDirectory(deletedDirectory);
			try
			{
				Environment.CurrentDirectory = deletedDirectory;
				Directory.Delete(deletedDirectory);

				var result = await RunAsync(input, "-l", "c");

				Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
				Assert.That(result.Output, Does.Contain("Class " + sampleType));
			}
			finally
			{
				Environment.CurrentDirectory = originalDirectory;
			}
		}

		[Test]
		[Platform(Exclude = "Win", Reason = "a file name cannot contain a control character on Windows")]
		public async Task MatchedFileNameWithControlCharacterIsPrintedEscaped()
		{
			AddAssembly("in/x/ev\u001b[31mil.dll");
			AddAssembly("in/y/ev\u001b[31mil.dll");

			var result = await RunAsync(InTemp("in/*/*.dll"), "-il", "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(@"ev\u001b[31mil.dll"));
			Assert.That(result.Error.Contains('\u001b'), Is.False, "the escape character must not reach the terminal");
		}

		[Test]
		[Platform(Exclude = "Win", Reason = "a file name cannot contain a control character on Windows")]
		public async Task MatchedFileNameWithControlCharacterIsEscapedInTheSolutionCollisionError()
		{
			AddAssembly("in/x/ev\u001b[31mil.dll");
			AddAssembly("in/y/ev\u001b[31mil.dll");

			var result = await RunAsync(InTemp("in/*/*.dll"), "-p", "-o", outputDirectory);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(@"ev\u001b[31mil.dll"));
			Assert.That(result.Error.Contains('\u001b'), Is.False, "the escape character must not reach the terminal");
		}

		[Test]
		[Platform(Exclude = "Win", Reason = "a file name cannot contain a control character on Windows")]
		public async Task MatchedFileNameWithControlCharacterIsEscapedInErrorsAboutThatFile()
		{
			AddAssembly("in/ev\u001b[31mil.dll");

			var result = await RunAsync(InTemp("in/*.dll"), "-d", "-o", outputDirectory);

			Assert.That(result.Error, Does.Contain(@"ev\u001b[31mil.dll"));
			Assert.That(result.Error.Contains('\u001b'), Is.False, "the escape character must not reach the terminal");
		}

		[Test]
		[Platform(Exclude = "Win", Reason = "a file name cannot contain a control character on Windows")]
		public async Task MissingFileNameWithControlCharacterIsPrintedEscaped()
		{
			var result = await RunAsync(InTemp("in/missing\u001b[31m.dll"));

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(@"missing\u001b[31m.dll"));
			Assert.That(result.Error.Contains('\u001b'), Is.False, "the escape character must not reach the terminal");
		}
	}
}
