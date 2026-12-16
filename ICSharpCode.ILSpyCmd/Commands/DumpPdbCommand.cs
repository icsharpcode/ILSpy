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
using System.CommandLine;
using System.IO;
using System.Linq;

using ICSharpCode.ILSpyX.Metadata;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Dumps the debug information of the PDB that belongs to each input assembly, as text or
	/// as JSON. Reads both Portable and Windows PDBs.
	/// </summary>
	sealed class DumpPdbCommand : ModuleCommand
	{
		public bool JsonOutputFlag { get; set; }

		public static Command CreateVerb()
		{
			var json = SharedOptions.Flag("--json", null, "Output as JSON.");
			return SharedOptions.Verb("pdb",
				"Dump the debug information of the PDB of assemblies: documents, per-method sequence points, the scope tree with its variables, constants and imports, and custom debug information. Reads both Portable and Windows PDBs. Use -usepdb:<file> to point at a PDB that is not next to the assembly.",
				result => new DumpPdbCommand { JsonOutputFlag = result.GetValue(json) },
				[json],
				SharedOptions.Pdb, SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName =>
				WithOutput(outputDirectory, Path.GetFileNameWithoutExtension(fileName) + $".pdb.{(JsonOutputFlag ? "json" : "txt")}",
					output => DumpPdb(fileName, output)));
		}

		int DumpPdb(string assemblyFileName, TextWriter output)
		{
			try
			{
				string pdbFileName = InputPDBFile.IsSet ? InputPDBFile.Value : null;
				if (InputFileLoader.TryLoadPackageEntry(assemblyFileName, BundleEntryName, applyWinRTProjections: false, out var module))
				{
					using (module)
					{
						var image = module.Reader.GetEntireImage().GetContent().ToArray();
						using var assemblyStream = new MemoryStream(image, writable: false);
						PdbDumper.Dump(assemblyStream, module.FileName, pdbFileName, output, JsonOutputFlag);
					}
				}
				else
				{
					PdbDumper.Dump(assemblyFileName, pdbFileName, output, JsonOutputFlag);
				}
			}
			catch (PdbDumper.NoDebugSymbolsException ex)
			{
				Console.Error.WriteLine(ex.Message);
				return ProgramExitCodes.EX_NOINPUT;
			}
			return 0;
		}
	}
}
