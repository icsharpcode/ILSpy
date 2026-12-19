// Copyright (c) 2026 AlphaSierraPapa for the SharpDevelop Team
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

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;

using ICSharpCode.ILSpyX.FileLoaders;

using McMaster.Extensions.CommandLineUtils;

namespace ICSharpCode.ILSpy.AppEnv
{
	public sealed class CommandLineArguments
	{
		/// <summary>
		/// The files to load, as absolute paths: the positional arguments, with the ones that
		/// are wildcard patterns replaced by the files they match.
		/// </summary>
		public List<string> AssembliesToLoad = new();
		/// <summary>The wildcard patterns that matched no file ILSpy can open.</summary>
		public List<string> UnmatchedPatterns = new();
		/// <summary>The wildcard patterns that were not expanded, with the reason.</summary>
		public List<RejectedInputPattern> RejectedPatterns = new();
		/// <summary>
		/// Whether <see cref="AssembliesToLoad"/> has more files than were named on the command
		/// line, that is, whether a wildcard pattern added files the user did not name.
		/// </summary>
		public bool PatternsExpanded;
		public bool? SingleInstance;
		public string NavigateTo;
		public string Search;
		public string Language;
		public bool NoActivate;
		public string ConfigFile;
		public string InstanceId;

		public CommandLineApplication ArgumentsParser { get; }

		CommandLineArguments(CommandLineApplication app)
		{
			ArgumentsParser = app;
		}

		/// <summary>
		/// Arguments that did not come from a command line of this process: the ones another
		/// instance parsed, expanded and forwarded.
		/// </summary>
		internal CommandLineArguments()
		{
		}

		public static CommandLineArguments Create(IEnumerable<string> arguments)
		{
			return Create(arguments, Environment.CurrentDirectory);
		}

		/// <param name="baseDirectory">The directory that relative file arguments and patterns are resolved against.</param>
		internal static CommandLineArguments Create(IEnumerable<string> arguments, string baseDirectory)
		{
			var app = new CommandLineApplication {
				ResponseFileHandling = ResponseFileHandling.ParseArgsAsLineSeparated,
				UnrecognizedArgumentHandling = UnrecognizedArgumentHandling.CollectAndContinue
			};
			app.HelpOption();

			var instance = new CommandLineArguments(app);

			try
			{
				var oForceNewInstance = app.Option("--newinstance",
					"Start a new instance of ILSpy even if the user configuration is set to single-instance",
					CommandOptionType.NoValue);

				var oNavigateTo = app.Option<string>("-n|--navigateto <TYPENAME>",
					"Navigates to the member specified by the given ID string.",
					CommandOptionType.SingleValue);

				var oSearch = app.Option<string>("-s|--search <SEARCHTERM>",
					"Search for t:TypeName, m:Member or c:Constant.",
					CommandOptionType.SingleValue);

				var oLanguage = app.Option<string>("-l|--language <LANGUAGEIDENTIFIER>",
					"Selects the specified language.",
					CommandOptionType.SingleValue);

				var oConfig = app.Option<string>("-c|--config <CONFIGFILENAME>",
					"Provide a specific configuration file.",
					CommandOptionType.SingleValue);

				var oNoActivate = app.Option("--noactivate",
					"Do not activate the existing ILSpy instance.",
					CommandOptionType.NoValue);

				var oInstanceId = app.Option<string>("--instanceid <NAME>",
					"Only reuse a running ILSpy instance whose identity (its executable, or its own --instanceid) matches NAME; otherwise start a separate instance.",
					CommandOptionType.SingleValue);

				var files = app.Argument("Assemblies",
					"Assemblies to load. The wildcards *, ? and ** (any number of directories) are expanded; [ and ] are ordinary characters.",
					multipleValues: true);

				app.Parse(arguments.ToArray());

				if (oForceNewInstance.HasValue())
					instance.SingleInstance = false;

				instance.NavigateTo = oNavigateTo.ParsedValue;
				instance.Search = oSearch.ParsedValue;
				instance.Language = oLanguage.ParsedValue;
				instance.ConfigFile = oConfig.ParsedValue;
				instance.InstanceId = oInstanceId.ParsedValue;

				if (oNoActivate.HasValue())
					instance.NoActivate = true;

				// Only the positional arguments are files. An option value can contain a '*'
				// ("-s m:*Foo") and is not a path.
				var inputs = files.Values.Where(file => !string.IsNullOrWhiteSpace(file)).ToList();
				var expansion = InputPathExpander.Expand(inputs, baseDirectory);
				instance.AssembliesToLoad.AddRange(expansion.Files);
				instance.UnmatchedPatterns.AddRange(expansion.Unmatched);
				instance.RejectedPatterns.AddRange(expansion.Rejected);
				// An argument that is no pattern contributes one file, an unmatched or rejected
				// pattern contributes none.
				instance.PatternsExpanded = expansion.Files.Count > inputs.Count - expansion.Unmatched.Count - expansion.Rejected.Count;
			}
			catch (Exception)
			{
				// Intentionally swallowed: we want startup to never throw on bad args.
			}

			return instance;
		}
	}
}