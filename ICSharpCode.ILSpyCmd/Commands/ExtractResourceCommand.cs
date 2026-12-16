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
using System.Threading;

using ICSharpCode.BamlDecompiler;
using ICSharpCode.Decompiler.Util;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Extracts one embedded resource by the name <see cref="ListResourcesCommand"/> prints for it.
	/// A BAML resource is decompiled to XAML, anything else is written as it is stored.
	/// </summary>
	sealed class ExtractResourceCommand : DecompilerCommand
	{
		public string ResourceName { get; set; }

		public static Command CreateVerb()
		{
			var name = new Argument<string>("name") {
				Description = "The resource to extract, as printed by 'decompile resources list'.",
			};
			return SharedOptions.Verb("extract",
				"Extract a single resource by name. Resources whose name ends with '.baml' are decompiled to XAML.",
				result => new ExtractResourceCommand { ResourceName = result.GetValue(name) },
				[name],
				SharedOptions.References, SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName => ExtractResource(fileName, ResourceName, Console.Out, outputDirectory));
		}

		int ExtractResource(string assemblyFileName, string resourceName, TextWriter output, string outputDirectory)
		{
			var module = LoadInputModule(assemblyFileName);
			if (!ResourceExtensions.TryGetResource(module, resourceName, out object value))
			{
				Console.Error.WriteLine($"Resource '{resourceName}' not found.");
				Console.Error.WriteLine("Available resources:");
				foreach (var p in ResourceExtensions.EnumerateResourcePaths(module))
					Console.Error.WriteLine("  " + p);
				return ProgramExitCodes.EX_DATAERR;
			}

			bool isBaml = resourceName.EndsWith(".baml", StringComparison.OrdinalIgnoreCase);
			if (isBaml && value is byte[] bamlBytes)
			{
				var resolver = CreateResolver(assemblyFileName, module);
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
	}
}
