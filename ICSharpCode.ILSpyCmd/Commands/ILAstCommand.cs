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

#if DEBUG
using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Threading;

using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.TypeSystem;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Shows the decompiler's intermediate representation (ILAst) of method bodies. ILAst is the
	/// decompiler's own working representation: it exists to debug transforms while developing
	/// ILSpy, so - like the UI's Debug Steps pane - it ships in debug builds only and is absent
	/// from the released tool.
	/// </summary>
	sealed class ILAstCommand : EntitySelectionCommand
	{
		/// <summary>The transform (name or 1-based index) to stop the pipeline after; null runs all of it.</summary>
		public string AfterTransformName { get; set; }

		public static Command CreateVerb()
		{
			var afterTransform = SharedOptions.Value("--after-transform", null, "name-or-index",
				"Stop the IL transform pipeline after the named transform (or after the transform at the given 1-based pipeline index) and show the ILAst at that point. Pass an unknown name to list the pipeline.");
			return SharedOptions.Verb("ilast",
				"Show the decompiler's intermediate representation (ILAst) of method bodies, after the full IL transform pipeline. Without a type or member selection, every method of the assembly is dumped.",
				result => new ILAstCommand { AfterTransformName = result.GetValue(afterTransform) },
				[afterTransform],
				SharedOptions.Selection, SharedOptions.Settings, SharedOptions.IgnoreErrors,
				SharedOptions.References, SharedOptions.Pdb, SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName =>
				WithOutput(outputDirectory, Path.GetFileNameWithoutExtension(fileName) + ".ilast", output => ShowILAst(fileName, output)));
		}

		int ShowILAst(string assemblyFileName, TextWriter output)
		{
			int transformCount = ILAstDumper.TransformCount;
			if (AfterTransformName != null
				&& !ILAstDumper.TryResolveTransformCount(AfterTransformName, out transformCount, out string transformError))
			{
				Console.Error.WriteLine(transformError);
				return ProgramExitCodes.EX_USAGE;
			}

			CSharpDecompiler decompiler = GetDecompiler(assemblyFileName, out var settings);
			var mainModule = decompiler.TypeSystem.MainModule;
			var metadata = mainModule.MetadataFile.Metadata;
			IEnumerable<IMethod> methods;

			if (MemberIdString != null)
			{
				if (!EntityResolver.TryResolveMembers(decompiler.TypeSystem, MemberIdString, out var handles, out string error))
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
				if (!EntityResolver.TryResolveType(decompiler.TypeSystem, TypeName, out ITypeDefinition typeDefinition, out string error))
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
	}
}
#endif
