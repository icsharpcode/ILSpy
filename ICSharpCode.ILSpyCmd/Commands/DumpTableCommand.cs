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

using ICSharpCode.ILSpyX.Metadata;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>Dumps every row of one metadata table, as text or as JSON.</summary>
	sealed class DumpTableCommand : ModuleCommand
	{
		/// <summary>The ECMA-335 table name or the table number, as typed by the user.</summary>
		public string DumpTableName { get; set; }

		public bool JsonOutputFlag { get; set; }

		public static Command CreateVerb()
		{
			var table = new Argument<string>("table") {
				Description = "The ECMA-335 table name (e.g. TypeDef, Property, MethodSemantics; case-insensitive) or table number (decimal or 0x-prefixed hex, e.g. 0x17).",
			};
			var json = SharedOptions.Flag("--json", null, "Output as JSON.");
			return SharedOptions.Verb("table",
				"Dump a metadata table: prints RID, token, names, heap offsets and coded indexes of every row.",
				result => new DumpTableCommand { DumpTableName = result.GetValue(table), JsonOutputFlag = result.GetValue(json) },
				[table, json],
				SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			if (!MetadataTableDumper.TryParseTableName(DumpTableName, out var table))
			{
				Console.Error.WriteLine($"Unknown metadata table '{DumpTableName}'.");
				Console.Error.WriteLine($"Supported tables: {MetadataTableDumper.SupportedTableNames}");
				return ProgramExitCodes.EX_USAGE;
			}

			return ForEachInputFile(fileName => {
				// a standalone Portable PDB is a valid input here: it carries the debug tables
				using var tableModule = InputFileLoader.LoadMetadata(fileName, BundleEntryName);

				try
				{
					string outputName = Path.GetFileNameWithoutExtension(fileName);
					return WithOutput(outputDirectory, outputName + $".{table}.{(JsonOutputFlag ? "json" : "txt")}",
						output => MetadataTableDumper.DumpTable(tableModule, output, table, JsonOutputFlag));
				}
				catch (MetadataTableDumper.NoPortableDebugMetadataException ex)
				{
					Console.Error.WriteLine(ex.Message);
					return ProgramExitCodes.EX_NOINPUT;
				}
			});
		}
	}
}
