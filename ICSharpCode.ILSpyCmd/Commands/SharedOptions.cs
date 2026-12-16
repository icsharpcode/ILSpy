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
using System.CommandLine.Parsing;
using System.Linq;

using ICSharpCode.Decompiler.TypeSystem;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Options that are accepted together, and the request class whose properties they fill.
	/// A verb adds the sets that apply to it and binds exactly those.
	/// </summary>
	sealed class OptionSet
	{
		readonly Type commandType;
		readonly Action<ParseResult, ILSpyCmdCommand> bind;
		readonly Option[] options;

		OptionSet(Type commandType, Action<ParseResult, ILSpyCmdCommand> bind, Option[] options)
		{
			this.commandType = commandType;
			this.bind = bind;
			this.options = options;
		}

		public static OptionSet For<TCommand>(Action<ParseResult, TCommand> bind, params Option[] options)
			where TCommand : ILSpyCmdCommand
		{
			return new OptionSet(typeof(TCommand), (result, command) => bind(result, (TCommand)command), options);
		}

		public bool AppliesTo(ILSpyCmdCommand command) => commandType.IsInstanceOfType(command);

		public void AddTo(Command command)
		{
			foreach (Option option in options)
				command.Options.Add(option);
		}

		public void Bind(ParseResult result, ILSpyCmdCommand command) => bind(result, command);
	}

	/// <summary>
	/// The part of the command line that more than one command has: the input files, the options
	/// several verbs accept under one spelling, and how a verb is put together from them. Each
	/// of these options exists once and is added to every command that accepts it.
	/// </summary>
	static class SharedOptions
	{
		public static string DecompilerVersion => "ilspycmd: " + typeof(SharedOptions).Assembly.GetName().Version.ToString() +
				Environment.NewLine
				+ "ICSharpCode.Decompiler: " +
				typeof(FullTypeName).Assembly.GetName().Version.ToString();

		/// <summary>A switch that takes no value; "-p true" leaves "true" to the positional argument.</summary>
		public static Option<bool> Flag(string name, string alias, string description)
		{
			return new Option<bool>(name, alias is null ? [] : [alias]) {
				Description = description,
				Arity = ArgumentArity.Zero,
			};
		}

		public static Option<string> Value(string name, string alias, string helpName, string description)
		{
			return new Option<string>(name, alias is null ? [] : [alias]) {
				Description = description,
				HelpName = helpName,
			};
		}

		/// <summary>One value per occurrence, repeat the option for more.</summary>
		public static Option<string[]> Values(string name, string alias, string helpName, string description)
		{
			return new Option<string[]>(name, alias is null ? [] : [alias]) {
				Description = description,
				HelpName = helpName,
			};
		}

		/// <summary>
		/// The input files. Every command gets an argument of its own: the help of a verb leaves
		/// out the arguments of the commands above it, which it could not do if they were its own.
		/// </summary>
		public static Argument<string[]> CreateInputAssemblyNames()
		{
			var argument = new Argument<string[]>("Assembly file name(s)") {
				Description = "The list of assemblies that is being decompiled. This argument is mandatory.",
				Arity = ArgumentArity.OneOrMore,
			};
			// A token the parser does not know as an option ends up in the positional argument;
			// reporting it as an option mistake is what the user meant by the leading dash.
			argument.Validators.Add(result => {
				foreach (Token token in result.Tokens)
				{
					if (token.Value.StartsWith('-'))
						result.AddError($"Unrecognized option '{token.Value}'");
				}
			});
			return argument;
		}

		// Declared on the root command only: a recursive option is valid on every verb below it.
		public static readonly Option<string> OutputDirectory = new("--outputdir", "-o") {
			Description = "The output directory, if omitted decompiler output is written to standard out.",
			HelpName = "directory",
			Recursive = true,
		};
		public static readonly Option<bool> DisableUpdateCheck = new("--disable-updatecheck") {
			Description = "If using ilspycmd in a tight loop or fully automated scenario, you might want to disable the automatic update check.",
			Arity = ArgumentArity.Zero,
			Recursive = true,
		};

		public static readonly Option<string> TypeName = Value("--type", "-t", "type-name",
			"The fully qualified name of the type to decompile.");
		public static readonly Option<string> MemberIdString = Value("--member", "-m", "doc-id-or-token",
			"The single member to decompile: an XML documentation id string (e.g. \"M:System.String.Concat(System.String,System.String)\", as also accepted by the UI's --navigateto option) or a metadata token (e.g. 0x06000005).");
		public static readonly Option<bool> UsePdb = Flag("--use-varnames-from-pdb", "-usepdb",
			"Use variable names from the PDB next to the assembly, or from the file attached as -usepdb:<file> or --use-varnames-from-pdb=<file>. A following bare token is an input file, not the PDB.");
		// The PDB file name is only ever attached with ':' or '='. Modelled as a zero-or-one value
		// on the switch itself, System.CommandLine would also take the next bare token
		// ("-usepdb sample.dll" would read the assembly as the PDB), so the switch is a flag and
		// RewriteAttachedPdbFile routes the attached spellings to this option before parsing.
		public static readonly Option<string> UsePdbFile = new("--use-varnames-from-pdb-file") {
			Hidden = true,
		};
		public static readonly Option<Decompiler.CSharp.LanguageVersion> LanguageVersion = new("--languageversion", "-lv") {
			Description = "C# Language version: " + string.Join(", ", Enum.GetNames<Decompiler.CSharp.LanguageVersion>()),
			HelpName = "version",
			DefaultValueFactory = _ => Decompiler.CSharp.LanguageVersion.Latest,
		};
		public static readonly Option<string> ILSpySettingsFile = Value("--ilspy-settingsfile", null, "path",
			"Path to an ILSpy settings file.");
		public static readonly Option<string[]> DecompilerSettingOverrides = Values("--decompiler-setting", "-ds", "name=value",
			"Set a decompiler setting. Use multiple times to set multiple settings.");
		public static readonly Option<string[]> ReferencePaths = Values("--referencepath", "-r", "path",
			"Path to a directory containing dependencies of the assembly that is being decompiled.");
		public static readonly Option<bool> IgnoreDecompilationErrors = Flag("--ignore-decompilation-errors", null,
			"Exit with success even when parts of the assembly could not be decompiled. " +
			"The affected code carries the error text in the output and the failures are listed on stderr either way; " +
			"only the exit status changes.");
		public static readonly Option<bool> RemoveDeadCode = Flag("--no-dead-code", null, "Remove dead code.");
		public static readonly Option<bool> RemoveDeadStores = Flag("--no-dead-stores", null, "Remove dead stores.");
		public static readonly Option<string> BundleEntryName = Value("--bundle-entry", null, "name",
			"The assembly inside a single-file bundle (or other package) to work on, as printed when such a file is passed without this option. Ignored for input files that are not packages.");
		public static readonly Option<bool> NestedDirectories = Flag("--nested-directories", null,
			"Use nested directories for namespaces.");

		public static readonly OptionSet Selection = OptionSet.For<EntitySelectionCommand>((result, command) => {
			command.TypeName = result.GetValue(TypeName);
			command.MemberIdString = result.GetValue(MemberIdString);
		}, TypeName, MemberIdString);

		public static readonly OptionSet Pdb = OptionSet.For<ModuleCommand>((result, command) => {
			command.InputPDBFile = (result.GetValue(UsePdb) || result.GetResult(UsePdbFile) != null, result.GetValue(UsePdbFile));
		}, UsePdb, UsePdbFile);

		public static readonly OptionSet Settings = OptionSet.For<DecompilerCommand>((result, command) => {
			command.LanguageVersion = result.GetValue(LanguageVersion);
			command.ILSpySettingsFile = result.GetValue(ILSpySettingsFile);
			command.DecompilerSettingOverrides = result.GetValue(DecompilerSettingOverrides);
			command.RemoveDeadCode = result.GetValue(RemoveDeadCode);
			command.RemoveDeadStores = result.GetValue(RemoveDeadStores);
		}, LanguageVersion, ILSpySettingsFile, DecompilerSettingOverrides, RemoveDeadCode, RemoveDeadStores);

		public static readonly OptionSet IgnoreErrors = OptionSet.For<DecompilerCommand>((result, command) => {
			command.IgnoreDecompilationErrorsFlag = result.GetValue(IgnoreDecompilationErrors);
		}, IgnoreDecompilationErrors);

		public static readonly OptionSet References = OptionSet.For<DecompilerCommand>((result, command) => {
			command.ReferencePaths = result.GetValue(ReferencePaths);
		}, ReferencePaths);

		public static readonly OptionSet Bundle = OptionSet.For<ModuleCommand>((result, command) => {
			command.BundleEntryName = result.GetValue(BundleEntryName);
		}, BundleEntryName);

		public static readonly OptionSet[] AllSets = [Selection, Pdb, Settings, IgnoreErrors, References, Bundle];

		/// <summary>Fills in what every request has: the input files and the root command's recursive options.</summary>
		public static void BindInput(ParseResult result, ILSpyCmdCommand command, Argument<string[]> inputAssemblyNames)
		{
			command.InputAssemblyNames = result.GetValue(inputAssemblyNames);
			command.OutputDirectory = result.GetValue(OutputDirectory);
			command.DisableUpdateCheck = result.GetValue(DisableUpdateCheck);
		}

		/// <summary>
		/// A verb: its own arguments and options, then the input files, then the option sets that
		/// apply to it. An argument of its own therefore comes before the input files on the
		/// command line.
		/// </summary>
		/// <param name="create">Creates the request and fills in what the verb's own symbols supply.</param>
		public static Command Verb<TCommand>(string name, string description, Func<ParseResult, TCommand> create,
			Symbol[] ownSymbols, params OptionSet[] sets)
			where TCommand : ILSpyCmdCommand
		{
			var verb = new Command(name, description);
			foreach (Symbol symbol in ownSymbols)
			{
				if (symbol is Argument argument)
					verb.Arguments.Add(argument);
				else
					verb.Options.Add((Option)symbol);
			}
			Argument<string[]> inputAssemblyNames = CreateInputAssemblyNames();
			verb.Arguments.Add(inputAssemblyNames);
			foreach (OptionSet set in sets)
				set.AddTo(verb);
			verb.SetAction((result, cancellationToken) => {
				TCommand command = create(result);
				BindInput(result, command, inputAssemblyNames);
				foreach (OptionSet set in sets)
					set.Bind(result, command);
				return command.RunAsync();
			});
			return verb;
		}

		/// <summary>
		/// A command that only groups verbs. Named without one of them, it says which verbs
		/// there are instead of doing anything.
		/// </summary>
		public static Command Group(string name, string description, params Command[] verbs)
		{
			var group = new Command(name, description);
			foreach (Command verb in verbs)
				group.Subcommands.Add(verb);
			group.SetAction(result => {
				Console.Error.WriteLine($"'{name}' needs a command: {string.Join(", ", verbs.Select(verb => verb.Name))}.");
				return ProgramExitCodes.EX_USAGE;
			});
			return group;
		}

		/// <summary>
		/// "-usepdb:file", "-usepdb=file" and the long spellings become the hidden file option, with
		/// the delimiter kept. Every other token stays as it is, including a bare "-usepdb" that
		/// follows an option taking a value: that is the option's value, as it always was.
		/// </summary>
		public static string[] RewriteAttachedPdbFile(string[] args)
		{
			string[] spellings = [UsePdb.Name, .. UsePdb.Aliases];
			return args.Select(arg => {
				foreach (string spelling in spellings)
				{
					if (arg.Length > spelling.Length && arg.StartsWith(spelling, StringComparison.Ordinal) && arg[spelling.Length] is ':' or '=')
						return UsePdbFile.Name + arg[spelling.Length..];
				}
				return arg;
			}).ToArray();
		}
	}
}
