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
using System.IO;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Lists the embedded resources of the module. Entries inside .resources containers are
	/// listed individually as "container/entry".
	/// </summary>
	sealed class ListResourcesCommand : ModuleCommand
	{
		public static Command CreateVerb()
		{
			return SharedOptions.Verb("list",
				"List all embedded resources of assemblies. Entries inside .resources containers are listed individually as '<container>/<entry>'.",
				result => new ListResourcesCommand(), [],
				SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName =>
				WithOutput(outputDirectory, Path.GetFileNameWithoutExtension(fileName) + ".resources.txt", output => ListResources(fileName, output)));
		}

		int ListResources(string assemblyFileName, TextWriter output)
		{
			var module = LoadInputModule(assemblyFileName);
			foreach (var path in ResourceExtensions.EnumerateResourcePaths(module))
			{
				output.WriteLine(path);
			}
			return 0;
		}
	}
}
