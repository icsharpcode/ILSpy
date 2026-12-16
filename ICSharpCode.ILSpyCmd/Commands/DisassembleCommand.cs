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
using System.Reflection.Metadata;
using System.Threading;

using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Documentation;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>Disassembles the module, or the selected type or member(s), to IL.</summary>
	sealed class DisassembleCommand : EntitySelectionCommand
	{
		public bool ShowILSequencePointsFlag { get; set; }

		public static Command CreateVerb()
		{
			var sequencePoints = SharedOptions.Flag("--sequence-points", null, "Show IL with sequence points.");
			return SharedOptions.Verb("il",
				"Show the IL code of assemblies: the whole assembly, one type, or the member(s) a reference names.",
				result => new DisassembleCommand { ShowILSequencePointsFlag = result.GetValue(sequencePoints) },
				[sequencePoints],
				SharedOptions.Selection, SharedOptions.References, SharedOptions.Pdb, SharedOptions.Bundle);
		}

		protected override int Execute(string outputDirectory)
		{
			return ForEachInputFile(fileName =>
				WithOutput(outputDirectory, GetCodeOutputName(fileName, ".il"), output => ShowIL(fileName, output)));
		}

		/// <summary>
		/// Disassembles the module, or the type (--type) or member(s) (--member) selected from it,
		/// applying the same selection rules as the C# output.
		/// </summary>
		int ShowIL(string assemblyFileName, TextWriter output)
		{
			// The type system resolves the selection; its module is the one the handles belong to.
			CSharpDecompiler decompiler = GetDecompiler(assemblyFileName);
			var module = decompiler.TypeSystem.MainModule.MetadataFile;
			output.WriteLine($"// IL code: {module.Name}");
			var disassembler = new ReflectionDisassembler(new PlainTextOutput(output), CancellationToken.None) {
				DebugInfo = decompiler.DebugInfoProvider,
				ShowSequencePoints = ShowILSequencePointsFlag,
			};

			if (MemberIdString != null)
			{
				if (!EntityResolver.TryResolveMembers(decompiler.TypeSystem, MemberIdString, out var handles, out string error))
				{
					Console.Error.WriteLine(error);
					return ProgramExitCodes.EX_DATAERR;
				}

				// A short-form id names an overload group; see DecompileCommand.DecompileMember for why every
				// member is shown and why the output has to say so.
				if (handles.Length > 1)
				{
					output.WriteLine($"// '{MemberIdString.Trim()}' names {handles.Length} members; all of them are shown below.");
					foreach (var member in handles)
					{
						output.WriteLine($"// {module.GetIdString(member)}");
					}
					output.WriteLine();
				}

				bool first = true;
				foreach (var member in handles)
				{
					if (!first)
						output.WriteLine();
					DisassembleEntity(disassembler, module, member, output);
					first = false;
				}
				return 0;
			}

			if (TypeName != null)
			{
				if (!EntityResolver.TryResolveType(decompiler.TypeSystem, TypeName, out ITypeDefinition typeDefinition, out string error))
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
		static void DisassembleEntity(ReflectionDisassembler disassembler, MetadataFile module, EntityHandle handle, TextWriter output)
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
	}
}
