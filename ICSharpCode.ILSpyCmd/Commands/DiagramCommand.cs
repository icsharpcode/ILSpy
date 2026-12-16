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

using System.CommandLine;
using System.Linq;

using ICSharpCode.ILSpyX.MermaidDiagrammer;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Generates the interactive HTML diagrammer for the types of each input assembly: into the
	/// output directory, or into a "diagrammer" folder next to the assembly when there is none.
	/// </summary>
	sealed class DiagramCommand : ILSpyCmdCommand
	{
		public string Include { get; set; }

		public string Exclude { get; set; }

		public bool ReportExcludedTypes { get; set; }

		public string XmlDocs { get; set; }

		/// <inheritdoc cref="GenerateHtmlDiagrammer.StrippedNamespaces" />
		public string[] StrippedNamespaces { get; set; }

		public bool JsonOnly { get; set; }

		/// <summary>
		/// The diagrammer's options, named with a common prefix: "--" on the verb, and
		/// "--generate-diagrammer-" on the verb-less command line, where the options of every
		/// mode share one list.
		/// </summary>
		public sealed class Options
		{
			readonly Option<string> include, exclude, xmlDocs;
			readonly Option<bool> reportExcluded, jsonOnly;
			readonly Option<string[]> strippedNamespaces;

			public Options(string prefix)
			{
				include = SharedOptions.Value(prefix + "include", null, "regex",
					"An optional regular expression matching Type.FullName used to whitelist types to include in the generated diagrammer.");
				exclude = SharedOptions.Value(prefix + "exclude", null, "regex",
					"An optional regular expression matching Type.FullName used to blacklist types to exclude from the generated diagrammer.");
				reportExcluded = SharedOptions.Flag(prefix + "report-excluded", null,
					"Outputs a report of types excluded from the generated diagrammer" +
					$" - whether by default because compiler-generated, explicitly by '{exclude.Name}' or implicitly by '{include.Name}'." +
					" You may find this useful to develop and debug your regular expressions.");
				xmlDocs = SharedOptions.Value(prefix + "docs", null, "path",
					"The path or file:// URI of the XML file containing the target assembly's documentation comments." +
					" You only need to set this if a) you want your diagrams annotated with them and b) the file name differs from that of the assembly." +
					" To enable XML documentation output for your assembly, see https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/xmldoc/#create-xml-documentation-output");
				strippedNamespaces = SharedOptions.Values(prefix + "strip-namespaces", null, "namespace",
					"Optional space-separated namespace names that are removed for brevity from XML documentation comments." +
					" Note that the order matters: e.g. replace 'System.Collections' before 'System' to remove both of them completely.");
				// developer option, output is really only useful in combination with the corresponding task in html/gulpfile.js
				jsonOnly = SharedOptions.Flag(prefix + "json-only", null, null);
				jsonOnly.Hidden = true;
			}

			public Option[] All => [include, exclude, reportExcluded, xmlDocs, strippedNamespaces, jsonOnly];

			public DiagramCommand CreateCommand(ParseResult result)
			{
				return new DiagramCommand {
					Include = result.GetValue(include),
					Exclude = result.GetValue(exclude),
					ReportExcludedTypes = result.GetValue(reportExcluded),
					XmlDocs = result.GetValue(xmlDocs),
					StrippedNamespaces = result.GetValue(strippedNamespaces),
					JsonOnly = result.GetValue(jsonOnly),
				};
			}
		}

		public const string VerbDescription =
			"Generates an interactive HTML diagrammer app from selected types in the target assembly" +
			" - to the --outputdir or in a 'diagrammer' folder next to to the assembly by default.";

		public static Command CreateVerb()
		{
			var options = new Options("--");
			return SharedOptions.Verb("create", VerbDescription, options.CreateCommand, options.All.ToArray<Symbol>());
		}

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName => {
				var command = new GenerateHtmlDiagrammer {
					Assembly = fileName,
					OutputFolder = OutputDirectory,
					Include = Include,
					Exclude = Exclude,
					ReportExcludedTypes = ReportExcludedTypes,
					JsonOnly = JsonOnly,
					XmlDocs = XmlDocs,
					StrippedNamespaces = StrippedNamespaces
				};

				command.Run();
				return 0;
			});
		}
	}
}
