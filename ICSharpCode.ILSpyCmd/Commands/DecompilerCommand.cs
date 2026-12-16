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
using System.IO;

using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// A request that needs the decompiler's view of the module: its type system, the decompiler
	/// settings, and the assembly resolver for its references.
	/// </summary>
	abstract class DecompilerCommand : ModuleCommand
	{
		public LanguageVersion LanguageVersion { get; set; } = LanguageVersion.Latest;

		public string ILSpySettingsFile { get; set; }

		public string[] DecompilerSettingOverrides { get; set; } = Array.Empty<string>();

		public string[] ReferencePaths { get; set; }

		public bool IgnoreDecompilationErrorsFlag { get; set; }

		public bool RemoveDeadCode { get; set; }

		public bool RemoveDeadStores { get; set; }

		public bool NestedDirectories { get; set; }

		public override string ValidateUsage()
		{
			if (base.ValidateUsage() is { } usageError)
				return usageError;
			if (ILSpySettingsFile != null && !File.Exists(ILSpySettingsFile))
				return $"File '{ILSpySettingsFile}' does not exist!";
			foreach (string path in ReferencePaths ?? Array.Empty<string>())
			{
				if (!Directory.Exists(path))
					return $"Directory '{path}' does not exist!";
			}
			return null;
		}

		protected DecompilerSettings GetSettings(PEFile module)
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

		/// <summary>The resolver for the references of <paramref name="module"/>, searching the --referencepath directories too.</summary>
		protected UniversalAssemblyResolver CreateResolver(string assemblyFileName, PEFile module)
		{
			var resolver = new UniversalAssemblyResolver(assemblyFileName, false, module.Metadata.DetectTargetFrameworkId());
			foreach (var path in (ReferencePaths ?? Array.Empty<string>()))
			{
				resolver.AddSearchDirectory(path);
			}
			return resolver;
		}

		protected CSharpDecompiler GetDecompiler(string assemblyFileName) => GetDecompiler(assemblyFileName, out _);

		protected CSharpDecompiler GetDecompiler(string assemblyFileName, out DecompilerSettings settings)
		{
			var module = LoadInputModule(assemblyFileName);
			var resolver = CreateResolver(assemblyFileName, module);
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

		readonly List<DecompilerException> decompilationErrors = new();

		/// <summary>
		/// Lists what the decompiler could not handle. The output was still written - with the error
		/// text in place of the affected code - so this is the only sign anything went wrong, and
		/// <see cref="ExitCodeAfterExecution"/> keeps it from passing silently in a script.
		/// </summary>
		protected void ReportDecompilationErrors(string assemblyFileName, IReadOnlyList<DecompilerException> errors)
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

		protected override int ExitCodeAfterExecution =>
			decompilationErrors.Count == 0 || IgnoreDecompilationErrorsFlag ? 0 : ProgramExitCodes.EX_SOFTWARE;
	}
}
