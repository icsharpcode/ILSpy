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

using ICSharpCode.Decompiler.DebugInfo;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.ILSpyX.PdbProvider;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// A request that reads each input file as a module, together with the PDB that belongs to it.
	/// </summary>
	abstract class ModuleCommand : ILSpyCmdCommand
	{
		public string BundleEntryName { get; set; }

		/// <summary>
		/// -usepdb alone means "the PDB next to the assembly" (IsSet, Value null);
		/// -usepdb:file names the PDB to read.
		/// </summary>
		public (bool IsSet, string Value) InputPDBFile { get; set; }

		public override string ValidateUsage()
		{
			if (base.ValidateUsage() is { } usageError)
				return usageError;
			if (!string.IsNullOrEmpty(InputPDBFile.Value) && !File.Exists(InputPDBFile.Value))
				return $"File '{InputPDBFile.Value}' does not exist!";
			return null;
		}

		/// <summary>
		/// Loads the module to work on. A package (single-file bundle, archive) is not an
		/// assembly: the entry to use must be named with --bundle-entry.
		/// </summary>
		protected PEFile LoadInputModule(string assemblyFileName, bool applyWinRTProjections = true)
		{
			return InputFileLoader.Load(assemblyFileName, BundleEntryName, applyWinRTProjections);
		}

		protected IDebugInfoProvider TryLoadPDB(PEFile module)
		{
			if (InputPDBFile.IsSet)
			{
				if (InputPDBFile.Value == null)
					return DebugInfoUtils.LoadSymbols(module);
				return DebugInfoUtils.FromFile(module, InputPDBFile.Value);
			}

			return null;
		}
	}
}
