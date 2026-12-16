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

using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Documentation;
using ICSharpCode.Decompiler.TypeSystem;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>Decompiles the module, or the selected type or member(s), to C#.</summary>
	sealed class DecompileCommand : EntitySelectionCommand
	{
		public static Command CreateVerb()
		{
			return SharedOptions.Verb("decompile",
				"Decompile assemblies to C#: the whole assembly, one type, or the member(s) a reference names.",
				result => new DecompileCommand(), [],
				SharedOptions.Selection, SharedOptions.Settings, SharedOptions.IgnoreErrors,
				SharedOptions.References, SharedOptions.Pdb, SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName =>
				WithOutput(outputDirectory, GetCodeOutputName(fileName, ".decompiled.cs"), output =>
					MemberIdString != null
						? DecompileMember(fileName, output, MemberIdString)
						: Decompile(fileName, output, TypeName)));
		}

		int Decompile(string assemblyFileName, TextWriter output, string typeName = null)
		{
			CSharpDecompiler decompiler = GetDecompiler(assemblyFileName);

			if (typeName == null)
			{
				output.Write(decompiler.DecompileWholeModuleAsString());
				ReportDecompilationErrors(assemblyFileName, decompiler.Errors);
				return 0;
			}

			if (!EntityResolver.TryResolveType(decompiler.TypeSystem, typeName, out ITypeDefinition typeDefinition, out string error))
			{
				Console.Error.WriteLine(error);
				return ProgramExitCodes.EX_DATAERR;
			}

			output.Write(decompiler.DecompileTypeAsString(typeDefinition.FullTypeName));
			ReportDecompilationErrors(assemblyFileName, decompiler.Errors);
			return 0;
		}

		int DecompileMember(string assemblyFileName, TextWriter output, string idOrToken)
		{
			CSharpDecompiler decompiler = GetDecompiler(assemblyFileName);

			if (!EntityResolver.TryResolveMembers(decompiler.TypeSystem, idOrToken, out var handles, out string error))
			{
				Console.Error.WriteLine(error);
				return ProgramExitCodes.EX_DATAERR;
			}

			// A short-form id names an overload group. Showing every member beats making the
			// user re-run with a full signature, but the output must say so: otherwise several
			// members arrive with nothing explaining why more than one was asked for.
			if (handles.Length > 1)
			{
				var metadataFile = decompiler.TypeSystem.MainModule.MetadataFile;
				output.WriteLine($"// '{idOrToken.Trim()}' names {handles.Length} members; all of them are shown below.");
				foreach (var member in handles)
				{
					output.WriteLine($"// {metadataFile.GetIdString(member)}");
				}
				output.WriteLine();
			}

			bool first = true;
			foreach (var member in handles)
			{
				if (!first)
					output.WriteLine();
				output.Write(decompiler.DecompileAsString(member));
				first = false;
			}
			ReportDecompilationErrors(assemblyFileName, decompiler.Errors);
			return 0;
		}
	}
}
