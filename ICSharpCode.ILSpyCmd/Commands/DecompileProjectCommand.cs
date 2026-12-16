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

using System.Collections.Generic;
using System.CommandLine;
using System.IO;

using ICSharpCode.BamlDecompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Solution;
using ICSharpCode.Decompiler.Util;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Decompiles each input assembly as a compilable project, one source file per type; several
	/// assemblies get a project directory each and a solution that ties them together.
	/// </summary>
	sealed class DecompileProjectCommand : DecompilerCommand
	{
		public static Command CreateVerb()
		{
			return SharedOptions.Verb("project",
				"Decompile assemblies as compilable projects, one source file per type. Requires the output directory option.",
				result => new DecompileProjectCommand { NestedDirectories = result.GetValue(SharedOptions.NestedDirectories) },
				[SharedOptions.NestedDirectories],
				SharedOptions.Settings, SharedOptions.IgnoreErrors, SharedOptions.References, SharedOptions.Pdb,
				SharedOptions.Bundle);
		}

		protected override bool RequiresOutputDirectory => true;

		protected override int Execute(string outputDirectory)
		{
			if (InputAssemblyNames.Length == 1)
			{
				string projectName = Path.GetFileNameWithoutExtension(InputAssemblyNames[0]);
				string projectFileName = Path.Combine(outputDirectory, PathUtilities.CleanUpFileName(projectName, ".csproj"));
				DecompileAsProject(InputAssemblyNames[0], projectFileName);
				return 0;
			}
			var projects = new List<ProjectItem>();
			foreach (var file in InputAssemblyNames)
			{
				string projectName = Path.GetFileNameWithoutExtension(file);
				string projectDirectoryName = PathUtilities.CleanUpDirectoryName(projectName);
				string projectFileName = Path.Combine(outputDirectory, projectDirectoryName,
					PathUtilities.CleanUpFileName(projectName, ".csproj"));
				Directory.CreateDirectory(Path.GetDirectoryName(projectFileName));
				ProjectId projectId = DecompileAsProject(file, projectFileName);
				projects.Add(new ProjectItem(projectFileName, projectId.PlatformName, projectId.Guid, projectId.TypeGuid));
			}
			SolutionCreator.WriteSolutionFile(Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(outputDirectory) + ".sln"), projects);
			return 0;
		}

		ProjectId DecompileAsProject(string assemblyFileName, string projectFileName)
		{
			var module = LoadInputModule(assemblyFileName);
			var resolver = CreateResolver(assemblyFileName, module);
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
	}
}
