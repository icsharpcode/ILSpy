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
using System.Threading.Tasks;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// One request to the tool: the input files, where the output goes, and the frame every
	/// request runs in - usage validation, the update check, and the translation of failures
	/// into exit codes. A derived class is one thing the tool can do, and its properties are
	/// the values the command line supplies for it; nothing in the request knows how the
	/// command line was parsed.
	/// </summary>
	abstract class ILSpyCmdCommand
	{
		public string[] InputAssemblyNames { get; set; } = Array.Empty<string>();

		/// <summary>Where output files are written. Without it, output goes to standard out.</summary>
		public string OutputDirectory { get; set; }

		public bool DisableUpdateCheck { get; set; }

		/// <summary>True for a request that only ever writes files, so it has no standard out form.</summary>
		protected virtual bool RequiresOutputDirectory => false;

		/// <summary>
		/// What must hold before any work starts: the input files, and the paths named by
		/// options, exist. An override asks its base class first, so that mistakes are reported
		/// in the same order whatever the request is.
		/// </summary>
		/// <returns>The usage error to report, or null when the request is valid.</returns>
		public virtual string ValidateUsage()
		{
			if (InputAssemblyNames.Length == 0)
				return "The Assembly file name(s) argument is required.";
			foreach (string file in InputAssemblyNames)
			{
				if (!File.Exists(file))
					return $"File '{file}' does not exist!";
			}
			return null;
		}

		public async Task<int> RunAsync()
		{
			string usageError = ValidateUsage();
			if (usageError == null && RequiresOutputDirectory && string.IsNullOrEmpty(OutputDirectory))
				usageError = "The --outputdir option is required.";
			if (usageError != null)
			{
				Console.Error.WriteLine(usageError);
				return ProgramExitCodes.EX_USAGE;
			}

			Task<PackageCheckResult> updateCheckTask = null;
			if (!DisableUpdateCheck)
			{
				updateCheckTask = DotNetToolUpdateChecker.CheckForPackageUpdateAsync("ilspycmd");
			}

			string outputDirectory = ResolveOutputDirectory(OutputDirectory);

			if (outputDirectory != null)
			{
				Directory.CreateDirectory(outputDirectory);
			}

			try
			{
				int result = Execute(outputDirectory);
				return result != 0 ? result : ExitCodeAfterExecution;
			}
			catch (PackageEntryRequiredException ex)
			{
				Console.Error.WriteLine(ex.Message);
				return ex.ExitCode;
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine(ex.ToString());
				return ProgramExitCodes.EX_SOFTWARE;
			}
			finally
			{
				if (null != updateCheckTask)
				{
					var checkResult = await updateCheckTask;
					if (null != checkResult && checkResult.UpdateRecommendation)
					{
						Console.Error.WriteLine("You are not using the latest version of the tool, please update.");
						Console.Error.WriteLine($"Latest version is '{checkResult.LatestVersion}' (yours is '{checkResult.RunningVersion}')");
					}
				}
			}
		}

		/// <summary>Carries out the request.</summary>
		/// <param name="outputDirectory">The full path of the existing output directory, or null when there is none.</param>
		/// <returns>The exit code; 0 hands the decision to <see cref="ExitCodeAfterExecution"/>.</returns>
		protected abstract int Execute(string outputDirectory);

		/// <summary>The exit code of a request that ran to its end.</summary>
		protected virtual int ExitCodeAfterExecution => 0;

		/// <summary>Runs <paramref name="action"/> for each input file, stopping at the first that fails.</summary>
		protected int ForEachInputFile(Func<string, int> action)
		{
			foreach (string file in InputAssemblyNames)
			{
				int result = action(file);
				if (result != 0)
					return result;
			}
			return 0;
		}

		/// <summary>
		/// Runs <paramref name="action"/> with the writer its text output goes to: standard out,
		/// or <paramref name="outputFileName"/> in the output directory when there is one. The
		/// file is closed when the action returns, so each input file gets a complete output file.
		/// </summary>
		protected static int WithOutput(string outputDirectory, string outputFileName, Func<TextWriter, int> action)
		{
			if (outputDirectory == null)
				return action(Console.Out);
			using var output = File.CreateText(Path.Combine(outputDirectory, outputFileName));
			return action(output);
		}

		private static string ResolveOutputDirectory(string outputDirectory)
		{
			// path is not set
			if (string.IsNullOrWhiteSpace(outputDirectory))
				return null;
			// resolve relative path, backreferences ('.' and '..') and other
			// platform-specific path elements, like '~'.
			return Path.GetFullPath(outputDirectory);
		}
	}
}
