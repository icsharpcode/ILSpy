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
using System.Linq;

using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.TypeSystem;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>Lists the types of the module, one line per type, filtered by kind.</summary>
	sealed class ListTypesCommand : DecompilerCommand
	{
		/// <summary>
		/// The kinds to list, in any spelling <see cref="TypesParser.ParseSelection"/> accepts.
		/// Empty lists every kind.
		/// </summary>
		public string[] EntityTypes { get; set; } = [];

		public static Command CreateVerb()
		{
			var kinds = SharedOptions.Values("--kind", null, "entity-type(s)",
				"The kinds of types to list: c(lass), i(nterface), s(truct), d(elegate), e(num). Every kind when omitted.");
			return SharedOptions.Verb("list", "List the types of assemblies.",
				result => new ListTypesCommand { EntityTypes = result.GetValue(kinds) ?? [] },
				[kinds],
				SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			var values = EntityTypes.SelectMany(v => v.Split(',', ';')).ToArray();
			if (values.Length == 0)
				values = ["class", "struct", "interface", "enum", "delegate"];
			HashSet<TypeKind> kinds = TypesParser.ParseSelection(values);
			return ForEachInputFile(fileName =>
				WithOutput(outputDirectory, Path.GetFileNameWithoutExtension(fileName) + ".list.txt", output => ListContent(fileName, output, kinds)));
		}

		int ListContent(string assemblyFileName, TextWriter output, ISet<TypeKind> kinds)
		{
			CSharpDecompiler decompiler = GetDecompiler(assemblyFileName);

			foreach (var type in decompiler.TypeSystem.MainModule.TypeDefinitions)
			{
				if (!kinds.Contains(type.Kind))
					continue;
				output.WriteLine($"{type.Kind} {type.FullTypeName.ReflectionName}");
			}
			return 0;
		}
	}
}
