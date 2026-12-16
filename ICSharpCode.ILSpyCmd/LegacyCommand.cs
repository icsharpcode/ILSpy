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
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using ICSharpCode.ILSpyCmd.Commands;

using static ICSharpCode.ILSpyCmd.Commands.SharedOptions;

namespace ICSharpCode.ILSpyCmd
{
	/// <summary>
	/// The verb-less command line, "ilspycmd [options] &lt;assemblies&gt;": the root command's own
	/// options, argument and action. Here every mode of the tool is a switch in one list of
	/// options, and the switches present decide which request is made. The verbs are
	/// subcommands of this root, so retiring the verb-less form means retiring this class.
	/// </summary>
	sealed class LegacyCommand : RootCommand
	{
		const string ExtendedHelpText = @"
Remarks:
  Run 'ilspycmd <command> --help' for the options of a command.
  The options listed above belong to the form without a command, 'ilspycmd [options] <assemblies>',
  which remains supported. There, -o is valid with every option and required when using -p or -d.

Examples:
    Decompile assembly to console out.
        ilspycmd decompile sample.dll

    Decompile assembly to destination directory (single C# file).
        ilspycmd decompile -o c:\decompiled sample.dll

    Decompile assembly to destination directory, create a project file, one source file per type.
    BAML resources become XAML Page items.
        ilspycmd decompile project -o c:\decompiled sample.dll

    Decompile assembly to destination directory, create a project file, one source file per type,
    into nicely nested directories.
        ilspycmd decompile project --nested-directories -o c:\decompiled sample.dll

    Generate a HTML diagrammer containing all type info into a folder next to the input assembly
        ilspycmd diagram create sample.dll

    Generate a HTML diagrammer containing filtered type info into a custom output folder
    (including types in the LightJson namespace while excluding types in nested LightJson.Serialization namespace)
        ilspycmd diagram create sample.dll -o c:\diagrammer --include LightJson\\..+ --exclude LightJson\\.Serialization\\..+

    List all embedded resources in a WPF assembly (including BAML entries inside .g.resources containers).
        ilspycmd decompile resources list sample.dll

    Extract a single resource. If the name ends with .baml, the output is decompiled XAML; otherwise raw bytes.
        ilspycmd decompile resources extract sample.g.resources/mainwindow.baml sample.dll -o c:\decompiled

    The same requests without a command.
        ilspycmd sample.dll
        ilspycmd -o c:\decompiled sample.dll
        ilspycmd -p -o c:\decompiled sample.dll
        ilspycmd --nested-directories -p -o c:\decompiled sample.dll
        ilspycmd sample.dll --generate-diagrammer
        ilspycmd sample.dll --generate-diagrammer -o c:\diagrammer --generate-diagrammer-include LightJson\\..+ --generate-diagrammer-exclude LightJson\\.Serialization\\..+
        ilspycmd sample.dll --list-resources
        ilspycmd sample.dll --resource sample.g.resources/mainwindow.baml -o c:\decompiled
";

		readonly Option<bool> createCompilableProject = Flag("--project", "-p",
			"Decompile assembly as compilable project. This requires the output directory option.");
		readonly Option<bool> showILCode = Flag("--ilcode", "-il", "Show IL code.");
		readonly Option<bool> showILSequencePoints = Flag("--il-sequence-points", null,
			"Show IL with sequence points. Implies -il.");
#if DEBUG
		readonly Option<bool> showILAst = Flag("--ilast", null,
			"Show the decompiler's intermediate representation (ILAst) of method bodies, after the full IL transform pipeline. Select what to dump with --type or --member; without either, every method of the assembly is dumped.");
		readonly Option<string> afterTransformName = Value("--after-transform", null, "name-or-index",
			"Stop the IL transform pipeline after the named transform (or after the transform at the given 1-based pipeline index) and show the ILAst at that point. Implies --ilast. Pass an unknown name to list the pipeline.");
#endif
		readonly Option<bool> createDebugInfo = Flag("--generate-pdb", "-genpdb", "Generate PDB.");
		readonly Option<string[]> entityTypes = Values("--list", "-l", "entity-type(s)",
			"Lists all entities of the specified type(s). Valid types: c(lass), i(nterface), s(truct), d(elegate), e(num)");
		readonly Option<bool> listResources = Flag("--list-resources", null,
			"Lists all embedded resources in the assembly. Entries inside .resources containers are listed individually as '<container>/<entry>'.");
		readonly Option<string> resourceName = Value("--resource", null, "name",
			"Extract a single resource by name (as printed by --list-resources). Resources whose name ends with '.baml' are decompiled to XAML.");
		readonly Option<bool> decompileBaml = Flag("--decompile-baml", null,
			"Deprecated: -p decompiles BAML resources to XAML files (Page items) on its own. Accepted so that existing scripts keep working.");
		readonly Option<string> dumpTableName = Value("--dump-table", null, "table",
			"Dump a metadata table: prints RID, token, names, heap offsets and coded indexes of every row. <table> is the ECMA-335 table name (e.g. TypeDef, Property, MethodSemantics; case-insensitive) or table number (decimal or 0x-prefixed hex, e.g. 0x17).");
		readonly Option<bool> dumpPdb = Flag("--dump-pdb", null,
			"Dump the debug information of the assembly's PDB: documents, per-method sequence points, the scope tree with its variables, constants and imports, and custom debug information. Reads both Portable and Windows PDBs. Use -usepdb:<file> to point at a PDB that is not next to the assembly.");
		readonly Option<bool> jsonOutput = Flag("--json", null,
			"Output as JSON. Only supported together with --dump-table or --dump-pdb.");
		readonly Option<bool> dumpPackage = Flag("--dump-package", "-d",
			"Dump package assemblies into a folder. This requires the output directory option.");

		readonly Argument<string[]> inputAssemblyNames = CreateInputAssemblyNames();

		const string generateDiagrammerCmd = "--generate-diagrammer";

		readonly Option<bool> generateDiagrammer = Flag(generateDiagrammerCmd, null, DiagramCommand.VerbDescription);
		readonly DiagramCommand.Options diagrammerOptions = new(generateDiagrammerCmd + "-");

		public LegacyCommand()
			: base("dotnet tool for decompiling .NET assemblies and generating portable PDBs")
		{
			// RootCommand comes with -h/-?//h//?, --version and the [suggest] directive;
			// this command line knows -h|--help and -v|--version only.
			Options.Clear();
			Directives.Clear();
			Options.Add(new Option<bool>("--version", "-v") {
				Description = "Show version of ICSharpCode.Decompiler used.",
				Arity = ArgumentArity.Zero,
				Action = new VersionAction(),
			});
			Options.Add(new HelpOption("--help", "-h") { Action = new FramedHelpAction() });

			Option[] options = [
				OutputDirectory, createCompilableProject, TypeName, MemberIdString, showILCode, showILSequencePoints,
#if DEBUG
				showILAst, afterTransformName,
#endif
				createDebugInfo, UsePdb, UsePdbFile, entityTypes, listResources, resourceName,
				decompileBaml, dumpTableName, dumpPdb, jsonOutput, LanguageVersion, ILSpySettingsFile,
				DecompilerSettingOverrides, ReferencePaths, IgnoreDecompilationErrors, RemoveDeadCode, RemoveDeadStores,
				dumpPackage, BundleEntryName, NestedDirectories, DisableUpdateCheck, generateDiagrammer,
				.. diagrammerOptions.All,
			];
			foreach (Option option in options)
			{
				Options.Add(option);
			}
			Arguments.Add(inputAssemblyNames);

			SetAction(RunAsync);
		}

		Task<int> RunAsync(ParseResult result, CancellationToken cancellationToken)
		{
			ILSpyCmdCommand command = CreateCommand(result);
			BindInput(result, command, inputAssemblyNames);
			foreach (OptionSet set in AllSets)
			{
				if (set.AppliesTo(command))
					set.Bind(result, command);
			}
			if (command is DecompilerCommand decompilerCommand)
				decompilerCommand.NestedDirectories = result.GetValue(NestedDirectories);

			if ((command.ValidateUsage() ?? ValidateSwitches(result)) is { } usageError)
			{
				Console.Error.WriteLine(usageError);
				return Task.FromResult(ProgramExitCodes.EX_USAGE);
			}
			return command.RunAsync();
		}

		/// <summary>
		/// The request the switches on the command line ask for. More than one may be present;
		/// the first in this order wins and the others are ignored.
		/// </summary>
		ILSpyCmdCommand CreateCommand(ParseResult result)
		{
			if (result.GetValue(createCompilableProject))
				return new DecompileProjectCommand();
			if (result.GetValue(generateDiagrammer))
				return diagrammerOptions.CreateCommand(result);
			if (result.GetValue(entityTypes) is { Length: > 0 } kinds)
				return new ListTypesCommand { EntityTypes = kinds };
			if (result.GetValue(showILCode) || result.GetValue(showILSequencePoints))
				return new DisassembleCommand { ShowILSequencePointsFlag = result.GetValue(showILSequencePoints) };
#if DEBUG
			if (result.GetValue(showILAst) || result.GetValue(afterTransformName) != null)
				return new ILAstCommand { AfterTransformName = result.GetValue(afterTransformName) };
#endif
			if (result.GetValue(createDebugInfo))
				return new GeneratePdbCommand();
			if (result.GetValue(dumpPackage))
				return new DumpPackageCommand();
			if (result.GetValue(listResources))
				return new ListResourcesCommand();
			if (result.GetValue(resourceName) is { } resource)
				return new ExtractResourceCommand { ResourceName = resource };
			if (result.GetValue(dumpTableName) is { } table)
				return new DumpTableCommand { DumpTableName = table, JsonOutputFlag = result.GetValue(jsonOutput) };
			if (result.GetValue(dumpPdb))
				return new DumpPdbCommand { JsonOutputFlag = result.GetValue(jsonOutput) };
			return new DecompileCommand();
		}

		/// <summary>
		/// Mistakes only this command line can hold: a switch that is on it but not part of the
		/// request it makes.
		/// </summary>
		/// <returns>The usage error to report, or null when the switches fit together.</returns>
		string ValidateSwitches(ParseResult result)
		{
			if (string.IsNullOrEmpty(result.GetValue(OutputDirectory)))
			{
				if (result.GetValue(createCompilableProject))
					return "--project cannot be used unless --outputdir is also specified";
				if (result.GetValue(dumpPackage))
					return "--dump-package cannot be used unless --outputdir is also specified";
			}
			if (result.GetValue(jsonOutput) && result.GetValue(dumpTableName) == null && !result.GetValue(dumpPdb))
				return "The --json option is only supported together with --dump-table or --dump-pdb.";
			return null;
		}

		sealed class VersionAction : SynchronousCommandLineAction
		{
			// -v on its own must not trip over the missing assembly argument.
			public override bool ClearsParseErrors => true;

			public override int Invoke(ParseResult parseResult)
			{
				parseResult.InvocationConfiguration.Output.WriteLine(DecompilerVersion);
				return 0;
			}
		}

		/// <summary>
		/// The standard sections. For the root command they are framed by the version line and
		/// the remarks/examples block; a verb shows its own sections only.
		/// </summary>
		sealed class FramedHelpAction : SynchronousCommandLineAction
		{
			public override bool ClearsParseErrors => true;

			public override int Invoke(ParseResult parseResult)
			{
				if (parseResult.CommandResult.Command is not RootCommand)
					return InvokeForVerb(parseResult);

				TextWriter output = parseResult.InvocationConfiguration.Output;
				output.WriteLine(DecompilerVersion);
				output.WriteLine();
				new HelpAction().Invoke(parseResult);
				output.Write(ExtendedHelpText.TrimStart());
				return 0;
			}

			/// <summary>
			/// The stock help also lists the arguments of every command above the one asked about,
			/// as if the input files came before the verb. They are hidden while it is written.
			/// </summary>
			static int InvokeForVerb(ParseResult parseResult)
			{
				var argumentsAbove = new List<Argument>();
				for (var above = parseResult.CommandResult.Parent as CommandResult; above != null; above = above.Parent as CommandResult)
				{
					argumentsAbove.AddRange(above.Command.Arguments.Where(argument => !argument.Hidden));
				}
				foreach (Argument argument in argumentsAbove)
					argument.Hidden = true;
				try
				{
					return new HelpAction().Invoke(parseResult);
				}
				finally
				{
					foreach (Argument argument in argumentsAbove)
						argument.Hidden = false;
				}
			}
		}
	}
}
