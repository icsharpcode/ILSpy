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
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Threading;
using System.Threading.Tasks;

using ICSharpCode.Decompiler.Util;
using ICSharpCode.BamlDecompiler;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.DebugInfo;
using ICSharpCode.Decompiler.Documentation;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.Solution;
using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.ILSpyX.MermaidDiagrammer;
using ICSharpCode.ILSpyX.Metadata;
using ICSharpCode.ILSpyX.PdbProvider;
using ICSharpCode.ILSpyX.Util;

using McMaster.Extensions.CommandLineUtils;
using McMaster.Extensions.CommandLineUtils.Abstractions;

using Microsoft.Extensions.Hosting;

namespace ICSharpCode.ILSpyCmd
{
	[Command(Name = "ilspycmd", Description = "dotnet tool for decompiling .NET assemblies and generating portable PDBs",
		ExtendedHelpText = @"
Remarks:
  -o is valid with every option and required when using -p or -d.

Examples:
    Decompile assembly to console out.
        ilspycmd sample.dll

    Decompile assembly to destination directory (single C# file).
        ilspycmd -o c:\decompiled sample.dll

    Decompile assembly to destination directory, create a project file, one source file per type.
        ilspycmd -p -o c:\decompiled sample.dll

    Decompile assembly to destination directory, create a project file, one source file per type, 
    into nicely nested directories.
        ilspycmd --nested-directories -p -o c:\decompiled sample.dll

    Generate a HTML diagrammer containing all type info into a folder next to the input assembly
        ilspycmd sample.dll --generate-diagrammer

    Generate a HTML diagrammer containing filtered type info into a custom output folder
    (including types in the LightJson namespace while excluding types in nested LightJson.Serialization namespace)
        ilspycmd sample.dll --generate-diagrammer -o c:\diagrammer --generate-diagrammer-include LightJson\\..+ --generate-diagrammer-exclude LightJson\\.Serialization\\..+

    List all embedded resources in a WPF assembly (including BAML entries inside .g.resources containers).
        ilspycmd sample.dll --list-resources

    Extract a single resource. If the name ends with .baml, the output is decompiled XAML; otherwise raw bytes.
        ilspycmd sample.dll --resource sample.g.resources/mainwindow.baml -o c:\decompiled

    Decompile assembly as a compilable project. BAML resources become XAML Page items.
        ilspycmd sample.dll -p -o c:\decompiled
")]
	[HelpOption("-h|--help")]
	[OutputDirectoryRequiredValidation]
	[VersionOptionFromMember("-v|--version", Description = "Show version of ICSharpCode.Decompiler used.",
		MemberName = nameof(DecompilerVersion))]
	class ILSpyCmdProgram
	{
		/// <summary>
		/// Replaces the console's own answer to whether stdout and stderr are terminals; null uses the console's answer.
		/// </summary>
		internal static bool? TerminalOverride;

		static bool StdoutIsTerminal => TerminalOverride ?? !Console.IsOutputRedirected;

		internal static bool StderrIsTerminal => TerminalOverride ?? !Console.IsErrorRedirected;

		// https://natemcmaster.github.io/CommandLineUtils/docs/advanced/generic-host.html
		// https://github.com/natemcmaster/CommandLineUtils/blob/main/docs/samples/dependency-injection/generic-host/Program.cs
		public static async Task<int> Main(string[] args)
		{
			try
			{
				return await new HostBuilder().RunCommandLineApplicationAsync<ILSpyCmdProgram>(args, app => {
					InstantiateValueParsers(app.ValueParsers);
					// McMaster reports a failed validation (e.g. -p without -o, a missing input file) and
					// returns 1; usage mistakes exit with EX_USAGE like every other usage error here.
					var reportValidationError = app.ValidationErrorHandler;
					app.ValidationErrorHandler = result => {
						reportValidationError(result);
						return ProgramExitCodes.EX_USAGE;
					};
				});
			}
			catch (CommandParsingException ex)
			{
				// An unknown option or an option value that does not parse. CommandLineApplication.Execute
				// reports these as a usage error, but the generic host lets them escape.
				Console.Error.WriteLine(ex.Message);
				return ProgramExitCodes.EX_USAGE;
			}
		}

		// McMaster looks up the value parser of every option type at runtime through MakeGenericMethod.
		// Under Native AOT that only works for generic instantiations the compiler has generated, and
		// it does not generate them for value types that nothing references statically. These direct
		// calls cover the value-typed options of this class (the result is cached by the provider).
		static void InstantiateValueParsers(ValueParserProvider parsers)
		{
			parsers.GetParser<(bool IsSet, string Value)>();
			parsers.GetParser<LanguageVersion>();
		}

		[FilesExist]
		[Required]
		[Argument(0, "Assembly file name(s)", "The list of assemblies that is being decompiled. This argument is mandatory.")]
		public string[] InputAssemblyNames { get; }

		[Option("-o|--outputdir <directory>", "The output directory, if omitted decompiler output is written to standard out.", CommandOptionType.SingleValue)]
		public string OutputDirectory { get; }

		[Option("-p|--project", "Decompile assembly as compilable project. This requires the output directory option.", CommandOptionType.NoValue)]
		public bool CreateCompilableProjectFlag { get; }

		[Option("-t|--type <type-name>", "The fully qualified name of the type to decompile.", CommandOptionType.SingleValue)]
		public string TypeName { get; }

		[Option("-m|--member <doc-id-or-token>", "The single member to decompile: an XML documentation id string (e.g. \"M:System.String.Concat(System.String,System.String)\", as also accepted by the UI's --navigateto option) or a metadata token (e.g. 0x06000005).", CommandOptionType.SingleValue)]
		public string MemberIdString { get; }

		[Option("-il|--ilcode", "Show IL code.", CommandOptionType.NoValue)]
		public bool ShowILCodeFlag { get; }

		[Option("--il-sequence-points", "Show IL with sequence points. Implies -il.", CommandOptionType.NoValue)]
		public bool ShowILSequencePointsFlag { get; }

#if DEBUG
		// ILAst is the decompiler's own working representation: it exists to debug transforms
		// while developing ILSpy, so - like the UI's Debug Steps pane - it ships in debug builds
		// only and is absent from the released tool.
		[Option("--ilast", "Show the decompiler's intermediate representation (ILAst) of method bodies, after the full IL transform pipeline. Select what to dump with --type or --member; without either, every method of the assembly is dumped.", CommandOptionType.NoValue)]
		public bool ShowILAstFlag { get; }

		[Option("--after-transform <name-or-index>", "Stop the IL transform pipeline after the named transform (or after the transform at the given 1-based pipeline index) and show the ILAst at that point. Implies --ilast. Pass an unknown name to list the pipeline.", CommandOptionType.SingleValue)]
		public string AfterTransformName { get; }
#endif

		[Option("-genpdb|--generate-pdb", "Generate PDB.", CommandOptionType.NoValue)]
		public bool CreateDebugInfoFlag { get; }

		[FileExistsOrNull]
		[Option("-usepdb|--use-varnames-from-pdb", "Use variable names from PDB.", CommandOptionType.SingleOrNoValue)]
		public (bool IsSet, string Value) InputPDBFile { get; }

		[Option("-l|--list <entity-type(s)>", "Lists all entities of the specified type(s). Valid types: c(lass), i(nterface), s(truct), d(elegate), e(num)", CommandOptionType.MultipleValue)]
		public string[] EntityTypes { get; } = Array.Empty<string>();

		[Option("--list-resources", "Lists all embedded resources in the assembly. Entries inside .resources containers are listed individually as '<container>/<entry>'.", CommandOptionType.NoValue)]
		public bool ListResourcesFlag { get; }

		[Option("--resource <name>", "Extract a single resource by name (as printed by --list-resources). Resources whose name ends with '.baml' are decompiled to XAML.", CommandOptionType.SingleValue)]
		public string ResourceName { get; }

		[Option("--decompile-baml", "Deprecated: -p decompiles BAML resources to XAML files (Page items) on its own. Accepted so that existing scripts keep working.", CommandOptionType.NoValue)]
		public bool DecompileBamlFlag { get; }

		[Option("--dump-table <table>", "Dump a metadata table: prints RID, token, names, heap offsets and coded indexes of every row. <table> is the ECMA-335 table name (e.g. TypeDef, Property, MethodSemantics; case-insensitive) or table number (decimal or 0x-prefixed hex, e.g. 0x17).", CommandOptionType.SingleValue)]
		public string DumpTableName { get; }

		[Option("--dump-pdb", "Dump the debug information of the assembly's PDB: documents, per-method sequence points, the scope tree with its variables, constants and imports, and custom debug information. Reads both Portable and Windows PDBs. Use -usepdb:<file> to point at a PDB that is not next to the assembly.", CommandOptionType.NoValue)]
		public bool DumpPdbFlag { get; }

		[Option("--json", "Output as JSON. Only supported together with --dump-table or --dump-pdb.", CommandOptionType.NoValue)]
		public bool JsonOutputFlag { get; }

		public string DecompilerVersion => "ilspycmd: " + typeof(ILSpyCmdProgram).Assembly.GetName().Version.ToString() +
				Environment.NewLine
				+ "ICSharpCode.Decompiler: " +
				typeof(FullTypeName).Assembly.GetName().Version.ToString();

		[Option("-lv|--languageversion <version>", "C# Language version: CSharp1, CSharp2, CSharp3, " +
			"CSharp4, CSharp5, CSharp6, CSharp7, CSharp7_1, CSharp7_2, CSharp7_3, CSharp8_0, CSharp9_0, " +
			"CSharp10_0, CSharp11_0, CSharp12_0, CSharp13_0, Preview or Latest", CommandOptionType.SingleValue)]
		public LanguageVersion LanguageVersion { get; } = LanguageVersion.Latest;

		[FileExists]
		[Option("--ilspy-settingsfile <path>", "Path to an ILSpy settings file.", CommandOptionType.SingleValue)]
		public string ILSpySettingsFile { get; }

		[Option("-ds|--decompiler-setting <name>=<value>", "Set a decompiler setting. Use multiple times to set multiple settings.", CommandOptionType.MultipleValue)]
		public string[] DecompilerSettingOverrides { get; set; } = Array.Empty<string>();

		[DirectoryExists]
		[Option("-r|--referencepath <path>", "Path to a directory containing dependencies of the assembly that is being decompiled.", CommandOptionType.MultipleValue)]
		public string[] ReferencePaths { get; }

		[Option("--ignore-decompilation-errors", "Exit with success even when parts of the assembly could not be decompiled. " +
			"The affected code carries the error text in the output and the failures are listed on stderr either way; " +
			"only the exit status changes.", CommandOptionType.NoValue)]
		public bool IgnoreDecompilationErrorsFlag { get; }

		[Option("--no-dead-code", "Remove dead code.", CommandOptionType.NoValue)]
		public bool RemoveDeadCode { get; }

		[Option("--no-dead-stores", "Remove dead stores.", CommandOptionType.NoValue)]
		public bool RemoveDeadStores { get; }

		[Option("-d|--dump-package", "Dump package assemblies into a folder. This requires the output directory option.", CommandOptionType.NoValue)]
		public bool DumpPackageFlag { get; }

		[Option("--bundle-entry <name>", "The assembly inside a single-file bundle (or other package) to work on, as printed when such a file is passed without this option. Ignored for input files that are not packages.", CommandOptionType.SingleValue)]
		public string BundleEntryName { get; }

		[Option("--nested-directories", "Use nested directories for namespaces.", CommandOptionType.NoValue)]
		public bool NestedDirectories { get; }

		[Option("--disable-updatecheck", "If using ilspycmd in a tight loop or fully automated scenario, you might want to disable the automatic update check.", CommandOptionType.NoValue)]
		public bool DisableUpdateCheck { get; }

		#region MermaidDiagrammer options

		// reused or quoted commands
		private const string generateDiagrammerCmd = "--generate-diagrammer",
			exclude = generateDiagrammerCmd + "-exclude",
			include = generateDiagrammerCmd + "-include";

		[Option(generateDiagrammerCmd, "Generates an interactive HTML diagrammer app from selected types in the target assembly" +
			" - to the --outputdir or in a 'diagrammer' folder next to to the assembly by default.", CommandOptionType.NoValue)]
		public bool GenerateDiagrammer { get; }

		[Option(include, "An optional regular expression matching Type.FullName used to whitelist types to include in the generated diagrammer.", CommandOptionType.SingleValue)]
		public string Include { get; set; }

		[Option(exclude, "An optional regular expression matching Type.FullName used to blacklist types to exclude from the generated diagrammer.", CommandOptionType.SingleValue)]
		public string Exclude { get; set; }

		[Option(generateDiagrammerCmd + "-report-excluded", "Outputs a report of types excluded from the generated diagrammer" +
			$" - whether by default because compiler-generated, explicitly by '{exclude}' or implicitly by '{include}'." +
			" You may find this useful to develop and debug your regular expressions.", CommandOptionType.NoValue)]
		public bool ReportExcludedTypes { get; set; }

		[Option(generateDiagrammerCmd + "-docs", "The path or file:// URI of the XML file containing the target assembly's documentation comments." +
			" You only need to set this if a) you want your diagrams annotated with them and b) the file name differs from that of the assembly." +
			" To enable XML documentation output for your assembly, see https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/xmldoc/#create-xml-documentation-output",
			CommandOptionType.SingleValue)]
		public string XmlDocs { get; set; }

		/// <inheritdoc cref="ILSpyX.MermaidDiagrammer.GenerateHtmlDiagrammer.StrippedNamespaces" />
		[Option(generateDiagrammerCmd + "-strip-namespaces", "Optional space-separated namespace names that are removed for brevity from XML documentation comments." +
			" Note that the order matters: e.g. replace 'System.Collections' before 'System' to remove both of them completely.", CommandOptionType.MultipleValue)]
		public string[] StrippedNamespaces { get; set; }

		[Option(generateDiagrammerCmd + "-json-only",
			"Whether to generate a model.json file instead of baking it into the HTML template." +
			" This is useful for the HTML/JS/CSS development loop.", CommandOptionType.NoValue,
			ShowInHelpText = false)] // developer option, output is really only useful in combination with the corresponding task in html/gulpfile.js
		public bool JsonOnly { get; set; }
		#endregion

		private readonly IHostEnvironment _env;
		public ILSpyCmdProgram(IHostEnvironment env)
		{
			_env = env;
		}

		private async Task<int> OnExecuteAsync(CommandLineApplication app)
		{
			Task<PackageCheckResult> updateCheckTask = null;
			if (!DisableUpdateCheck)
			{
				updateCheckTask = DotNetToolUpdateChecker.CheckForPackageUpdateAsync("ilspycmd");
			}

			TextWriter output = System.Console.Out;
			string outputDirectory = ResolveOutputDirectory(OutputDirectory);

			if (outputDirectory != null)
			{
				Directory.CreateDirectory(outputDirectory);
			}

			if (JsonOutputFlag && DumpTableName == null && !DumpPdbFlag)
			{
				app.Error.WriteLine("The --json option is only supported together with --dump-table or --dump-pdb.");
				return ProgramExitCodes.EX_USAGE;
			}

			try
			{
				if (CreateCompilableProjectFlag)
				{
					if (InputAssemblyNames.Length == 1)
					{
						string projectName = Path.GetFileNameWithoutExtension(InputAssemblyNames[0]);
						string projectFileName = Path.Combine(outputDirectory, PathUtilities.CleanUpFileName(projectName, ".csproj"));
						DecompileAsProject(InputAssemblyNames[0], projectFileName);
						return ExitCodeForDecompilationErrors();
					}
					// Plan every project path up front, so that a collision is reported before anything is written.
					var projectDirectories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
					var plannedProjects = new List<(string File, string ProjectFileName)>();
					foreach (var file in InputAssemblyNames)
					{
						string projectName = Path.GetFileNameWithoutExtension(file);
						string projectDirectoryName = PathUtilities.CleanUpDirectoryName(projectName);
						if (projectDirectories.TryGetValue(projectDirectoryName, out string previousFile))
						{
							app.Error.WriteLine($"Cannot create a solution because '{previousFile}' and '{file}' map to the same project directory '{projectDirectoryName}'.");
							return ProgramExitCodes.EX_DATAERR;
						}
						projectDirectories.Add(projectDirectoryName, file);
						plannedProjects.Add((file, Path.Combine(outputDirectory, projectDirectoryName,
							PathUtilities.CleanUpFileName(projectName, ".csproj"))));
					}
					var projects = new List<ProjectItem>();
					foreach (var (file, projectFileName) in plannedProjects)
					{
						Directory.CreateDirectory(Path.GetDirectoryName(projectFileName));
						ProjectId projectId = DecompileAsProject(file, projectFileName);
						projects.Add(new ProjectItem(projectFileName, projectId.PlatformName, projectId.Guid, projectId.TypeGuid));
					}
					SolutionCreator.WriteSolutionFile(Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(outputDirectory) + ".sln"), projects);
					return ExitCodeForDecompilationErrors();
				}
				else if (GenerateDiagrammer)
				{
					foreach (var file in InputAssemblyNames)
					{
						var command = new GenerateHtmlDiagrammer {
							Assembly = file,
							OutputFolder = OutputDirectory,
							Include = Include,
							Exclude = Exclude,
							ReportExcludedTypes = ReportExcludedTypes,
							JsonOnly = JsonOnly,
							XmlDocs = XmlDocs,
							StrippedNamespaces = StrippedNamespaces
						};

						command.Run();
					}

					return 0;
				}
				else
				{
					foreach (var file in InputAssemblyNames)
					{
						int result = PerformPerFileAction(file);
						if (result != 0)
							return result;
					}
					return ExitCodeForDecompilationErrors();
				}
			}
			catch (PackageEntryRequiredException ex)
			{
				app.Error.WriteLine(ex.Message);
				return ex.ExitCode;
			}
			catch (Exception ex)
			{
				app.Error.WriteLine(ex.ToString());
				return ProgramExitCodes.EX_SOFTWARE;
			}
			finally
			{
				output.Close();

				if (null != updateCheckTask)
				{
					var checkResult = await updateCheckTask;
					if (null != checkResult && checkResult.UpdateRecommendation)
					{
						app.Error.WriteLine("You are not using the latest version of the tool, please update.");
						app.Error.WriteLine($"Latest version is '{checkResult.LatestVersion}' (yours is '{checkResult.RunningVersion}')");
					}
				}
			}

			int PerformPerFileAction(string fileName)
			{
				if (EntityTypes.Any())
				{
					var values = EntityTypes.SelectMany(v => v.Split(',', ';')).ToArray();
					HashSet<TypeKind> kinds = TypesParser.ParseSelection(values);
					if (outputDirectory != null)
					{
						string outputName = Path.GetFileNameWithoutExtension(fileName);
						using var listOutput = File.CreateText(Path.Combine(outputDirectory, outputName) + ".list.txt");
						return ListContent(fileName, listOutput, kinds);
					}

					return ListContent(fileName, output, kinds);
				}
				else if (ShowILCodeFlag || ShowILSequencePointsFlag)
				{
					if (outputDirectory != null)
					{
						using var ilOutput = File.CreateText(Path.Combine(outputDirectory, GetCodeOutputName(fileName, ".il")));
						return ShowIL(fileName, ilOutput, app);
					}

					return ShowIL(fileName, output, app);
				}
#if DEBUG
				else if (ShowILAstFlag || AfterTransformName != null)
				{
					if (outputDirectory != null)
					{
						// per-file writer, disposed here: the shared 'output' is only closed once
						// at the end of the run, which would lose the buffered tail of every file
						// but the last when dumping multiple assemblies
						string outputName = Path.GetFileNameWithoutExtension(fileName);
						using var ilastOutput = File.CreateText(Path.Combine(outputDirectory, outputName) + ".ilast");
						return ShowILAst(fileName, ilastOutput, app);
					}

					return ShowILAst(fileName, output, app);
				}
#endif
				else if (CreateDebugInfoFlag)
				{
					string pdbFileName = null;
					if (outputDirectory != null)
					{
						string outputName = Path.GetFileNameWithoutExtension(fileName);
						pdbFileName = Path.Combine(outputDirectory, outputName) + ".pdb";
					}
					else
					{
						pdbFileName = Path.ChangeExtension(fileName, ".pdb");
					}

					return GeneratePdbForAssembly(fileName, pdbFileName, app);
				}
				else if (DumpPackageFlag)
				{
					return DumpPackageAssemblies(fileName, outputDirectory, app);
				}
				else if (ListResourcesFlag)
				{
					if (outputDirectory != null)
					{
						string outputName = Path.GetFileNameWithoutExtension(fileName);
						using var resourcesOutput = File.CreateText(Path.Combine(outputDirectory, outputName) + ".resources.txt");
						return ListResources(fileName, resourcesOutput);
					}

					return ListResources(fileName, output);
				}
				else if (ResourceName != null)
				{
					return ExtractResource(fileName, ResourceName, output, outputDirectory, app);
				}
				else if (DumpTableName != null)
				{
					if (!MetadataTableDumper.TryParseTableName(DumpTableName, out var table))
					{
						app.Error.WriteLine($"Unknown metadata table '{DumpTableName}'.");
						app.Error.WriteLine($"Supported tables: {MetadataTableDumper.SupportedTableNames}");
						return ProgramExitCodes.EX_USAGE;
					}

					// a standalone Portable PDB is a valid input here: it carries the debug tables
					using var tableModule = InputFileLoader.LoadMetadata(fileName, BundleEntryName);

					try
					{
						if (outputDirectory != null)
						{
							// per-file writer, disposed here: the shared 'output' is only closed once
							// at the end of the run, which would lose the buffered tail of every file
							// but the last when dumping multiple assemblies
							string outputName = Path.GetFileNameWithoutExtension(fileName);
							using var tableOutput = File.CreateText(Path.Combine(outputDirectory, outputName) + $".{table}.{(JsonOutputFlag ? "json" : "txt")}");
							return MetadataTableDumper.DumpTable(tableModule, tableOutput, table, JsonOutputFlag);
						}

						return MetadataTableDumper.DumpTable(tableModule, output, table, JsonOutputFlag);
					}
					catch (MetadataTableDumper.NoPortableDebugMetadataException ex)
					{
						app.Error.WriteLine(ex.Message);
						return ProgramExitCodes.EX_NOINPUT;
					}
				}
				else if (DumpPdbFlag)
				{
					if (outputDirectory != null)
					{
						// per-file writer, disposed here, for the same reason as in --dump-table
						string outputName = Path.GetFileNameWithoutExtension(fileName);
						using var pdbOutput = File.CreateText(Path.Combine(outputDirectory, outputName) + $".pdb.{(JsonOutputFlag ? "json" : "txt")}");
						return DumpPdb(fileName, pdbOutput, app);
					}

					return DumpPdb(fileName, output, app);
				}
				else
				{
					if (MemberIdString != null && TypeName != null)
					{
						app.Error.WriteLine("The --type and --member options are mutually exclusive.");
						return ProgramExitCodes.EX_USAGE;
					}

					if (outputDirectory != null)
					{
						using var csharpOutput = File.CreateText(Path.Combine(outputDirectory, GetCodeOutputName(fileName, ".decompiled.cs")));
						if (MemberIdString != null)
							return DecompileMember(fileName, csharpOutput, MemberIdString);
						return Decompile(fileName, csharpOutput, TypeName);
					}

					if (MemberIdString != null)
					{
						return DecompileMember(fileName, output, MemberIdString);
					}

					return Decompile(fileName, output, TypeName);
				}
			}
		}

		/// <summary>
		/// The type name comes from the command line and may contain path components, so it is
		/// cleaned up as a single file name to keep the output inside the output directory.
		/// </summary>
		string GetCodeOutputName(string fileName, string extension)
		{
			string inputName = string.IsNullOrEmpty(TypeName) ? Path.GetFileNameWithoutExtension(fileName) : TypeName;
			return PathUtilities.CleanUpFileName(inputName, extension);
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

		DecompilerSettings GetSettings(PEFile module)
		{
			DecompilerSettings decompilerSettings = null;

			if (ILSpySettingsFile != null)
			{
				try
				{
					ILSpyX.Settings.ILSpySettings.SettingsFilePathProvider = () => ILSpySettingsFile;
					var settingsService = new ILSpyX.Settings.SettingsServiceBase(ILSpyX.Settings.ILSpySettings.Load());
					decompilerSettings = settingsService.GetSettings<ILSpyX.Settings.DecompilerSettings>();
				}
				catch (Exception ex)
				{
					Console.Error.WriteLine($"Error loading ILSpy settings file '{ILSpySettingsFile}': {ex.Message}");
				}
			}

			if (decompilerSettings == null)
			{
				decompilerSettings = new DecompilerSettings(LanguageVersion) {
					ThrowOnAssemblyResolveErrors = false,
					RemoveDeadCode = RemoveDeadCode,
					RemoveDeadStores = RemoveDeadStores,
					UseSdkStyleProjectFormat = WholeProjectDecompiler.CanUseSdkStyleProjectFormat(module),
					UseNestedDirectoriesForNamespaces = NestedDirectories,
				};
			}

			if (DecompilerSettingOverrides is { Length: > 0 })
			{
				foreach (var entry in DecompilerSettingOverrides)
				{
					int equals = entry.IndexOf('=');
					if (equals <= 0)
					{
						Console.Error.WriteLine($"Decompiler setting '{entry}' is invalid; use '<Name>=<Value>'");
						continue;
					}

					string name = entry[..equals].Trim();
					string value = entry[(equals + 1)..].Trim();

					if (!ILSpyX.Settings.DecompilerSettings.IsKnownOption(name, out var property))
					{
						Console.Error.WriteLine($"Decompiler setting '{name}' is unknown.");
						continue;
					}

					object typedValue;

					try
					{
						typedValue = Convert.ChangeType(value, property.PropertyType);
					}
					catch (Exception)
					{
						Console.Error.WriteLine($"Decompiler setting '{name}': Value '{value}' could not be converted to '{property.PropertyType.FullName}'.");
						continue;
					}

					if (typedValue == null && property.PropertyType.IsValueType)
					{
						Console.Error.WriteLine($"Decompiler setting '{name}': Value '{value}' could not be converted to '{property.PropertyType.FullName}'.");
						continue;
					}

					property.SetValue(decompilerSettings, typedValue);
				}
			}

			return decompilerSettings;
		}

		/// <summary>
		/// Loads the module to work on. A package (single-file bundle, archive) is not an
		/// assembly: the entry to use must be named with --bundle-entry.
		/// </summary>
		PEFile LoadInputModule(string assemblyFileName, bool applyWinRTProjections = true)
		{
			return InputFileLoader.Load(assemblyFileName, BundleEntryName, applyWinRTProjections);
		}

		CSharpDecompiler GetDecompiler(string assemblyFileName) => GetDecompiler(assemblyFileName, out _);

		CSharpDecompiler GetDecompiler(string assemblyFileName, out DecompilerSettings settings)
		{
			var module = LoadInputModule(assemblyFileName);
			var resolver = new UniversalAssemblyResolver(assemblyFileName, false, module.Metadata.DetectTargetFrameworkId());
			foreach (var path in (ReferencePaths ?? Array.Empty<string>()))
			{
				resolver.AddSearchDirectory(path);
			}
			settings = GetSettings(module);
			if (!settings.ApplyWindowsRuntimeProjections)
			{
				// Whether the projections are wanted is only known once the settings have been
				// read, which needs the module: load it again to get the metadata as stored.
				module = LoadInputModule(assemblyFileName, applyWinRTProjections: false);
			}
			return new CSharpDecompiler(module, resolver, settings) {
				DebugInfoProvider = TryLoadPDB(module)
			};
		}

		int ListContent(string assemblyFileName, TextWriter output, ISet<TypeKind> kinds)
		{
			CSharpDecompiler decompiler = GetDecompiler(assemblyFileName);
			bool escapeControlChars = ReferenceEquals(output, Console.Out) && StdoutIsTerminal;

			foreach (var type in decompiler.TypeSystem.MainModule.TypeDefinitions)
			{
				if (!kinds.Contains(type.Kind))
					continue;
				string name = ControlCharEscaping.EscapeControlCharsIfNeeded(type.FullTypeName.ReflectionName, escapeControlChars);
				output.WriteLine($"{type.Kind} {name}");
			}
			return 0;
		}

		int ListResources(string assemblyFileName, TextWriter output)
		{
			var module = LoadInputModule(assemblyFileName);
			bool escapeControlChars = ReferenceEquals(output, Console.Out) && StdoutIsTerminal;
			foreach (var path in ResourceExtensions.EnumerateResourcePaths(module))
			{
				output.WriteLine(ControlCharEscaping.EscapeControlCharsIfNeeded(path, escapeControlChars));
			}
			return 0;
		}

		int ExtractResource(string assemblyFileName, string resourceName, TextWriter output, string outputDirectory, CommandLineApplication app)
		{
			var module = LoadInputModule(assemblyFileName);
			if (!ResourceExtensions.TryGetResource(module, resourceName, out object value))
			{
				app.Error.WriteLine($"Resource '{resourceName}' not found.");
				app.Error.WriteLine("Available resources:");
				foreach (var p in ResourceExtensions.EnumerateResourcePaths(module))
					app.Error.WriteLine("  " + ControlCharEscaping.EscapeControlCharsIfNeeded(p, StderrIsTerminal));
				return ProgramExitCodes.EX_DATAERR;
			}

			bool isBaml = resourceName.EndsWith(".baml", StringComparison.OrdinalIgnoreCase);
			if (isBaml && value is byte[] bamlBytes)
			{
				var resolver = new UniversalAssemblyResolver(assemblyFileName, false, module.Metadata.DetectTargetFrameworkId());
				foreach (var path in (ReferencePaths ?? Array.Empty<string>()))
					resolver.AddSearchDirectory(path);
				var bamlSettings = new BamlDecompilerSettings {
					ThrowOnAssemblyResolveErrors = GetSettings(module).ThrowOnAssemblyResolveErrors
				};

				using var bamlStream = new MemoryStream(bamlBytes);
				var xaml = ResourceExtensions.DecompileBaml(module, resolver, bamlStream, bamlSettings, CancellationToken.None);
				if (outputDirectory != null)
				{
					string xamlFile = PathUtilities.SanitizeRelativePath(Path.GetFileNameWithoutExtension(resourceName) + ".xaml");
					string fullPath = Path.Combine(outputDirectory, xamlFile);
					xaml.Save(fullPath);
				}
				else
				{
					output.Write(xaml.ToString());
				}
				return 0;
			}

			if (value is byte[] binary)
			{
				if (outputDirectory != null)
				{
					string fileName = PathUtilities.SanitizeRelativePath(Path.GetFileName(resourceName));
					string fullPath = Path.Combine(outputDirectory, fileName);
					File.WriteAllBytes(fullPath, binary);
				}
				else
				{
					var stdout = Console.OpenStandardOutput();
					stdout.Write(binary, 0, binary.Length);
					stdout.Flush();
				}
			}
			else
			{
				string text = value as string ?? value?.ToString() ?? string.Empty;
				if (outputDirectory != null)
				{
					string fileName = PathUtilities.SanitizeRelativePath(Path.GetFileName(resourceName));
					string fullPath = Path.Combine(outputDirectory, fileName);
					File.WriteAllText(fullPath, text);
				}
				else
				{
					output.Write(text);
				}
			}
			return 0;
		}

		/// <summary>
		/// Disassembles the module, or the type (--type) or member(s) (--member) selected from it,
		/// applying the same selection rules as the C# output.
		/// </summary>
		int ShowIL(string assemblyFileName, TextWriter output, CommandLineApplication app)
		{
			if (MemberIdString != null && TypeName != null)
			{
				app.Error.WriteLine("The --type and --member options are mutually exclusive.");
				return ProgramExitCodes.EX_USAGE;
			}

			// The type system resolves the selection; its module is the one the handles belong to.
			CSharpDecompiler decompiler = GetDecompiler(assemblyFileName);
			var module = decompiler.TypeSystem.MainModule.MetadataFile;
			var textOutput = new PlainTextOutput(output);
			textOutput.WriteLine("// IL code: " + CommentUtilities.EscapeSingleLineCommentContent(module.Name));
			var disassembler = new ReflectionDisassembler(textOutput, CancellationToken.None) {
				DebugInfo = decompiler.DebugInfoProvider,
				ShowSequencePoints = ShowILSequencePointsFlag,
			};

			if (MemberIdString != null)
			{
				if (!TryResolveMembers(decompiler.TypeSystem, MemberIdString, out var handles, out string error))
				{
					Console.Error.WriteLine(error);
					return ProgramExitCodes.EX_DATAERR;
				}

				// A short-form id names an overload group; see DecompileMember for why every
				// member is shown and why the output has to say so.
				if (handles.Length > 1)
				{
					textOutput.WriteLine($"// '{CommentUtilities.EscapeSingleLineCommentContent(MemberIdString.Trim())}' names {handles.Length} members; all of them are shown below.");
					foreach (var member in handles)
					{
						textOutput.WriteLine("// " + CommentUtilities.EscapeSingleLineCommentContent(module.GetIdString(member)));
					}
					textOutput.WriteLine();
				}

				bool first = true;
				foreach (var member in handles)
				{
					if (!first)
						textOutput.WriteLine();
					DisassembleEntity(disassembler, module, member, textOutput);
					first = false;
				}
				return 0;
			}

			if (TypeName != null)
			{
				if (!TryResolveType(decompiler.TypeSystem, TypeName, out ITypeDefinition typeDefinition, out string error))
				{
					Console.Error.WriteLine(error);
					return ProgramExitCodes.EX_DATAERR;
				}
				disassembler.DisassembleType(module, (TypeDefinitionHandle)typeDefinition.MetadataToken);
				return 0;
			}

			disassembler.WriteModuleContents(module);
			return 0;
		}

		/// <summary>
		/// Writes one entity the way the UI's IL view does: a property or event is followed by
		/// its accessor methods, since the entity definition alone carries no code.
		/// </summary>
		static void DisassembleEntity(ReflectionDisassembler disassembler, MetadataFile module, EntityHandle handle, ITextOutput output)
		{
			switch (handle.Kind)
			{
				case HandleKind.TypeDefinition:
					disassembler.DisassembleType(module, (TypeDefinitionHandle)handle);
					break;
				case HandleKind.MethodDefinition:
					disassembler.DisassembleMethod(module, (MethodDefinitionHandle)handle);
					break;
				case HandleKind.FieldDefinition:
					disassembler.DisassembleField(module, (FieldDefinitionHandle)handle);
					break;
				case HandleKind.PropertyDefinition:
					disassembler.DisassembleProperty(module, (PropertyDefinitionHandle)handle);
					var propertyAccessors = module.Metadata.GetPropertyDefinition((PropertyDefinitionHandle)handle).GetAccessors();
					DisassembleAccessor(propertyAccessors.Getter);
					DisassembleAccessor(propertyAccessors.Setter);
					break;
				case HandleKind.EventDefinition:
					disassembler.DisassembleEvent(module, (EventDefinitionHandle)handle);
					var eventAccessors = module.Metadata.GetEventDefinition((EventDefinitionHandle)handle).GetAccessors();
					DisassembleAccessor(eventAccessors.Adder);
					DisassembleAccessor(eventAccessors.Remover);
					DisassembleAccessor(eventAccessors.Raiser);
					break;
				default:
					throw new NotSupportedException($"Cannot disassemble a {handle.Kind} handle.");
			}

			void DisassembleAccessor(MethodDefinitionHandle accessor)
			{
				if (accessor.IsNil)
					return;
				output.WriteLine();
				disassembler.DisassembleMethod(module, accessor);
			}
		}

#if DEBUG
		int ShowILAst(string assemblyFileName, TextWriter output, CommandLineApplication app)
		{
			if (MemberIdString != null && TypeName != null)
			{
				app.Error.WriteLine("The --type and --member options are mutually exclusive.");
				return ProgramExitCodes.EX_USAGE;
			}

			int transformCount = ILAstDumper.TransformCount;
			if (AfterTransformName != null
				&& !ILAstDumper.TryResolveTransformCount(AfterTransformName, out transformCount, out string transformError))
			{
				app.Error.WriteLine(transformError);
				return ProgramExitCodes.EX_USAGE;
			}

			CSharpDecompiler decompiler = GetDecompiler(assemblyFileName, out var settings);
			var mainModule = decompiler.TypeSystem.MainModule;
			var metadata = mainModule.MetadataFile.Metadata;
			IEnumerable<IMethod> methods;

			if (MemberIdString != null)
			{
				if (!TryResolveMembers(decompiler.TypeSystem, MemberIdString, out var handles, out string error))
				{
					Console.Error.WriteLine(error);
					return ProgramExitCodes.EX_DATAERR;
				}
				// The short form of an overloaded method names the whole group; dumping every
				// body beats picking one of them silently.
				var resolved = handles.Where(h => h.Kind == HandleKind.MethodDefinition).ToArray();
				if (resolved.Length == 0)
				{
					Console.Error.WriteLine($"'{MemberIdString}' does not name a method; ILAst exists for method bodies only.");
					return ProgramExitCodes.EX_DATAERR;
				}
				if (resolved.Length > 1)
				{
					Console.Error.WriteLine($"'{MemberIdString.Trim()}' names {resolved.Length} methods; the ILAst of each is written below.");
				}
				methods = resolved.Select(h => mainModule.GetDefinition((MethodDefinitionHandle)h)).ToArray();
			}
			else if (TypeName != null)
			{
				if (!TryResolveType(decompiler.TypeSystem, TypeName, out ITypeDefinition typeDefinition, out string error))
				{
					Console.Error.WriteLine(error);
					return ProgramExitCodes.EX_DATAERR;
				}
				// via the metadata handles, not ITypeDefinition.Methods: the latter drops every
				// method that has method semantics, i.e. all property and event accessors
				methods = metadata.GetTypeDefinition((TypeDefinitionHandle)typeDefinition.MetadataToken)
					.GetMethods().Select(mainModule.GetDefinition);
			}
			else
			{
				methods = metadata.MethodDefinitions.Select(mainModule.GetDefinition);
			}

			var textOutput = new PlainTextOutput(output);
			var dumper = new ILAstDumper();
			var errors = new List<DecompilerException>();
			foreach (var method in methods)
			{
				var error = dumper.WriteMethod(decompiler, settings, method, transformCount, textOutput, CancellationToken.None);
				if (error != null)
					errors.Add(error);
			}
			ReportDecompilationErrors(assemblyFileName, errors);
			return 0;
		}
#endif

		readonly List<DecompilerException> decompilationErrors = new();

		/// <summary>
		/// Lists what the decompiler could not handle. The output was still written - with the error
		/// text in place of the affected code - so this is the only sign anything went wrong, and
		/// <see cref="ExitCodeForDecompilationErrors"/> keeps it from passing silently in a script.
		/// </summary>
		void ReportDecompilationErrors(string assemblyFileName, IReadOnlyList<DecompilerException> errors)
		{
			if (errors.Count == 0)
				return;
			decompilationErrors.AddRange(errors);
			Console.Error.WriteLine($"While decompiling {assemblyFileName}:");
			foreach (string line in CSharpDecompiler.GetErrorSummaryLines(errors.Count))
			{
				Console.Error.WriteLine(line);
			}
			foreach (var error in errors)
			{
				Console.Error.WriteLine("  " + CSharpDecompiler.GetErrorHeadline(error));
			}
		}

		int ExitCodeForDecompilationErrors()
		{
			return decompilationErrors.Count == 0 || IgnoreDecompilationErrorsFlag ? 0 : ProgramExitCodes.EX_SOFTWARE;
		}

		ProjectId DecompileAsProject(string assemblyFileName, string projectFileName)
		{
			var module = LoadInputModule(assemblyFileName);
			var resolver = new UniversalAssemblyResolver(assemblyFileName, false, module.Metadata.DetectTargetFrameworkId());
			foreach (var path in (ReferencePaths ?? Array.Empty<string>()))
			{
				resolver.AddSearchDirectory(path);
			}
			var settings = GetSettings(module);
			var debugInfo = TryLoadPDB(module);
			// A WPF assembly keeps its XAML as BAML, so a project exported without converting it
			// back is missing every window and page it is made of.
			var bamlTypeSystem = new BamlDecompilerTypeSystem(module, resolver);
			var bamlSettings = new BamlDecompilerSettings {
				ThrowOnAssemblyResolveErrors = settings.ThrowOnAssemblyResolveErrors
			};
			WholeProjectDecompiler decompiler = new BamlAwareWholeProjectDecompiler(settings, resolver, resolver,
				debugInfo, bamlTypeSystem, bamlSettings);
			ProjectId projectId;
			using (var projectFileWriter = new StreamWriter(File.Create(projectFileName)))
				projectId = decompiler.DecompileProject(module, Path.GetDirectoryName(projectFileName), projectFileWriter);
			ReportDecompilationErrors(assemblyFileName, decompiler.Errors);
			return projectId;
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

			if (!TryResolveType(decompiler.TypeSystem, typeName, out ITypeDefinition typeDefinition, out string error))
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

			if (!TryResolveMembers(decompiler.TypeSystem, idOrToken, out var handles, out string error))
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
				output.WriteLine($"// '{CommentUtilities.EscapeSingleLineCommentContent(idOrToken.Trim())}' names {handles.Length} members; all of them are shown below.");
				foreach (var member in handles)
				{
					output.WriteLine("// " + CommentUtilities.EscapeSingleLineCommentContent(metadataFile.GetIdString(member)));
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

		/// <summary>
		/// Resolves a member reference supplied on the command line: either an XML
		/// documentation id string ("M:...", "P:...", "F:...", "E:..." or "T:...") or a
		/// metadata token in hexadecimal "0x06000005" form. Documentation id strings use
		/// the same syntax as the compiler-generated documentation files and the UI's
		/// --navigateto option.
		/// </summary>
		static bool TryResolveMember(IDecompilerTypeSystem typeSystem, string idOrToken, out EntityHandle handle, out string error)
		{
			if (!TryResolveMembers(typeSystem, idOrToken, out var handles, out error))
			{
				handle = default;
				return false;
			}
			handle = handles[0];
			return true;
		}

		/// <summary>
		/// As <see cref="TryResolveMember"/>, but reports every member the reference names. A
		/// documentation id written without a parameter list names an overload group, and the
		/// short form is what a user reaches for: spelling out the signature means knowing the
		/// overload count beforehand, which is the thing they came here to find out.
		/// </summary>
		static bool TryResolveMembers(IDecompilerTypeSystem typeSystem, string idOrToken, out ImmutableArray<EntityHandle> handles, out string error)
		{
			handles = ImmutableArray<EntityHandle>.Empty;
			error = null;
			string trimmed = idOrToken.Trim();

			if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			{
				if (!int.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int tokenValue))
				{
					error = $"'{trimmed}' is not a valid metadata token; expected a hexadecimal value like 0x06000005.";
					return false;
				}
				var metadata = typeSystem.MainModule.MetadataFile.Metadata;
				var candidate = MetadataTokens.EntityHandle(tokenValue);
				int rowNumber = tokenValue & 0x00ffffff;
				int rowCount = candidate.Kind switch {
					HandleKind.TypeDefinition => metadata.TypeDefinitions.Count,
					HandleKind.FieldDefinition => metadata.FieldDefinitions.Count,
					HandleKind.MethodDefinition => metadata.MethodDefinitions.Count,
					HandleKind.PropertyDefinition => metadata.PropertyDefinitions.Count,
					HandleKind.EventDefinition => metadata.EventDefinitions.Count,
					_ => 0,
				};
				if (rowNumber < 1 || rowNumber > rowCount)
				{
					error = $"Metadata token {trimmed} does not reference a type or member of this module.";
					return false;
				}
				handles = ImmutableArray.Create(candidate);
				return true;
			}

			var mainModule = typeSystem.MainModule.MetadataFile;
			ImmutableArray<EntityHandle> found;
			try
			{
				(_, found) = DocumentationIdSearch.Find(trimmed, new[] { mainModule });
			}
			catch (ReflectionNameParseException ex)
			{
				error = $"'{trimmed}' is not a valid documentation id string: {ex.Message}";
				return false;
			}
			if (found.IsEmpty)
			{
				// "It exists, but not here" is worth saying: naming the assembly it does live in
				// tells the user which one to point at, where a bare not-found leaves them
				// guessing whether they mistyped the id.
				if (ResolveElsewhere(typeSystem, trimmed) is { } elsewhere)
				{
					error = $"Member '{trimmed}' is defined in '{elsewhere.AssemblyName}', not in this module.";
					return false;
				}
				error = $"Member '{trimmed}' was not found in this module. Expected an XML documentation id string (e.g. \"M:System.String.Concat(System.String,System.String)\") or a metadata token (e.g. 0x06000005). The parameter list and generic arities may be left off.";
				return false;
			}
			handles = found;
			return true;
		}

		/// <summary>
		/// The module that defines the given id, when it is not the one being decompiled. Only an
		/// exact id is tried: the loose ladder exists to help someone name a member of the module
		/// in front of them, not to go hunting through its references.
		/// </summary>
		static IModule ResolveElsewhere(IDecompilerTypeSystem typeSystem, string idString)
		{
			try
			{
				var entity = IdStringProvider.FindEntity(idString, new SimpleTypeResolveContext(typeSystem.MainModule));
				if (entity != null && entity.ParentModule != typeSystem.MainModule)
					return entity.ParentModule;
			}
			catch (ReflectionNameParseException)
			{
			}
			return null;
		}

		/// <summary>
		/// Resolves a type name supplied on the command line to a single type definition.
		/// <para>
		/// Matching is a ladder of progressively looser rules, each requiring a unique hit:
		/// the engine's exact reflection-name lookup ("Ns.List`1"); then, against the input
		/// reduced to FullName shape (parsed via the reflection grammar, then arity- and
		/// nesting-separator-stripped), an exact FullName match ("Ns.List", "Ns.A`1+B`2"),
		/// a case-insensitive FullName match, a namespace-less simple-name match ("List"),
		/// and finally a trailing-segment-path match ("Dictionary.KeyCollection").
		/// </para>
		/// The first rule that matches exactly one type wins; a rule matching more than one
		/// stops the ladder and reports the ambiguity (the candidates) rather than guessing;
		/// no match at all yields a not-found message with name suggestions.
		/// </summary>
		static bool TryResolveType(IDecompilerTypeSystem typeSystem, string typeName, out ITypeDefinition typeDefinition, out string error)
		{
			typeDefinition = null;
			error = null;

			// Exact match on the reflection name. This is the canonical form printed by
			// --list-* (e.g. "Ns.List`1") and the only form that resolves generic types directly.
			var exact = typeSystem.FindType(new FullTypeName(typeName)).GetDefinition();
			if (exact != null)
			{
				typeDefinition = exact;
				return true;
			}

			var allTypes = typeSystem.MainModule.TypeDefinitions.ToList();

			// Reduce whatever spelling the user gave to the shape of ITypeDefinition.FullName
			// ('.'-separated, no `n arity). The grammar parser drops assembly qualification,
			// generic arguments and array/pointer/byref decorations so they cannot leak into the
			// comparison key; if the input is not a well-formed type name we match against it as-is.
			string normalized = TryNormalizeTypeName(typeName, out string parsed) ? parsed : typeName;

			// Arity- and separator-insensitive: "Ns.CachedPsiValue" finds "Ns.CachedPsiValue`1",
			// and any spelling of a nested generic ("Ns.A.B", "Ns.A`1+B`2") finds it.
			if (TrySingleMatch(allTypes, t => t.FullName == normalized, typeName, out typeDefinition, out error))
				return true;
			if (error != null)
				return false;

			// Case-insensitive variant of the same.
			if (TrySingleMatch(allTypes, t => string.Equals(t.FullName, normalized, StringComparison.OrdinalIgnoreCase),
				typeName, out typeDefinition, out error))
				return true;
			if (error != null)
				return false;

			// Simple name only, with the namespace omitted (e.g. "CachedPsiValue").
			if (TrySingleMatch(allTypes, t => string.Equals(t.Name, normalized, StringComparison.OrdinalIgnoreCase),
				typeName, out typeDefinition, out error))
				return true;
			if (error != null)
				return false;

			// Trailing segment path: "Dictionary.KeyCollection" finds
			// "System.Collections.Generic.Dictionary`2+KeyCollection". Matching whole '.'-separated
			// segments keeps "ReadOnlyDictionary.KeyCollection" from being treated as a match.
			string[] suffixSegments = normalized.Split('.');
			if (TrySingleMatch(allTypes, t => IsTrailingSegmentPath(t.FullName, suffixSegments),
				typeName, out typeDefinition, out error))
				return true;
			if (error != null)
				return false;

			error = FormatNotFound(typeName, allTypes);
			return false;
		}

		/// <summary>
		/// Returns true if <paramref name="suffixSegments"/> equals the trailing run of
		/// '.'-separated segments of <paramref name="fullName"/>. The comparison is on whole
		/// segments, so "Dictionary.KeyCollection" matches "...Generic.Dictionary.KeyCollection"
		/// but not "...ObjectModel.ReadOnlyDictionary.KeyCollection".
		/// </summary>
		static bool IsTrailingSegmentPath(string fullName, string[] suffixSegments)
		{
			string[] segments = fullName.Split('.');
			if (suffixSegments.Length > segments.Length)
				return false;
			int offset = segments.Length - suffixSegments.Length;
			for (int i = 0; i < suffixSegments.Length; i++)
			{
				if (!string.Equals(segments[offset + i], suffixSegments[i], StringComparison.Ordinal))
					return false;
			}
			return true;
		}

		/// <summary>
		/// Parses a type name in any reflection-grammar spelling and reduces it to the shape of
		/// <see cref="INamedElement.FullName"/>. Assembly qualification, generic arguments and
		/// array/pointer/byref decorations are dropped by the parser; the remaining arity
		/// suffixes (<c>`n</c>) are then removed and the nested-type separator <c>+</c> is
		/// replaced with <c>.</c>. Returns false when the input is not a well-formed type name.
		/// </summary>
		static bool TryNormalizeTypeName(string typeName, out string normalized)
		{
			normalized = null;
			// Fully qualified: the ILSpyCmdProgram.TypeName option property shadows the type name.
			if (!System.Reflection.Metadata.TypeName.TryParse(typeName, out System.Reflection.Metadata.TypeName parsed))
				return false;

			// Peel decorations down to the underlying type definition: arrays, pointers and
			// byrefs expose an element type, and a constructed generic exposes its open definition.
			while (parsed.IsArray || parsed.IsPointer || parsed.IsByRef)
				parsed = parsed.GetElementType();
			if (parsed.IsConstructedGenericType)
				parsed = parsed.GetGenericTypeDefinition();

			// parsed.FullName is now free of assembly and generic-argument noise; only the arity
			// suffixes and '+' separators still differ from ITypeDefinition.FullName.
			var sb = new System.Text.StringBuilder(parsed.FullName.Length);
			string reflectionName = parsed.FullName;
			int i = 0;
			while (i < reflectionName.Length)
			{
				char c = reflectionName[i];
				if (c == '`')
				{
					i++;
					while (i < reflectionName.Length && char.IsDigit(reflectionName[i]))
						i++;
				}
				else
				{
					sb.Append(c == '+' ? '.' : c);
					i++;
				}
			}
			normalized = sb.ToString();
			return true;
		}

		/// <summary>
		/// Selects the single type definition matching <paramref name="predicate"/>. Sets
		/// <paramref name="error"/> when the predicate matches more than one type so the caller
		/// can report the ambiguity instead of silently picking one.
		/// </summary>
		static bool TrySingleMatch(IReadOnlyList<ITypeDefinition> allTypes, Func<ITypeDefinition, bool> predicate, string typeName, out ITypeDefinition typeDefinition, out string error)
		{
			typeDefinition = null;
			error = null;
			var matches = allTypes.Where(predicate).ToList();
			if (matches.Count == 1)
			{
				typeDefinition = matches[0];
				return true;
			}
			if (matches.Count > 1)
			{
				error = $"The type name '{typeName}' is ambiguous between:{Environment.NewLine}"
					+ string.Join(Environment.NewLine, matches.Select(t => "    " + ControlCharEscaping.EscapeControlCharsIfNeeded(t.FullTypeName.ReflectionName, StderrIsTerminal)))
					+ $"{Environment.NewLine}Specify the full reflection name (including the `n generic-arity suffix).";
			}
			return false;
		}

		static string FormatNotFound(string typeName, IReadOnlyList<ITypeDefinition> allTypes)
		{
			var message = $"Could not find a type named '{typeName}'.";

			// Suggest types whose name contains the requested simple name (case-insensitive).
			int lastDot = typeName.LastIndexOf('.');
			string simpleName = lastDot >= 0 ? typeName.Substring(lastDot + 1) : typeName;
			int backtick = simpleName.IndexOf('`');
			if (backtick >= 0)
				simpleName = simpleName.Substring(0, backtick);

			// Prefer types whose simple name contains the requested name; if a typo means
			// nothing contains it, fall back to a subsequence match (the requested letters
			// appearing in order), which still catches names with a dropped character.
			var suggestions = SelectSuggestions(allTypes,
				t => t.Name.IndexOf(simpleName, StringComparison.OrdinalIgnoreCase) >= 0);
			if (suggestions.Count == 0)
				suggestions = SelectSuggestions(allTypes, t => IsSubsequence(simpleName, t.Name));

			if (suggestions.Count > 0)
			{
				message += $"{Environment.NewLine}Did you mean one of the following?{Environment.NewLine}"
					+ string.Join(Environment.NewLine, suggestions.Select(n => "    " + ControlCharEscaping.EscapeControlCharsIfNeeded(n, StderrIsTerminal)));
			}
			return message;
		}

		static List<string> SelectSuggestions(IReadOnlyList<ITypeDefinition> allTypes, Func<ITypeDefinition, bool> predicate)
		{
			return allTypes
				.Where(predicate)
				.Select(t => t.FullTypeName.ReflectionName)
				.Distinct()
				.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
				.Take(10)
				.ToList();
		}

		/// <summary>
		/// Returns true if every character of <paramref name="value"/> appears in
		/// <paramref name="text"/> in order (case-insensitively), allowing gaps.
		/// </summary>
		static bool IsSubsequence(string value, string text)
		{
			int i = 0;
			foreach (char c in text)
			{
				if (i < value.Length && char.ToUpperInvariant(c) == char.ToUpperInvariant(value[i]))
					i++;
			}
			return i == value.Length;
		}

		int GeneratePdbForAssembly(string assemblyFileName, string pdbFileName, CommandLineApplication app)
		{
			// PDB generation works on the metadata as it is stored, so no WinRT projections here.
			var module = LoadInputModule(assemblyFileName, applyWinRTProjections: false);

			if (!PortablePdbWriter.HasCodeViewDebugDirectoryEntry(module))
			{
				app.Error.WriteLine($"Cannot create PDB file for {assemblyFileName}, because it does not contain a PE Debug Directory Entry of type 'CodeView'.");
				return ProgramExitCodes.EX_DATAERR;
			}

			using (FileStream stream = new FileStream(pdbFileName, FileMode.Create, FileAccess.Write))
			{
				var decompiler = GetDecompiler(assemblyFileName);
				new PortablePdbWriter().WritePdb(module, decompiler, GetSettings(module), stream);
			}

			return 0;
		}

		int DumpPackageAssemblies(string packageFileName, string outputDirectory, CommandLineApplication app)
		{
			using (var memoryMappedPackage = MemoryMappedFile.CreateFromFile(packageFileName, FileMode.Open, null, 0, MemoryMappedFileAccess.Read))
			{
				using (var packageView = memoryMappedPackage.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
				{
					if (!SingleFileBundle.IsBundle(packageView, out long bundleHeaderOffset))
					{
						app.Error.WriteLine($"Cannot dump assembiles for {packageFileName}, because it is not a single file bundle.");
						return ProgramExitCodes.EX_DATAERR;
					}

					var manifest = SingleFileBundle.ReadManifest(packageView, bundleHeaderOffset);
					// Every output path is resolved before anything is written, so that a numbered name
					// for a colliding entry never takes the path of an entry that comes later.
					var plannedEntries = new List<(SingleFileBundle.Entry Entry, string Target)>();
					string outputDirectoryPrefix = Path.EndsInDirectorySeparator(outputDirectory) ? outputDirectory : outputDirectory + Path.DirectorySeparatorChar;
					foreach (var entry in manifest.Entries)
					{
						// Rooted names and names with NUL are refused before resolving. Otherwise the resolved
						// path decides, since ".." segments and platform path normalization only show up there.
						// The comparison is ordinal, so a name that leaves the directory and re-enters it with
						// different casing is refused.
						string target = entry.RelativePath.Contains('\0') || Path.IsPathRooted(entry.RelativePath)
							? null
							: Path.GetFullPath(Path.Combine(outputDirectory, entry.RelativePath));
						if (target == null || !target.StartsWith(outputDirectoryPrefix, StringComparison.Ordinal))
						{
							string entryName = ControlCharEscaping.EscapeControlCharsIfNeeded(entry.RelativePath, StderrIsTerminal);
							app.Error.WriteLine($"Skipping single-file entry '{entryName}' because it might refer to a location outside of the bundle output directory.");
							continue;
						}
						plannedEntries.Add((entry, target));
					}
					var entryTargets = plannedEntries.Select(e => e.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
					var writtenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					var collisionSuffixes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
					foreach (var (entry, originalTarget) in plannedEntries)
					{
						Stream contents;
						if (entry.CompressedSize == 0)
						{
							contents = new UnmanagedMemoryStream(packageView.SafeMemoryMappedViewHandle, entry.Offset, entry.Size);
						}
						else
						{
							Stream compressedStream = new UnmanagedMemoryStream(packageView.SafeMemoryMappedViewHandle, entry.Offset, entry.CompressedSize);
							Stream decompressedStream = new MemoryStream((int)entry.Size);
							using (var deflateStream = new DeflateStream(compressedStream, CompressionMode.Decompress))
							{
								deflateStream.CopyTo(decompressedStream);
							}

							if (decompressedStream.Length != entry.Size)
							{
								string entryName = ControlCharEscaping.EscapeControlCharsIfNeeded(entry.RelativePath, StderrIsTerminal);
								app.Error.WriteLine($"Corrupted single-file entry '{entryName}'. Declared decompressed size '{entry.Size}' is not the same as actual decompressed size '{decompressedStream.Length}'.");
								return ProgramExitCodes.EX_DATAERR;
							}

							decompressedStream.Seek(0, SeekOrigin.Begin);
							contents = decompressedStream;
						}

						string target = originalTarget;
						if (!writtenFiles.Add(target))
						{
							string targetDirectory = Path.GetDirectoryName(originalTarget);
							string fileName = Path.GetFileNameWithoutExtension(originalTarget);
							string extension = Path.GetExtension(originalTarget);
							if (!collisionSuffixes.TryGetValue(originalTarget, out int suffix))
								suffix = 2;
							do
							{
								target = Path.Combine(targetDirectory, $"{fileName}.{suffix++}{extension}");
							} while (entryTargets.Contains(target) || !writtenFiles.Add(target));
							collisionSuffixes[originalTarget] = suffix;
							string entryName = ControlCharEscaping.EscapeControlCharsIfNeeded(entry.RelativePath, StderrIsTerminal);
							string outputName = ControlCharEscaping.EscapeControlCharsIfNeeded(target, StderrIsTerminal);
							app.Error.WriteLine($"Single-file entry '{entryName}' maps to an existing output file; writing it to '{outputName}' instead.");
						}
						Directory.CreateDirectory(Path.GetDirectoryName(target));
						using (var fileStream = File.Create(target))
						{
							contents.CopyTo(fileStream);
						}
					}
				}
			}

			return 0;
		}

		int DumpPdb(string assemblyFileName, TextWriter output, CommandLineApplication app)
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
				app.Error.WriteLine(ex.Message);
				return ProgramExitCodes.EX_NOINPUT;
			}
			return 0;
		}

		IDebugInfoProvider TryLoadPDB(PEFile module)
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
