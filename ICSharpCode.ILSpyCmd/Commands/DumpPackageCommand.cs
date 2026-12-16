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
using System.Collections.Generic;
using System.CommandLine;
using System.IO;

using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.Util;

using LoadedPackage = ICSharpCode.ILSpyX.LoadedPackage;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>Writes the entries of each input single-file bundle into the output directory.</summary>
	sealed class DumpPackageCommand : ILSpyCmdCommand
	{
		public static Command CreateVerb()
		{
			return SharedOptions.Verb("package",
				"Dump the files of single-file bundles into a folder. Requires the output directory option.",
				result => new DumpPackageCommand(), []);
		}

		protected override bool RequiresOutputDirectory => true;

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName => DumpPackageAssemblies(fileName, outputDirectory));
		}

		int DumpPackageAssemblies(string packageFileName, string outputDirectory)
		{
			var package = LoadedPackage.FromBundle(packageFileName);
			if (package == null)
			{
				Console.Error.WriteLine($"Cannot dump assembiles for {packageFileName}, because it is not a single file bundle.");
				return ProgramExitCodes.EX_DATAERR;
			}

			var fileNameCounts = new Dictionary<string, int>(Platform.FileNameComparer);
			foreach (var entry in package.Entries)
			{
				// An entry name is chosen by whoever built the bundle, so it only reaches the
				// terminal with its control and formatting characters escaped.
				string entryName = TextWriterTokenWriter.ConvertString(entry.Name);

				if (entry.Name.Replace('\\', '/').Contains("../", StringComparison.Ordinal) || Path.IsPathRooted(entry.Name))
				{
					Console.Error.WriteLine($"Skipping single-file entry '{entryName}' because it might refer to a location outside of the bundle output directory.");
					continue;
				}

				Stream contents;
				try
				{
					contents = entry.TryOpenStream();
				}
				catch (InvalidDataException ex)
				{
					Console.Error.WriteLine(TextWriterTokenWriter.ConvertString(ex.Message));
					return ProgramExitCodes.EX_DATAERR;
				}

				// A folder of entries under their own names can be a Git repository or a build root.
				// Sanitizing is not injective, so a name already written gets a numeric suffix.
				string fileName = PathUtilities.SanitizeProjectResourcePath(entry.Name);
				while (fileNameCounts.TryGetValue(fileName, out int index))
				{
					index++;
					fileNameCounts[fileName] = index;
					fileName = PathUtilities.AppendFileNameSuffix(fileName, index);
				}
				fileNameCounts.Add(fileName, 1);
				// Either slash separates the components of an entry name, so writing the
				// platform's separator in its place is not a change of name.
				if (fileName != entry.Name.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar))
				{
					Console.Out.WriteLine($"Writing single-file entry '{entryName}' as '{fileName}'.");
				}
				string target = Path.Combine(outputDirectory, fileName);
				Directory.CreateDirectory(Path.GetDirectoryName(target));
				using (var fileStream = File.Create(target))
				{
					contents.CopyTo(fileStream);
				}
			}

			return 0;
		}
	}
}
