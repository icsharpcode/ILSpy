// Copyright (c) 2018 Siegfried Pammer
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
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

using Iced.Intel;

using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.IL;
using ICSharpCode.Decompiler.Metadata;

using ILCompiler.Reflection.ReadyToRun;
using ILCompiler.Reflection.ReadyToRun.Amd64;

using ICSharpCode.ILSpy;

using Internal.ReadyToRunConstants;

namespace ICSharpCode.ILSpy.ReadyToRun
{
	internal class ReadyToRunDisassembler
	{
		private readonly ITextOutput output;
		private readonly ReadyToRunReader reader;
		private readonly RuntimeFunction runtimeFunction;
		private readonly SettingsService settingsService;
		private readonly Func<MetadataReader, PEFile> getModule;
		private int bitness;

		public ReadyToRunDisassembler(ITextOutput output, ReadyToRunReader reader, RuntimeFunction runtimeFunction, SettingsService settingsService, Func<MetadataReader, PEFile> getModule)
		{
			this.output = output;
			this.reader = reader;
			this.runtimeFunction = runtimeFunction;
			this.settingsService = settingsService;
			this.getModule = getModule;
		}

		public void Disassemble(PEFile currentFile, int bitness, ulong address, bool showMetadataTokens, bool showMetadataTokensInBase10)
		{
			this.bitness = bitness;
			ReadyToRunMethod readyToRunMethod = runtimeFunction.Method;
			WriteCommentLine(readyToRunMethod.SignatureString);

			var options = settingsService.GetSettings<ReadyToRunOptions>();

			if (options.IsShowGCInfo)
			{
				if (readyToRunMethod.GcInfo != null)
				{
					string[] lines = readyToRunMethod.GcInfo.ToString()?.Split(Environment.NewLine) ?? [];
					WriteCommentLine("GC info:");
					foreach (string line in lines)
					{
						WriteCommentLine(line);
					}
				}
				else
				{
					WriteCommentLine("GC Info is not available for this method");
				}
			}

			Dictionary<ulong, UnwindCode> unwindInfo = null;
			if (options.IsShowUnwindInfo && bitness == 64)
			{
				unwindInfo = WriteUnwindInfo();
			}

			bool isShowDebugInfo = options.IsShowDebugInfo;
			DebugInfoHelper debugInfo = null;
			if (isShowDebugInfo)
			{
				debugInfo = WriteDebugInfo();
			}

			byte[] codeBytes = new byte[runtimeFunction.Size];
			for (int i = 0; i < runtimeFunction.Size; i++)
			{
				codeBytes[i] = reader.Image[reader.GetOffset(runtimeFunction.StartAddress) + i];
			}

			var codeReader = new ByteArrayCodeReader(codeBytes);
			var decoder = Decoder.Create(bitness, codeReader);
			decoder.IP = address;
			ulong endRip = decoder.IP + (uint)codeBytes.Length;

			var instructions = new InstructionList();
			while (decoder.IP < endRip)
			{
				decoder.Decode(out instructions.AllocUninitializedElement());
			}

			string disassemblyFormat = options.DisassemblyFormat;
			Formatter formatter = null;
			if (disassemblyFormat.Equals(ReadyToRunOptions.intel))
			{
				formatter = new NasmFormatter();
			}
			else
			{
				Debug.Assert(disassemblyFormat.Equals(ReadyToRunOptions.gas));
				formatter = new GasFormatter();
			}
			formatter.Options.DigitSeparator = "`";
			formatter.Options.FirstOperandCharIndex = 10;
			var tempOutput = new StringOutput();
			ulong baseInstrIP = instructions[0].IP;

			var boundsMap = new Dictionary<uint, uint>();
			if (runtimeFunction.DebugInfo != null)
			{
				foreach (var bound in runtimeFunction.DebugInfo.BoundsList)
				{
					// ignoring the return value assuming the same key is always mapped to the same value in runtimeFunction.DebugInfo.BoundsList
					boundsMap.TryAdd(bound.NativeOffset, bound.ILOffset);
				}
			}

			var registerTracker = new ImportCellRegisterTracker(this, instructions);
			foreach (var instr in instructions)
			{
				int byteBaseIndex = (int)(instr.IP - address);
				if (isShowDebugInfo && runtimeFunction.DebugInfo != null)
				{
					if (byteBaseIndex >= 0 && boundsMap.TryGetValue((uint)byteBaseIndex, out uint boundILOffset))
					{
						if (boundILOffset == (uint)DebugInfoBoundsType.Prolog)
						{
							WriteCommentLine("Prolog");
						}
						else if (boundILOffset == (uint)DebugInfoBoundsType.Epilog)
						{
							WriteCommentLine("Epilog");
						}
						else
						{
							WriteCommentLine($"IL_{boundILOffset:x4}");
						}
					}
				}
				if (options.IsShowGCInfo)
				{
					DecorateGCInfo(instr, baseInstrIP, readyToRunMethod.GcInfo);
				}
				formatter.Format(instr, tempOutput);
				output.Write(instr.IP.ToString("X16"));
				output.Write(" ");
				int instrLen = instr.Length;
				for (int i = 0; i < instrLen; i++)
				{
					output.Write(codeBytes[byteBaseIndex + i].ToString("X2"));
				}
				int missingBytes = 10 - instrLen;
				for (int i = 0; i < missingBytes; i++)
				{
					output.Write("  ");
				}
				output.Write(" ");
				output.Write(tempOutput.ToStringAndReset());
				DecorateUnwindInfo(unwindInfo, baseInstrIP, instr);
				DecorateDebugInfo(instr, debugInfo, baseInstrIP);
				DecorateImportCell(showMetadataTokens, showMetadataTokensInBase10, instr, registerTracker);
				output.WriteLine();
			}
			output.WriteLine();
		}

		private void DecorateGCInfo(Instruction instr, ulong baseInstrIP, BaseGcInfo gcInfo)
		{
			ulong codeOffset = instr.IP - baseInstrIP;
			if (gcInfo != null && gcInfo.Transitions != null && gcInfo.Transitions.TryGetValue((int)codeOffset, out List<BaseGcTransition> transitionsForOffset))
			{
				// this value comes from a manual count of the spaces used for each instruction in Disassemble()
				string indent = new string(' ', 36);
				foreach (var transition in transitionsForOffset)
				{
					WriteCommentLine(indent + transition.ToString());
				}
			}
		}

		private void WriteCommentLine(string comment)
		{
			output.WriteLine("; " + comment);
		}

		private class NativeVarInfoRecord
		{
			public ulong codeOffset;
			public bool isStart;
			public bool isRegRelative;
			public string register;
			public int registerOffset;
			public Variable variable;
		}

		private class DebugInfoHelper
		{
			public List<NativeVarInfoRecord> records;
			public int i;
			public Dictionary<string, Dictionary<int, HashSet<Variable>>> registerRelativeVariables;
			public Dictionary<string, HashSet<Variable>> registerVariables;

			public DebugInfoHelper()
			{
				this.registerRelativeVariables = new Dictionary<string, Dictionary<int, HashSet<Variable>>>();
				this.registerVariables = new Dictionary<string, HashSet<Variable>>();
			}

			public void Update(ulong codeOffset)
			{
				HashSet<Variable> variables;
				while (i < records.Count && records[i].codeOffset == codeOffset)
				{
					if (records[i].isRegRelative)
					{
						Dictionary<int, HashSet<Variable>> offsetToVariableMap;
						if (records[i].isStart)
						{
							if (!this.registerRelativeVariables.TryGetValue(records[i].register, out offsetToVariableMap))
							{
								offsetToVariableMap = new Dictionary<int, HashSet<Variable>>();
								this.registerRelativeVariables.Add(records[i].register, offsetToVariableMap);
							}
							if (!offsetToVariableMap.TryGetValue(records[i].registerOffset, out variables))
							{
								variables = new HashSet<Variable>();
								offsetToVariableMap.Add(records[i].registerOffset, variables);
							}
							variables.Add(records[i].variable);
						}
						else
						{
							offsetToVariableMap = this.registerRelativeVariables[records[i].register];
							variables = offsetToVariableMap[records[i].registerOffset];
							variables.Remove(records[i].variable);
						}
					}
					else
					{
						if (records[i].isStart)
						{
							if (!this.registerVariables.TryGetValue(records[i].register, out variables))
							{
								variables = new HashSet<Variable>();
								this.registerVariables.Add(records[i].register, variables);
							}
							variables.Add(records[i].variable);
						}
						else
						{
							// If the optimizing compiler decides that two variables will always have the same value within a basic block
							// It might assign the same location for two variables.

							// The compiler also generates potentially wrong 1 byte long debug info record for arguments in prolog.
							// These record might describe the same variable in overlapping ranges.
							// See https://cshung.github.io/posts/debug-info-debugging/ for the investigation.
							variables = this.registerVariables[records[i].register];
							variables.Remove(records[i].variable);
						}
					}
					i++;
				}
			}
		}

		private DebugInfoHelper WriteDebugInfo()
		{
			List<NativeVarInfoRecord> records = new List<NativeVarInfoRecord>();
			foreach (RuntimeFunction runtimeFunction in runtimeFunction.Method.RuntimeFunctions)
			{
				DebugInfo debugInfo = runtimeFunction.DebugInfo;
				if (debugInfo != null && debugInfo.BoundsList.Count > 0)
				{
					for (int i = 0; i < debugInfo.VariablesList.Count; ++i)
					{
						var varLoc = debugInfo.VariablesList[i];
						if (varLoc.StartOffset == varLoc.EndOffset)
						{
							// This could happen if the compiler is generating bogus variable info mapping record that covers 0 instructions
							// See https://github.com/dotnet/runtime/issues/47202
							// Debug.Assert(false);
							continue;
						}
						switch (varLoc.VariableLocation.VarLocType)
						{
							case VarLocType.VLT_STK:
							case VarLocType.VLT_STK_BYREF:
								records.Add(new NativeVarInfoRecord {
									codeOffset = varLoc.StartOffset,
									isStart = true,
									isRegRelative = true,
									register = DebugInfo.GetPlatformSpecificRegister(debugInfo.Machine, varLoc.VariableLocation.Data1),
									registerOffset = varLoc.VariableLocation.Data2,
									variable = varLoc.Variable
								});
								;
								records.Add(new NativeVarInfoRecord {
									codeOffset = varLoc.EndOffset,
									isStart = false,
									isRegRelative = true,
									register = DebugInfo.GetPlatformSpecificRegister(debugInfo.Machine, varLoc.VariableLocation.Data1),
									registerOffset = varLoc.VariableLocation.Data2,
									variable = varLoc.Variable
								});
								break;
							case VarLocType.VLT_REG:
								records.Add(new NativeVarInfoRecord {
									codeOffset = varLoc.StartOffset,
									isStart = true,
									isRegRelative = false,
									register = DebugInfo.GetPlatformSpecificRegister(debugInfo.Machine, varLoc.VariableLocation.Data1),
									variable = varLoc.Variable
								});
								records.Add(new NativeVarInfoRecord {
									codeOffset = varLoc.EndOffset,
									isStart = false,
									isRegRelative = false,
									register = DebugInfo.GetPlatformSpecificRegister(debugInfo.Machine, varLoc.VariableLocation.Data1),
									variable = varLoc.Variable
								});
								break;
							default:
								// TODO
								break;
						}
					}
				}
			}

			records.Sort((x, y) => {
				if (x.codeOffset < y.codeOffset)
				{
					return -1;
				}
				else if (x.codeOffset > y.codeOffset)
				{
					return 1;
				}
				else
				{
					if (!x.isStart && y.isStart)
					{
						return -1;
					}
					else if (x.isStart && !y.isStart)
					{
						return 1;
					}
					else
					{
						return 0;
					}
				}
			});
			return new DebugInfoHelper {
				records = records
			};
		}

		private Dictionary<ulong, UnwindCode> WriteUnwindInfo()
		{
			Dictionary<ulong, UnwindCode> unwindCodes = new Dictionary<ulong, UnwindCode>();
			if (runtimeFunction.UnwindInfo is UnwindInfo amd64UnwindInfo)
			{
				string parsedFlags = "";
				if ((amd64UnwindInfo.Flags & (int)UnwindFlags.UNW_FLAG_EHANDLER) != 0)
				{
					parsedFlags += " EHANDLER";
				}
				if ((amd64UnwindInfo.Flags & (int)UnwindFlags.UNW_FLAG_UHANDLER) != 0)
				{
					parsedFlags += " UHANDLER";
				}
				if ((amd64UnwindInfo.Flags & (int)UnwindFlags.UNW_FLAG_CHAININFO) != 0)
				{
					parsedFlags += " CHAININFO";
				}
				if (parsedFlags.Length == 0)
				{
					parsedFlags = " NHANDLER";
				}
				WriteCommentLine($"UnwindInfo:");
				WriteCommentLine($"Version:            {amd64UnwindInfo.Version}");
				WriteCommentLine($"Flags:              0x{amd64UnwindInfo.Flags:X2}{parsedFlags}");
				WriteCommentLine($"FrameRegister:      {((amd64UnwindInfo.FrameRegister == 0) ? "none" : amd64UnwindInfo.FrameRegister.ToString().ToLower())}");
				for (int unwindCodeIndex = 0; unwindCodeIndex < amd64UnwindInfo.UnwindCodes.Count; unwindCodeIndex++)
				{
					unwindCodes.Add((ulong)(amd64UnwindInfo.UnwindCodes[unwindCodeIndex].CodeOffset), amd64UnwindInfo.UnwindCodes[unwindCodeIndex]);
				}
			}
			return unwindCodes;
		}

		private void DecorateUnwindInfo(Dictionary<ulong, UnwindCode> unwindInfo, ulong baseInstrIP, Instruction instr)
		{
			ulong nextInstructionOffset = instr.NextIP - baseInstrIP;
			if (unwindInfo != null && unwindInfo.ContainsKey(nextInstructionOffset))
			{
				UnwindCode unwindCode = unwindInfo[nextInstructionOffset];
				output.Write($" ; {unwindCode.UnwindOp}({unwindCode.OpInfoStr})");
			}
		}

		private void DecorateDebugInfo(Instruction instr, DebugInfoHelper debugRecords, ulong baseInstrIP)
		{
			if (debugRecords != null)
			{
				HashSet<Variable> variables;
				InstructionInfoFactory factory = new InstructionInfoFactory();
				InstructionInfo info = factory.GetInfo(instr);
				ulong codeOffset = instr.IP - baseInstrIP;
				debugRecords.Update(codeOffset);
				foreach (UsedMemory usedMemInfo in info.GetUsedMemory())
				{
					string baseRegister = usedMemInfo.Base.ToString();
					int displacement;
					unchecked
					{ displacement = (int)usedMemInfo.Displacement; }
					Dictionary<int, HashSet<Variable>> offsetToVariableMap;
					if (debugRecords.registerRelativeVariables.TryGetValue(usedMemInfo.Base.ToString(), out offsetToVariableMap))
					{
						if (offsetToVariableMap.TryGetValue(displacement, out variables))
						{
							output.Write($";");
							foreach (Variable variable in variables)
							{
								output.Write($" [{usedMemInfo.Base.ToString().ToLower()}{(displacement < 0 ? '-' : '+')}{Math.Abs(displacement):X}h] = {variable.Type} {variable.Index}");
							}
						}
					}
				}
				foreach (UsedRegister usedMemInfo in info.GetUsedRegisters())
				{
					// TODO, if the code is accessing EAX but the debug info maps to RAX, then this match is going to fail.
					if (debugRecords.registerVariables.TryGetValue(usedMemInfo.Register.ToString(), out variables))
					{
						output.Write($";");
						foreach (Variable variable in variables)
						{
							output.Write($" {usedMemInfo.Register.ToString().ToLower()} = {variable.Type} {variable.Index}");
						}
					}
				}
			}
		}

		private void DecorateImportCell(bool showMetadataTokens, bool showMetadataTokensInBase10, Instruction instr, ImportCellRegisterTracker registerTracker)
		{
			registerTracker.BeginInstruction(instr);
			int? directCell = GetDirectImportCell(instr);
			int? importCell = directCell ?? registerTracker.GetCellCalledThroughRegister(instr);
			registerTracker.EndInstruction(instr, directCell, importCell);
			if (importCell is not int importCellAddress)
				return;

			ReadyToRunSignature signature = reader.ImportSignatures[importCellAddress];
			output.Write(" ; ");
			string text = signature.ToString(new SignatureFormattingOptions());
			if (TryGetNavigationTarget(importCellAddress, out var target) && getModule(target.Reader) is PEFile targetModule)
			{
				if (showMetadataTokens)
				{
					int token = MetadataTokens.GetToken(target.Handle);
					string tokenText = showMetadataTokensInBase10 ? token.ToString() : token.ToString("X8");
					output.WriteReference(targetModule, target.Handle, $"({tokenText}) ", "metadata");
				}
				output.WriteReference(targetModule, target.Handle, text);
			}
			else
			{
				output.Write(text);
			}
		}

		/// <summary>
		/// Returns the import cell RVA addressed by the memory operand of the instruction, if any.
		/// x64 code addresses cells RIP-relative; x86 code addresses them by absolute address
		/// relative to the preferred image base.
		/// </summary>
		private int? GetDirectImportCell(in Instruction instr)
		{
			long rva;
			if (instr.IsIPRelativeMemoryOperand)
			{
				rva = (long)instr.IPRelativeMemoryAddress;
			}
			else if (bitness == 32 && HasMemoryOperand(instr) && instr.MemoryBase == Register.None && instr.MemoryIndex == Register.None)
			{
				rva = (long)instr.MemoryDisplacement32 - (long)reader.ImageBase;
			}
			else
			{
				return null;
			}
			if (rva < 0 || rva > int.MaxValue || !reader.ImportSignatures.ContainsKey((int)rva))
				return null;
			return (int)rva;
		}

		private static bool HasMemoryOperand(in Instruction instr)
		{
			for (int i = 0; i < instr.OpCount; i++)
			{
				if (instr.GetOpKind(i) == OpKind.Memory)
					return true;
			}
			return false;
		}

		/// <summary>
		/// Tracks registers that hold a value derived from an import cell, so that a call or jump
		/// through such a register can be attributed to the cell. A register can hold the address of
		/// the cell, its contents, or the result of a call through it. The result of a dictionary
		/// lookup is the looked-up entity, and the result of the <c>VIRTUAL_FUNC_PTR</c> helper is the
		/// code of the generic virtual method passed in its third argument. Only straight-line code is
		/// considered: knowledge is discarded when the register is written, after any instruction that
		/// transfers control, and at any branch target within the method. Register-to-register moves
		/// copy the knowledge.
		/// </summary>
		private sealed class ImportCellRegisterTracker
		{
			private enum CellValue
			{
				Address,
				Contents,
				CallResult,
			}

			private readonly ReadyToRunDisassembler disassembler;
			private readonly HashSet<ulong> branchTargets = new();
			private readonly Dictionary<Register, (int Cell, CellValue Value)> registers = new();
			private readonly InstructionInfoFactory infoFactory = new();

			public ImportCellRegisterTracker(ReadyToRunDisassembler disassembler, InstructionList instructions)
			{
				this.disassembler = disassembler;
				foreach (var instr in instructions)
				{
					switch (instr.Op0Kind)
					{
						case OpKind.NearBranch16:
						case OpKind.NearBranch32:
						case OpKind.NearBranch64:
							branchTargets.Add(instr.NearBranchTarget);
							break;
					}
				}
			}

			public void BeginInstruction(in Instruction instr)
			{
				if (branchTargets.Contains(instr.IP))
					registers.Clear();
			}

			/// <summary>
			/// Returns the import cell an indirect call or jump goes through, when the operand is
			/// either <c>[reg]</c> with reg holding the cell address, or <c>reg</c> with reg holding the
			/// cell contents, or either form with reg holding the result of a call through the cell.
			/// For an <c>IndirectPInvokeTarget</c> cell, which holds the address of the target pointer,
			/// <c>[reg]</c> with reg holding the cell contents is accepted as well.
			/// </summary>
			public int? GetCellCalledThroughRegister(in Instruction instr)
			{
				if (instr.FlowControl is not (FlowControl.IndirectCall or FlowControl.IndirectBranch))
					return null;
				if (instr.Op0Kind == OpKind.Register)
				{
					if (registers.TryGetValue(instr.Op0Register, out var value) && value.Value is CellValue.Contents or CellValue.CallResult)
						return value.Cell;
				}
				else if (instr.Op0Kind == OpKind.Memory && instr.MemoryIndex == Register.None && instr.MemoryDisplacement64 == 0
					&& registers.TryGetValue(instr.MemoryBase, out var value))
				{
					if (value.Value is CellValue.Address or CellValue.CallResult)
						return value.Cell;
					if (disassembler.reader.ImportSignatures[value.Cell].FixupKind == ReadyToRunFixupKind.IndirectPInvokeTarget)
						return value.Cell;
				}
				return null;
			}

			/// <summary>
			/// Updates the tracked registers after the instruction. <paramref name="directCell"/> is the
			/// cell addressed by the memory operand of the instruction, and <paramref name="calledCell"/>
			/// the cell a call goes through.
			/// </summary>
			public void EndInstruction(in Instruction instr, int? directCell, int? calledCell)
			{
				if (instr.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
				{
					int? resultCell = calledCell is int cell ? GetCallResultCell(cell) : null;
					registers.Clear();
					if (resultCell is int result)
						registers[ReturnRegister] = (result, CellValue.CallResult);
					return;
				}
				if (instr.FlowControl != FlowControl.Next)
				{
					registers.Clear();
					return;
				}
				(int Cell, CellValue Value)? copied = null;
				if (instr.Mnemonic == Mnemonic.Mov && instr.Op0Kind == OpKind.Register && instr.Op1Kind == OpKind.Register
					&& instr.Op1Register == GetFullRegister(instr.Op1Register) && registers.TryGetValue(instr.Op1Register, out var source))
				{
					copied = source;
				}
				foreach (var used in infoFactory.GetInfo(instr).GetUsedRegisters())
				{
					if (used.Access is OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite)
						registers.Remove(GetFullRegister(used.Register));
				}
				if (instr.Op0Kind != OpKind.Register || instr.Op0Register != GetFullRegister(instr.Op0Register))
					return;
				if (copied is { } value)
					registers[instr.Op0Register] = value;
				else if (directCell is int cell && instr.Mnemonic == Mnemonic.Lea)
					registers[instr.Op0Register] = (cell, CellValue.Address);
				else if (directCell is int contentsCell && instr.Mnemonic == Mnemonic.Mov && instr.Op1Kind == OpKind.Memory)
					registers[instr.Op0Register] = (contentsCell, CellValue.Contents);
			}

			private Register ReturnRegister => disassembler.bitness == 64 ? Register.RAX : Register.EAX;

			/// <summary>
			/// Returns the cell the result of a call through <paramref name="calledCell"/> is attributed to.
			/// </summary>
			private int? GetCallResultCell(int calledCell)
			{
				switch (disassembler.reader.ImportSignatures[calledCell].FixupKind)
				{
					case ReadyToRunFixupKind.TypeDictionaryLookup:
					case ReadyToRunFixupKind.MethodDictionaryLookup:
					case ReadyToRunFixupKind.ThisObjDictionaryLookup:
						return calledCell;
					case ReadyToRunFixupKind.Helper:
						// The method handle is the third argument, which is passed on the stack on x86.
						if (disassembler.bitness == 64 && disassembler.GetHelper(calledCell) == ReadyToRunHelper.VirtualFuncPtr
							&& registers.TryGetValue(ThirdArgumentRegister, out var method) && method.Value is CellValue.Contents or CellValue.CallResult)
						{
							return method.Cell;
						}
						return null;
					default:
						return null;
				}
			}

			private Register ThirdArgumentRegister => disassembler.reader.OperatingSystem == ILCompiler.Reflection.ReadyToRun.OperatingSystem.Windows ? Register.R8 : Register.RDX;

			private Register GetFullRegister(Register register)
			{
				return disassembler.bitness == 64 ? register.GetFullRegister() : register.GetFullRegister32();
			}
		}

		private ReadyToRunHelper GetHelper(int importCellAddress)
		{
			try
			{
				if (reader.TryGetImportSignature(importCellAddress, MetadataTargetProvider.Instance, null, out var decoded))
					return decoded.Helper;
			}
			catch (Exception ex) when (ex is BadImageFormatException or NotImplementedException)
			{
			}
			return ReadyToRunHelper.Invalid;
		}

		private bool TryGetNavigationTarget(int importCellAddress, out MetadataTarget target)
		{
			try
			{
				if (reader.TryGetImportSignature(importCellAddress, MetadataTargetProvider.Instance, null, out var decoded))
				{
					target = GetNavigationTarget(decoded);
					return !target.IsNil;
				}
			}
			catch (Exception ex) when (ex is BadImageFormatException or NotImplementedException)
			{
			}
			target = default;
			return false;
		}

		/// <summary>
		/// Picks the entity the signature names: the method if any, then the field, then the type.
		/// Dictionary lookups navigate to what the nested signature names.
		/// </summary>
		private static MetadataTarget GetNavigationTarget(ReadyToRunImportSignature<MetadataTarget, MetadataTarget, MetadataTarget> signature)
		{
			if (signature.Inner != null && GetNavigationTarget(signature.Inner) is { IsNil: false } inner)
				return inner;
			if (signature.HasMethod && !signature.Method.IsNil)
				return signature.Method;
			if (signature.HasField && !signature.Field.IsNil)
				return signature.Field;
			if (signature.HasType)
				return signature.Type;
			return default;
		}

		/// <summary>
		/// A metadata entity named by a signature. Constructed types (instantiations, arrays, pointers)
		/// collapse to their definition or element type; types with no metadata row are nil.
		/// </summary>
		private readonly record struct MetadataTarget(MetadataReader Reader, EntityHandle Handle)
		{
			public bool IsNil => Reader == null || Handle.IsNil;
		}

		private sealed class MetadataTargetProvider : IR2RSignatureTypeProvider<MetadataTarget, MetadataTarget, MetadataTarget, object>
		{
			public static readonly MetadataTargetProvider Instance = new();

			public MetadataTarget GetCanonType() => default;
			public MetadataTarget GetPrimitiveType(PrimitiveTypeCode typeCode) => default;
			public MetadataTarget GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => new(reader, handle);
			public MetadataTarget GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => new(reader, handle);
			public MetadataTarget GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
				=> reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
			public MetadataTarget GetSZArrayType(MetadataTarget elementType) => elementType;
			public MetadataTarget GetArrayType(MetadataTarget elementType, ArrayShape shape) => elementType;
			public MetadataTarget GetByReferenceType(MetadataTarget elementType) => elementType;
			public MetadataTarget GetPointerType(MetadataTarget elementType) => elementType;
			public MetadataTarget GetPinnedType(MetadataTarget elementType) => elementType;
			public MetadataTarget GetModifiedType(MetadataTarget modifier, MetadataTarget unmodifiedType, bool isRequired) => unmodifiedType;
			public MetadataTarget GetGenericInstantiation(MetadataTarget genericType, ImmutableArray<MetadataTarget> typeArguments) => genericType;
			public MetadataTarget GetGenericMethodParameter(object genericContext, int index) => default;
			public MetadataTarget GetGenericTypeParameter(object genericContext, int index) => default;
			public MetadataTarget GetFunctionPointerType(MethodSignature<MetadataTarget> signature) => default;

			public MetadataTarget GetMethodFromMethodDef(MetadataReader reader, MethodDefinitionHandle handle, MetadataTarget owningTypeOverride) => new(reader, handle);
			public MetadataTarget GetMethodFromMemberRef(MetadataReader reader, MemberReferenceHandle handle, MetadataTarget owningTypeOverride) => new(reader, handle);
			public MetadataTarget GetInstantiatedMethod(MetadataTarget method, ImmutableArray<MetadataTarget> instantiation) => method;
			public MetadataTarget GetConstrainedMethod(MetadataTarget method, MetadataTarget constraint) => method;
			public MetadataTarget GetMethodWithFlags(ReadyToRunMethodSigFlags flags, MetadataTarget method) => method;

			public MetadataTarget GetFieldFromFieldDef(MetadataReader reader, FieldDefinitionHandle handle, MetadataTarget owningTypeOverride) => new(reader, handle);
			public MetadataTarget GetFieldFromMemberRef(MetadataReader reader, MemberReferenceHandle handle, MetadataTarget owningTypeOverride) => new(reader, handle);
		}
	}
}