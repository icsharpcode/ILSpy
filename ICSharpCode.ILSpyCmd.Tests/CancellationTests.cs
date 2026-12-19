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
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

namespace ICSharpCode.ILSpyCmd.Tests
{
	/// <summary>
	/// SIGINT and SIGTERM reach the command as a cancellation of its token. A run whose token
	/// is canceled stops: it fails, writes none of its output and reports no exception.
	/// </summary>
	[TestFixture]
	public class CancellationTests
	{
		static readonly string testAssemblyPath = typeof(CancellationTests).Assembly.Location;

		// Placeholder in the test case rows for a second input file, whose path is only known at run time.
		const string SecondAssembly = "{asm2}";

		string tempDirectory;

		[SetUp]
		public void SetUp()
		{
			tempDirectory = Path.Combine(Path.GetTempPath(), "ILSpyCmdCancel_" + Path.GetRandomFileName());
			Directory.CreateDirectory(tempDirectory);
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(tempDirectory))
				Directory.Delete(tempDirectory, recursive: true);
		}

		[TestCase("-t ICSharpCode.ILSpyCmd.Tests.MemberOptionSample", TestName = "CanceledDecompilation")]
		[TestCase("-il", TestName = "CanceledDisassembly")]
		[TestCase("-p", TestName = "CanceledProjectExport")]
		[TestCase("-p " + SecondAssembly, TestName = "CanceledSolutionExport")]
		[TestCase("-genpdb", TestName = "CanceledPdbGeneration")]
		[TestCase("--generate-diagrammer", TestName = "CanceledDiagrammer")]
		public async Task CanceledRunWritesNothing(string mode)
		{
			var result = await CliTestRunner.RunVerbatimAsync(new CancellationToken(canceled: true),
				[testAssemblyPath, "--disable-updatecheck", "-o", tempDirectory, .. mode.Replace(SecondAssembly, typeof(ILSpyCmdProgram).Assembly.Location).Split(' ')]);

			Assert.That(result.ExitCode, Is.Not.Zero);
			Assert.That(result.Error, Does.Not.Contain("Exception"));
			Assert.That(Directory.EnumerateFileSystemEntries(tempDirectory), Is.Empty);
		}
	}
}
