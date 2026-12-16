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

using ICSharpCode.Decompiler.DebugInfo;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Generates a Portable PDB for each input assembly from its decompiled code: into the
	/// output directory, or next to the assembly when there is none.
	/// </summary>
	sealed class GeneratePdbCommand : DecompilerCommand
	{
		public static Command CreateVerb()
		{
			return SharedOptions.Verb("generate",
				"Generate a Portable PDB from the decompiled code of assemblies: into the output directory, or next to the assembly.",
				result => new GeneratePdbCommand(), [],
				SharedOptions.Settings, SharedOptions.References, SharedOptions.Pdb, SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName => {
				string pdbFileName = outputDirectory != null
					? Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(fileName)) + ".pdb"
					: Path.ChangeExtension(fileName, ".pdb");
				return GeneratePdbForAssembly(fileName, pdbFileName);
			});
		}

		int GeneratePdbForAssembly(string assemblyFileName, string pdbFileName)
		{
			// PDB generation works on the metadata as it is stored, so no WinRT projections here.
			var module = LoadInputModule(assemblyFileName, applyWinRTProjections: false);

			if (!PortablePdbWriter.HasCodeViewDebugDirectoryEntry(module))
			{
				Console.Error.WriteLine($"Cannot create PDB file for {assemblyFileName}, because it does not contain a PE Debug Directory Entry of type 'CodeView'.");
				return ProgramExitCodes.EX_DATAERR;
			}

			using (FileStream stream = new FileStream(pdbFileName, FileMode.Create, FileAccess.Write))
			{
				var decompiler = GetDecompiler(assemblyFileName);
				new PortablePdbWriter().WritePdb(module, decompiler, GetSettings(module), stream);
			}

			return 0;
		}
	}
}
