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
using System.Threading;
using System.Threading.Tasks;

namespace ICSharpCode.ILSpyCmd.Tests
{
	/// <summary>
	/// Runs ilspycmd in-process with captured console streams. The update check is always
	/// disabled here: it is the one code path that reaches the network, and no CLI test
	/// exercises it, so no individual test has to remember the flag.
	/// </summary>
	internal static class CliTestRunner
	{
		public static Task<(int ExitCode, string Output, string Error)> RunAsync(params string[] args)
		{
			return RunVerbatimAsync(["--disable-updatecheck", .. args]);
		}

		/// <summary>
		/// Runs ilspycmd with exactly these arguments, for the tests about the first token of the
		/// command line. The caller passes --disable-updatecheck itself, after that token.
		/// </summary>
		public static Task<(int ExitCode, string Output, string Error)> RunVerbatimAsync(params string[] args)
		{
			return RunVerbatimAsync(CancellationToken.None, args);
		}

		/// <summary>
		/// Runs ilspycmd with exactly these arguments under a token that stands in for SIGINT and
		/// SIGTERM, which reach the command as a cancellation of its token.
		/// </summary>
		public static async Task<(int ExitCode, string Output, string Error)> RunVerbatimAsync(CancellationToken cancellationToken, params string[] args)
		{
			var originalOut = Console.Out;
			var originalError = Console.Error;
			var stdout = new StringWriter();
			var stderr = new StringWriter();
			try
			{
				Console.SetOut(stdout);
				Console.SetError(stderr);
				int exitCode = await LegacyCommand.InvokeAsync(args, cancellationToken);
				return (exitCode, stdout.ToString(), stderr.ToString());
			}
			finally
			{
				Console.SetOut(originalOut);
				Console.SetError(originalError);
			}
		}
	}
}
