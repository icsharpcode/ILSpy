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
using System.Text;
using System.Threading.Tasks;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

using NUnit.Framework;

using static ICSharpCode.ILSpyCmd.Tests.CliTestRunner;

namespace ICSharpCode.ILSpyCmd.Tests
{
	[TestFixture]
	public class MultiInputOutputTests
	{
		string tempDirectory;
		string firstAssemblyPath;
		string secondAssemblyPath;

		[SetUp]
		public void SetUp()
		{
			tempDirectory = Path.Combine(Path.GetTempPath(), "ILSpyCmdMultiInput_" + Path.GetRandomFileName());
			Directory.CreateDirectory(tempDirectory);
			firstAssemblyPath = Path.Combine(tempDirectory, "First.dll");
			secondAssemblyPath = Path.Combine(tempDirectory, "Second.dll");
			CreateAssembly(firstAssemblyPath, "First");
			CreateAssembly(secondAssemblyPath, "Second");
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(tempDirectory))
				Directory.Delete(tempDirectory, recursive: true);
		}

		static void CreateAssembly(string assemblyPath, string assemblyName)
		{
			var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
				.Split(Path.PathSeparator)
				.Select(path => MetadataReference.CreateFromFile(path));
			var resources = new[] {
				new ResourceDescription(assemblyName + ".txt",
					() => new MemoryStream(Encoding.UTF8.GetBytes(assemblyName)), isPublic: true)
			};
			var compilation = CSharpCompilation.Create(assemblyName,
				[CSharpSyntaxTree.ParseText($"public class {assemblyName}Type {{ public string Name => \"{assemblyName}\"; }}")],
				references,
				new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
			using var output = File.Create(assemblyPath);
			var result = compilation.Emit(output, manifestResources: resources);
			Assert.That(result.Success, Is.True, () => string.Join(Environment.NewLine, result.Diagnostics));
		}

		[TestCase(new string[] { }, ".decompiled.cs", TestName = "CSharpOutput")]
		[TestCase(new string[] { "-il" }, ".il", TestName = "ILOutput")]
		[TestCase(new string[] { "-l", "c" }, ".list.txt", TestName = "TypeListOutput")]
		[TestCase(new string[] { "--list-resources" }, ".resources.txt", TestName = "ResourceListOutput")]
		public async Task MultiInputOutputMatchesSeparateRuns(string[] mode, string extension)
		{
			string firstName = Path.GetFileNameWithoutExtension(firstAssemblyPath);
			string secondName = Path.GetFileNameWithoutExtension(secondAssemblyPath);
			var firstControl = await RunAsync([.. mode, firstAssemblyPath]);
			var secondControl = await RunAsync([.. mode, secondAssemblyPath]);
			string outputDirectory = Path.Combine(tempDirectory, "output");

			var combined = await RunAsync([.. mode, "-o", outputDirectory, firstAssemblyPath, secondAssemblyPath]);

			Assert.That(combined.ExitCode, Is.EqualTo(0), combined.Error);
			Assert.That(File.ReadAllText(Path.Combine(outputDirectory, firstName + extension)), Is.EqualTo(firstControl.Output));
			Assert.That(File.ReadAllText(Path.Combine(outputDirectory, secondName + extension)), Is.EqualTo(secondControl.Output));
		}

		string CopyAssembly(string sourcePath, string relativePath)
		{
			string path = Path.Combine(tempDirectory, relativePath);
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.Copy(sourcePath, path);
			return path;
		}

		[TestCase(new string[] { }, ".decompiled.cs", TestName = "CSharpOutputWithSameInputName")]
		[TestCase(new string[] { "-il" }, ".il", TestName = "ILOutputWithSameInputName")]
		[TestCase(new string[] { "-l", "c" }, ".list.txt", TestName = "TypeListOutputWithSameInputName")]
		[TestCase(new string[] { "--list-resources" }, ".resources.txt", TestName = "ResourceListOutputWithSameInputName")]
		public async Task InputsThatMapToTheSameOutputFileFailBeforeAnythingIsWritten(string[] mode, string extension)
		{
			string first = CopyAssembly(firstAssemblyPath, Path.Combine("x", "Lib.dll"));
			string second = CopyAssembly(secondAssemblyPath, Path.Combine("y", "Lib.dll"));
			string outputDirectory = Path.Combine(tempDirectory, "output");

			var result = await RunAsync([.. mode, "-o", outputDirectory, first, second]);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(first).And.Contain(second).And.Contain(Path.Combine(outputDirectory, "Lib" + extension)));
			Assert.That(Directory.Exists(outputDirectory), Is.False);
		}

		[Test]
		public async Task SameTypeFromSeveralInputsFailsBeforeAnythingIsWritten()
		{
			string outputDirectory = Path.Combine(tempDirectory, "output");

			var result = await RunAsync("-t", "FirstType", "-o", outputDirectory, firstAssemblyPath, secondAssemblyPath);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(firstAssemblyPath).And.Contain(secondAssemblyPath).And.Contain(Path.Combine(outputDirectory, "FirstType.decompiled.cs")));
			Assert.That(Directory.Exists(outputDirectory), Is.False);
		}

		[Test]
		[Platform(Include = "Linux", Reason = "file names that differ only by case are different files")]
		public async Task InputNamesThatDifferOnlyByCaseAreWrittenSeparatelyOnLinux()
		{
			string first = CopyAssembly(firstAssemblyPath, Path.Combine("x", "Lib.dll"));
			string second = CopyAssembly(secondAssemblyPath, Path.Combine("y", "lib.dll"));
			string outputDirectory = Path.Combine(tempDirectory, "output");

			var result = await RunAsync("-l", "c", "-o", outputDirectory, first, second);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(Directory.GetFiles(outputDirectory).Select(Path.GetFileName), Is.EquivalentTo(new[] { "Lib.list.txt", "lib.list.txt" }));
		}

		[Test]
		[Platform(Exclude = "Linux", Reason = "file names that differ only by case are the same file")]
		public async Task InputNamesThatDifferOnlyByCaseFailBeforeAnythingIsWritten()
		{
			string first = CopyAssembly(firstAssemblyPath, Path.Combine("x", "Lib.dll"));
			string second = CopyAssembly(secondAssemblyPath, Path.Combine("y", "lib.dll"));
			string outputDirectory = Path.Combine(tempDirectory, "output");

			var result = await RunAsync("-l", "c", "-o", outputDirectory, first, second);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(first).And.Contain(second));
			Assert.That(Directory.Exists(outputDirectory), Is.False);
		}

		[Test]
		public async Task SolutionExportRejectsProjectDirectoriesThatDifferOnlyByCase()
		{
			string firstInputDirectory = Path.Combine(tempDirectory, "first");
			string secondInputDirectory = Path.Combine(tempDirectory, "second");
			Directory.CreateDirectory(firstInputDirectory);
			Directory.CreateDirectory(secondInputDirectory);
			string firstAssembly = Path.Combine(firstInputDirectory, "Library.dll");
			string secondAssembly = Path.Combine(secondInputDirectory, "library.dll");
			File.Copy(firstAssemblyPath, firstAssembly);
			File.Copy(firstAssemblyPath, secondAssembly);
			string outputDirectory = Path.Combine(tempDirectory, "solution");

			var result = await RunAsync("-p", "-o", outputDirectory, firstAssembly, secondAssembly);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain("Library").And.Contain("library"));
			Assert.That(Directory.GetFiles(outputDirectory, "*", SearchOption.AllDirectories), Is.Empty);
		}

		[TestCase("--generate-diagrammer", null)]
		[TestCase("--resource", "First.txt")]
		[TestCase("--dump-package", null)]
		public async Task SeveralInputsThatWouldShareTheirOutputFilesFailBeforeAnythingIsWritten(string option, string value)
		{
			string outputDirectory = Path.Combine(tempDirectory, "output");
			string[] action = value == null ? [option] : [option, value];

			var result = await RunAsync([.. action, "-o", outputDirectory, firstAssemblyPath, secondAssemblyPath]);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error, Does.Contain(option).And.Contain("single input file"));
			Assert.That(Directory.GetFileSystemEntries(outputDirectory), Is.Empty);
		}

		[Test]
		public async Task DiagrammersOfSeveralInputsAreWrittenNextToEachInputWithoutAnOutputDirectory()
		{
			var result = await RunAsync("--generate-diagrammer", firstAssemblyPath, secondAssemblyPath);

			Assert.That(result.ExitCode, Is.EqualTo(0), result.Error);
			Assert.That(Directory.Exists(Path.Combine(tempDirectory, "First diagrammer")), Is.True);
			Assert.That(Directory.Exists(Path.Combine(tempDirectory, "Second diagrammer")), Is.True);
		}

		string CreateFileThatIsNoAssembly(string name)
		{
			string path = Path.Combine(tempDirectory, name);
			File.WriteAllText(path, "not an assembly");
			return path;
		}

		[Test]
		public async Task InputThatCannotBeLoadedDoesNotStopTheRemainingInputs()
		{
			string broken = CreateFileThatIsNoAssembly("Broken.dll");
			var firstControl = await RunAsync("-l", "c", firstAssemblyPath);
			var secondControl = await RunAsync("-l", "c", secondAssemblyPath);
			string outputDirectory = Path.Combine(tempDirectory, "output");

			var result = await RunAsync("-l", "c", "-o", outputDirectory, firstAssemblyPath, broken, secondAssemblyPath);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_SOFTWARE));
			Assert.That(result.Error, Does.Contain(broken));
			Assert.That(File.ReadAllText(Path.Combine(outputDirectory, "First.list.txt")), Is.EqualTo(firstControl.Output));
			Assert.That(File.ReadAllText(Path.Combine(outputDirectory, "Second.list.txt")), Is.EqualTo(secondControl.Output));
		}

		[Test]
		public async Task InputThatCannotBeLoadedDoesNotStopTheRemainingInputsOnStandardOutput()
		{
			string broken = CreateFileThatIsNoAssembly("Broken.dll");
			var firstControl = await RunAsync("-l", "c", firstAssemblyPath);
			var secondControl = await RunAsync("-l", "c", secondAssemblyPath);

			var result = await RunAsync("-l", "c", firstAssemblyPath, broken, secondAssemblyPath);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_SOFTWARE));
			Assert.That(result.Output, Is.EqualTo(firstControl.Output + secondControl.Output));
			// Windows refuses to delete a file that is still open.
			Assert.That(() => File.Delete(broken), Throws.Nothing, "the input that failed is still open");
		}

		[Test]
		public async Task ExitCodeIsThatOfTheFirstInputThatFailed()
		{
			// The first failure is a missing PDB, the second a file that cannot be loaded at all.
			string broken = CreateFileThatIsNoAssembly("Broken.dll");

			var result = await RunAsync("--dump-pdb", firstAssemblyPath, broken);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_NOINPUT), result.Error);
			Assert.That(result.Error, Does.Contain(broken));
		}

		[Test]
		public async Task OptionErrorIsReportedOnceForSeveralInputs()
		{
			var result = await RunAsync("--dump-table", "NoSuchTable", firstAssemblyPath, secondAssemblyPath);

			Assert.That(result.ExitCode, Is.EqualTo(ProgramExitCodes.EX_USAGE));
			Assert.That(result.Error.Split("Unknown metadata table").Length - 1, Is.EqualTo(1), result.Error);
		}

		[TestCase("--dump-pdb", null, false, ProgramExitCodes.EX_NOINPUT)]
		[TestCase("--dump-table", "Document", false, ProgramExitCodes.EX_NOINPUT)]
		[TestCase("--dump-package", null, true, ProgramExitCodes.EX_DATAERR)]
		[TestCase("--list", "c", false, ProgramExitCodes.EX_SOFTWARE, TestName = "ErrorAboutAnInputThatCannotBeLoadedEscapesItsName")]
		[Platform(Exclude = "Win", Reason = "a file name cannot contain a control character on Windows")]
		public async Task ErrorAboutAnInputEscapesControlCharactersInItsName(string option, string value, bool needsOutputDirectory, int exitCode)
		{
			string input = Path.Combine(tempDirectory, "ev\u001b[31mil.dll");
			if (exitCode == ProgramExitCodes.EX_SOFTWARE)
				File.WriteAllText(input, "not an assembly");
			else
				File.Copy(firstAssemblyPath, input);
			string[] arguments = [input, option, .. (value == null ? [] : new[] { value }),
				.. (needsOutputDirectory ? new[] { "-o", Path.Combine(tempDirectory, "output") } : [])];

			try
			{
				ILSpyCmdProgram.TerminalOverride = true;
				var result = await RunAsync(arguments);

				Assert.That(result.ExitCode, Is.EqualTo(exitCode), result.Error);
				Assert.That(result.Error, Does.Contain(@"ev\u001b[31mil.dll"));
				Assert.That(result.Error.Contains('\u001b'), Is.False, "raw ESC in the error output");
			}
			finally
			{
				ILSpyCmdProgram.TerminalOverride = null;
			}
		}

		[Test]
		public async Task TypeListingEscapesControlCharactersOnlyWhenWritingToATerminal()
		{
			const string originalTypeName = "FirstType";
			const string controlCharacterTypeName = "First\r\u001b[K";
			byte[] assembly = File.ReadAllBytes(firstAssemblyPath);
			byte[] originalNameBytes = Encoding.UTF8.GetBytes(originalTypeName);
			byte[] controlCharacterNameBytes = Encoding.UTF8.GetBytes(controlCharacterTypeName);
			int nameOffset = assembly.AsSpan().IndexOf(originalNameBytes);
			Assert.That(nameOffset, Is.GreaterThanOrEqualTo(0), "expected type name in metadata");
			Buffer.BlockCopy(controlCharacterNameBytes, 0, assembly, nameOffset, controlCharacterNameBytes.Length);
			File.WriteAllBytes(firstAssemblyPath, assembly);

			try
			{
				ILSpyCmdProgram.TerminalOverride = true;
				var terminalListing = await RunAsync(firstAssemblyPath, "--list", "c");
				var terminalSuggestion = await RunAsync(firstAssemblyPath, "-t", "Fist");

				ILSpyCmdProgram.TerminalOverride = false;
				var redirectedListing = await RunAsync(firstAssemblyPath, "--list", "c");
				var redirectedSuggestion = await RunAsync(firstAssemblyPath, "-t", "Fist");

				const string escapedTypeName = @"First\u000d\u001b[K";
				Assert.That(terminalListing.ExitCode, Is.EqualTo(0), terminalListing.Error);
				Assert.That(terminalListing.Output, Does.Contain("Class " + escapedTypeName));
				Assert.That(terminalListing.Output.Contains('\u001b'), Is.False, "raw ESC in terminal listing");
				Assert.That(terminalSuggestion.ExitCode, Is.EqualTo(ProgramExitCodes.EX_DATAERR));
				Assert.That(terminalSuggestion.Error, Does.Contain(escapedTypeName));
				Assert.That(terminalSuggestion.Error.Contains('\u001b'), Is.False, "raw ESC in terminal suggestion");

				Assert.That(redirectedListing.ExitCode, Is.EqualTo(0), redirectedListing.Error);
				Assert.That(redirectedListing.Output.Contains("Class " + controlCharacterTypeName, StringComparison.Ordinal), Is.True, "redirected listing must keep the raw name");
				Assert.That(redirectedSuggestion.ExitCode, Is.EqualTo(ProgramExitCodes.EX_DATAERR));
				Assert.That(redirectedSuggestion.Error.Contains(controlCharacterTypeName, StringComparison.Ordinal), Is.True, "redirected suggestion must keep the raw name");
			}
			finally
			{
				ILSpyCmdProgram.TerminalOverride = null;
			}
		}
	}
}
