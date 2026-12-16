// Copyright (c) 2019 Christoph Wille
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
using System.CommandLine.Parsing;
using System.Threading.Tasks;

using ICSharpCode.ILSpyCmd.Commands;

namespace ICSharpCode.ILSpyCmd
{
	class ILSpyCmdProgram
	{
		/// <summary>
		/// Puts the command line together - the verb-less root command and the tree of verbs
		/// below it - and runs what the arguments ask for. Each verb is declared by the class
		/// in <see cref="Commands"/> that carries it out.
		/// </summary>
		public static async Task<int> Main(string[] args)
		{
			var root = new LegacyCommand();

			Command decompile = DecompileCommand.CreateVerb();
			decompile.Subcommands.Add(DecompileProjectCommand.CreateVerb());
			decompile.Subcommands.Add(DisassembleCommand.CreateVerb());
#if DEBUG
			decompile.Subcommands.Add(ILAstCommand.CreateVerb());
#endif
			decompile.Subcommands.Add(SharedOptions.Group("types", "List the types of assemblies.",
				ListTypesCommand.CreateVerb()));
			decompile.Subcommands.Add(SharedOptions.Group("resources", "List or extract the embedded resources of assemblies.",
				ListResourcesCommand.CreateVerb(), ExtractResourceCommand.CreateVerb()));
			root.Subcommands.Add(decompile);
			root.Subcommands.Add(SharedOptions.Group("dump", "Dump metadata tables, debug information, or the files of single-file bundles.",
				DumpTableCommand.CreateVerb(), DumpPdbCommand.CreateVerb(), DumpPackageCommand.CreateVerb()));
			root.Subcommands.Add(SharedOptions.Group("pdb", "Generate PDB files.",
				GeneratePdbCommand.CreateVerb()));
			root.Subcommands.Add(SharedOptions.Group("diagram", "Generate diagrams of the types of assemblies.",
				DiagramCommand.CreateVerb()));

			ParseResult result = root.Parse(SharedOptions.RewriteAttachedPdbFile(args), new ParserConfiguration {
				// -il, -lv, -ds, -genpdb and -usepdb are aliases in their own right, and -pd is a
				// mistake, not -p -d.
				EnablePosixBundling = false,
				// @file was never expanded on this command line.
				ResponseFileTokenReplacer = null,
			});
			if (result.Errors.Count > 0)
			{
				foreach (ParseError error in result.Errors)
				{
					Console.Error.WriteLine(error.Message);
				}
				return ProgramExitCodes.EX_USAGE;
			}
			return await result.InvokeAsync();
		}
	}
}
