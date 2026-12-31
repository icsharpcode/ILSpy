// Copyright (c) 2014 Daniel Grunwald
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
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;

using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.CSharp.Syntax.PatternMatching;
using ICSharpCode.Decompiler.IL;
using ICSharpCode.Decompiler.IL.Transforms;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.Decompiler.Util;

#nullable enable

namespace ICSharpCode.Decompiler.CSharp
{
	sealed class StatementBuilder : ILVisitor<TranslatedStatement>
	{
		internal readonly ExpressionBuilder exprBuilder;
		readonly ILFunction currentFunction;
		readonly IDecompilerTypeSystem typeSystem;
		internal readonly DecompileRun decompileRun;
		readonly DecompilerSettings settings;
		readonly CancellationToken cancellationToken;

		internal BlockContainer currentReturnContainer;
		internal IType currentResultType;
		internal bool currentIsIterator;

		internal bool EmitAsRefReadOnly;

		public StatementBuilder(IDecompilerTypeSystem typeSystem, ITypeResolveContext decompilationContext,
			ILFunction currentFunction, DecompilerSettings settings, DecompileRun decompileRun,
			CancellationToken cancellationToken)
		{
			Debug.Assert(typeSystem != null && decompilationContext != null);
			this.exprBuilder = new ExpressionBuilder(
				this,
				typeSystem,
				decompilationContext,
				currentFunction,
				settings,
				decompileRun,
				cancellationToken
			);
			this.currentFunction = currentFunction;
			this.currentReturnContainer = (BlockContainer)currentFunction.Body;
			this.currentIsIterator = currentFunction.IsIterator;
			this.currentResultType = currentFunction.IsAsync
				? currentFunction.AsyncReturnType!
				: currentFunction.ReturnType;
			this.typeSystem = typeSystem;
			this.settings = settings;
			this.decompileRun = decompileRun;
			this.cancellationToken = cancellationToken;
		}

		public Statement Convert(ILInstruction inst)
		{
			cancellationToken.ThrowIfCancellationRequested();
			return inst.AcceptVisitor(this);
		}

		public BlockStatement ConvertAsBlock(ILInstruction inst)
		{
			Statement stmt = Convert(inst).WithILInstruction(inst);
			return stmt as BlockStatement ?? new BlockStatement { stmt };
		}

		protected override TranslatedStatement Default(ILInstruction inst)
		{
			Expression expr = exprBuilder.Translate(inst);
			if (!settings.UseRefLocalsForAccurateOrderOfEvaluation
				&& expr is DirectionExpression dir)
			{
				// Top-level "ref" (e.g. result if ldelema is unused)
				// would get turned into ref-local by DeclareVariables.
				// If ref locals aren't supported; remove the "ref",
				// introducing a load. This way we create compilable code
				// while preserving the bounds check of the ldelema.
				expr = dir.Expression.Detach();
			}
			return new ExpressionStatement(expr)
				.WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitIsInst(IsInst inst)
		{
			// isinst on top-level (unused result) can be translated in general
			// (even for value types) by using "is" instead of "as"
			// This can happen when the result of "expr is T" is unused
			// and the C# compiler optimizes away the null check portion of the "is" operator.
			var arg = exprBuilder.Translate(inst.Argument);
			arg = ExpressionBuilder.UnwrapBoxingConversion(arg);
			return new ExpressionStatement(
				new IsExpression(
					arg,
					exprBuilder.ConvertType(inst.Type)
				)
				.WithRR(new ResolveResult(exprBuilder.compilation.FindType(KnownTypeCode.Boolean)))
				.WithILInstruction(inst)
			)
			.WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitStLoc(StLoc inst)
		{
			var expr = exprBuilder.Translate(inst);
			// strip top-level ref on ref re-assignment
			if (expr.Expression is DirectionExpression dirExpr)
			{
				expr = expr.UnwrapChild(dirExpr.Expression);
			}
			return new ExpressionStatement(expr).WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitStObj(StObj inst)
		{
			var expr = exprBuilder.Translate(inst);
			// strip top-level ref on ref re-assignment
			if (expr.Expression is DirectionExpression dirExpr)
			{
				expr = expr.UnwrapChild(dirExpr.Expression);
			}
			return new ExpressionStatement(expr).WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitNop(Nop inst)
		{
			var stmt = new EmptyStatement();
			if (inst.Comment != null)
			{
				stmt.AddTrailingTrivia(new Comment(inst.Comment));
			}
			return stmt.WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitIfInstruction(IfInstruction inst)
		{
			var condition = exprBuilder.TranslateCondition(inst.Condition);
			var trueStatement = Convert(inst.TrueInst);
			var falseStatement = inst.FalseInst.OpCode == OpCode.Nop ? null : Convert(inst.FalseInst);
			return new IfElseStatement(condition, trueStatement, falseStatement).WithILInstruction(inst);
		}

		internal IEnumerable<ConstantResolveResult> CreateTypedCaseLabel(long i, IType type, List<(string? Key, int Value)>? map = null)
		{
			object value;
			// unpack nullable type, if necessary:
			// we need to do this in all cases, because there are nullable bools and enum types as well.
			type = NullableType.GetUnderlyingType(type);

			if (type.IsKnownType(KnownTypeCode.Boolean))
			{
				value = i != 0;
			}
			else if (map != null)
			{
				Debug.Assert(type.IsKnownType(KnownTypeCode.String));
				var keys = map.Where(entry => entry.Value == i).Select(entry => entry.Key);
				foreach (var key in keys)
					yield return new ConstantResolveResult(type, key);
				yield break;
			}
			else if (type.Kind == TypeKind.Enum)
			{
				var enumType = type.GetDefinition()!.EnumUnderlyingType;
				TypeCode typeCode = ReflectionHelper.GetTypeCode(enumType);
				if (typeCode != TypeCode.Empty)
				{
					value = CSharpPrimitiveCast.Cast(typeCode, i, false);
				}
				else
				{
					value = i;
				}
			}
			else
			{
				TypeCode typeCode = ReflectionHelper.GetTypeCode(type);
				if (typeCode != TypeCode.Empty)
				{
					value = CSharpPrimitiveCast.Cast(typeCode, i, false);
				}
				else
				{
					value = i;
				}
			}
			yield return new ConstantResolveResult(type, value);
		}

		protected internal override TranslatedStatement VisitSwitchInstruction(SwitchInstruction inst)
		{
			return TranslateSwitch(null, inst, out _).WithILInstruction(inst);
		}

		SwitchStatement TranslateSwitch(BlockContainer? switchContainer, SwitchInstruction inst, out List<ILFunction>? remainingLocalFunctions)
		{
			Dictionary<ILInstruction, Syntax.SwitchSection?>? sectionByRoot = switchContainer != null ? new Dictionary<ILInstruction, Syntax.SwitchSection?>() : null;
			var oldBreakTarget = breakTarget;
			breakTarget = switchContainer; // 'break' within a switch would only leave the switch
			var oldCaseLabelMapping = caseLabelMapping;
			caseLabelMapping = new Dictionary<Block, ConstantResolveResult?>();

			var (value, type, strToInt) = exprBuilder.TranslateSwitchValue(inst, false);

			IL.SwitchSection defaultSection = inst.GetDefaultSection();

			var stmt = new SwitchStatement() { Expression = value };
			Dictionary<IL.SwitchSection, Syntax.SwitchSection> translationDictionary = new Dictionary<IL.SwitchSection, Syntax.SwitchSection>();
			// initialize C# switch sections.
			foreach (var section in inst.Sections)
			{
				// This is used in the block-label mapping.
				ConstantResolveResult? firstValueResolveResult;
				var astSection = new Syntax.SwitchSection();
				// Create case labels:
				if (section == defaultSection)
				{
					astSection.CaseLabels.Add(new CaseLabel());
					firstValueResolveResult = null;
				}
				else
				{
					var values = section.Labels.Values.SelectMany(i => CreateTypedCaseLabel(i, type, strToInt?.Map)).ToArray();
					if (section.HasNullLabel)
					{
						astSection.CaseLabels.Add(new CaseLabel(new NullReferenceExpression()));
						firstValueResolveResult = new ConstantResolveResult(SpecialType.NullType, null);
					}
					else
					{
						Debug.Assert(values.Length > 0);
						firstValueResolveResult = values[0];
					}
					astSection.CaseLabels.AddRange(values.Select(label => new CaseLabel(exprBuilder.ConvertConstantValue(label, allowImplicitConversion: true))));
				}
				switch (section.Body)
				{
					case Branch br:
						// we can only inline the block, if all branches are in the switchContainer.
						if (br.TargetContainer == switchContainer && switchContainer!.Descendants.OfType<Branch>().Where(b => b.TargetBlock == br.TargetBlock).All(b => BlockContainer.FindClosestSwitchContainer(b) == switchContainer))
							caseLabelMapping.Add(br.TargetBlock, firstValueResolveResult);
						break;
					default:
						break;
				}
				translationDictionary.Add(section, astSection);
				stmt.SwitchSections.Add(astSection);
			}
			foreach (var section in inst.Sections)
			{
				var astSection = translationDictionary[section];
				ILInstruction? sectionRoot = null;
				switch (section.Body)
				{
					case Branch br:
						// we can only inline the block, if all branches are in the switchContainer.
						if (br.TargetContainer == switchContainer && switchContainer!.Descendants.OfType<Branch>().Where(b => b.TargetBlock == br.TargetBlock).All(b => BlockContainer.FindClosestSwitchContainer(b) == switchContainer))
						{
							sectionRoot = br.TargetBlock;
							ConvertSwitchSectionBody(astSection, br.TargetBlock);
						}
						else
						{
							sectionRoot = section.Body;
							ConvertSwitchSectionBody(astSection, section.Body);
						}
						break;
					case Leave leave:
						if (astSection.CaseLabels.Count == 1 && astSection.CaseLabels.First().Expression is null && leave.TargetContainer == switchContainer)
						{
							stmt.SwitchSections.Remove(astSection);
							break;
						}
						goto default;
					default:
						sectionRoot = section.Body;
						ConvertSwitchSectionBody(astSection, section.Body);
						break;
				}
				if (sectionByRoot != null && sectionRoot != null)
				{
					if (sectionByRoot.ContainsKey(sectionRoot))
						sectionByRoot[sectionRoot] = null;
					else
						sectionByRoot.Add(sectionRoot, astSection);
				}
			}
			if (switchContainer != null && stmt.SwitchSections.Count > 0)
			{
				// Translate any remaining blocks:
				var lastSectionStatements = stmt.SwitchSections.Last().Statements;
				foreach (var block in switchContainer.Blocks.Skip(1))
				{
					if (caseLabelMapping.ContainsKey(block))
						continue;
					lastSectionStatements.Add(new LabelStatement { Label = EnsureUniqueLabel(block) });
					foreach (var nestedInst in block.Instructions)
					{
						var nestedStmt = Convert(nestedInst);
						if (nestedStmt is BlockStatement b)
						{
							foreach (var nested in b.Statements)
								lastSectionStatements.Add(nested.Detach());
						}
						else
						{
							lastSectionStatements.Add(nestedStmt);
						}
					}
					Debug.Assert(block.FinalInstruction.OpCode == OpCode.Nop);
				}
				if (endContainerLabels.TryGetValue(switchContainer, out string? label))
				{
					lastSectionStatements.Add(new LabelStatement { Label = label });
					lastSectionStatements.Add(new BreakStatement());
				}
			}

			remainingLocalFunctions = PlaceSwitchLocalFunctions(switchContainer, sectionByRoot);
			breakTarget = oldBreakTarget;
			caseLabelMapping = oldCaseLabelMapping;
			return stmt;
		}

		static ILFunction? FindEnclosingFunction(BlockContainer container)
		{
			for (ILInstruction? ancestor = container.Parent; ancestor != null; ancestor = ancestor.Parent)
			{
				if (ancestor is ILFunction fn)
					return fn;
			}
			return null;
		}

		List<ILFunction>? PlaceSwitchLocalFunctions(
			BlockContainer? switchContainer,
			Dictionary<ILInstruction, Syntax.SwitchSection?>? sectionByRoot)
		{
			if (switchContainer == null || sectionByRoot == null)
				return null;
			ILFunction? owningFunction = FindEnclosingFunction(switchContainer);
			if (owningFunction == null)
				return null;

			List<ILFunction>? switchLocalFunctions = null;
			foreach (var localFunction in owningFunction.LocalFunctions.OrderBy(f => f.Name, StringComparer.Ordinal))
			{
				if (localFunction.DeclarationScope != switchContainer)
					continue;
				switchLocalFunctions ??= new List<ILFunction>();
				switchLocalFunctions.Add(localFunction);
			}
			if (switchLocalFunctions == null)
				return null;

			var switchLocalSet = new HashSet<ILFunction>(switchLocalFunctions);
			var byMethod = new Dictionary<IMember, ILFunction>();
			foreach (var f in switchLocalFunctions)
			{
				// Key both reduced and raw metadata methods so calls and delegates resolve uniformly.
				if (f.ReducedMethod != null)
					byMethod[f.ReducedMethod.MemberDefinition] = f;
				if (f.Method != null && !byMethod.ContainsKey(f.Method.MemberDefinition))
					byMethod.Add(f.Method.MemberDefinition, f);
			}

			var allLocalFunctions = new List<ILFunction>();
			var allLocalFnSet = new HashSet<ILFunction>();
			void CollectLocalFunctions(ILFunction fn)
			{
				foreach (var localFn in fn.LocalFunctions)
				{
					if (allLocalFnSet.Add(localFn))
					{
						allLocalFunctions.Add(localFn);
						CollectLocalFunctions(localFn);
					}
				}
				foreach (var inst in fn.Body.Descendants)
				{
					if (inst is ILFunction lambda && lambda.LocalFunctions.Count > 0)
					{
						foreach (var nestedLocal in lambda.LocalFunctions)
						{
							if (allLocalFnSet.Add(nestedLocal))
							{
								allLocalFunctions.Add(nestedLocal);
								CollectLocalFunctions(nestedLocal);
							}
						}
					}
				}
			}
			CollectLocalFunctions(owningFunction);

			var localFnContextCache = new Dictionary<ILFunction, (bool IsUnderSwitchFn, ILFunction? SwitchFn, bool IsInSwitchSection, Syntax.SwitchSection? Section)>();
			(bool IsUnderSwitchFn, ILFunction? SwitchFn, bool IsInSwitchSection, Syntax.SwitchSection? Section) ResolveLocalFunctionContext(ILFunction fn)
			{
				if (localFnContextCache.TryGetValue(fn, out var cached))
					return cached;
				if (switchLocalSet.Contains(fn))
				{
					var ownResult = (true, (ILFunction?)fn, false, (Syntax.SwitchSection?)null);
					localFnContextCache[fn] = ownResult;
					return ownResult;
				}
				localFnContextCache[fn] = default;

				Syntax.SwitchSection? hitSection = null;
				for (ILInstruction? cur = fn.DeclarationScope; cur != null && cur != owningFunction; cur = cur.Parent)
				{
					if (cur == switchContainer)
					{
						var inSwitchResult = (false, (ILFunction?)null, true, hitSection);
						localFnContextCache[fn] = inSwitchResult;
						return inSwitchResult;
					}
					if (hitSection == null && sectionByRoot.TryGetValue(cur, out var sec))
						hitSection = sec;
					if (cur is ILFunction ancestorFn && allLocalFnSet.Contains(ancestorFn))
					{
						var parentResult = ResolveLocalFunctionContext(ancestorFn);
						localFnContextCache[fn] = parentResult;
						return parentResult;
					}
				}

				var outside = (false, (ILFunction?)null, false, (Syntax.SwitchSection?)null);
				localFnContextCache[fn] = outside;
				return outside;
			}

			var groups = new ICSharpCode.Decompiler.Util.UnionFind<ILFunction>();
			var directSection = new Dictionary<ILFunction, Syntax.SwitchSection>();
			var shared = new HashSet<ILFunction>();
			var capturedVarOwners = new Dictionary<ILVariable, ILFunction>();

			void RegisterCapturedVar(ILFunction ownerSwitchFn, ILVariable v)
			{
				if (v.Function != owningFunction || v.Kind == VariableKind.Parameter)
					return;
				if (v.CaptureScope != switchContainer && (v.CaptureScope == null || !v.CaptureScope.IsDescendantOf(switchContainer)))
					return;
				if (capturedVarOwners.TryGetValue(v, out var existing))
					groups.Merge(existing, ownerSwitchFn);
				else
					capturedVarOwners.Add(v, ownerSwitchFn);
			}

			foreach (var localFn in allLocalFunctions)
			{
				var ctx = ResolveLocalFunctionContext(localFn);
				if (!ctx.IsUnderSwitchFn || ctx.SwitchFn == null)
					continue;
				var ownerSwitchFn = ctx.SwitchFn;
				foreach (var v in localFn.CapturedVariables)
					RegisterCapturedVar(ownerSwitchFn, v);
				foreach (var inst in localFn.Body.Descendants)
				{
					if (inst is IInstructionWithVariableOperand iwvo)
						RegisterCapturedVar(ownerSwitchFn, iwvo.Variable);
					if (inst is ILFunction lambda)
					{
						foreach (var v in lambda.CapturedVariables)
							RegisterCapturedVar(ownerSwitchFn, v);
					}
				}
			}

			Syntax.SwitchSection? FindSection(ILInstruction? instruction)
			{
				for (ILInstruction? cur = instruction; cur != null && cur != switchContainer; cur = cur.Parent)
				{
					if (sectionByRoot.TryGetValue(cur, out var sec))
						return sec;
				}
				return null;
			}

			bool TryResolveSwitchLocalFunction(ILInstruction instruction, out ILFunction? fn)
			{
				IMethod? method = instruction switch {
					CallInstruction call => call.Method,
					LdFtn ldftn => ldftn.Method,
					_ => null
				};
				if (method != null)
					return byMethod.TryGetValue(method.MemberDefinition, out fn);
				fn = null;
				return false;
			}

			var externalUses = new Dictionary<ILFunction, List<ILInstruction>>();
			void RecordExternalUse(ILFunction fn, ILInstruction location)
			{
				if (!externalUses.TryGetValue(fn, out var list))
				{
					list = new List<ILInstruction>();
					externalUses.Add(fn, list);
				}
				list.Add(location);
			}

			void RecordSectionUse(ILFunction fn, Syntax.SwitchSection? section)
			{
				if (section == null || shared.Contains(fn))
				{
					shared.Add(fn);
					return;
				}
				if (directSection.TryGetValue(fn, out var existing))
				{
					if (existing != section)
						shared.Add(fn);
				}
				else
				{
					directSection.Add(fn, section);
				}
			}

			foreach (var inst in owningFunction.Body.Descendants)
			{
				if (TryResolveSwitchLocalFunction(inst, out var targetFn) && targetFn != null)
				{
					if (inst.IsDescendantOf(switchContainer))
					{
						RecordSectionUse(targetFn, FindSection(inst));
					}
					else
					{
						RecordSectionUse(targetFn, null);
						RecordExternalUse(targetFn, inst);
					}
				}
				else if (inst is IInstructionWithVariableOperand iwvo && capturedVarOwners.TryGetValue(iwvo.Variable, out var varOwnerFn))
				{
					if (inst.IsDescendantOf(switchContainer))
					{
						RecordSectionUse(varOwnerFn, FindSection(inst));
					}
					else
					{
						RecordSectionUse(varOwnerFn, null);
						RecordExternalUse(varOwnerFn, inst);
					}
				}
			}

			foreach (var localFn in allLocalFunctions)
			{
				var ctx = ResolveLocalFunctionContext(localFn);
				if (ctx.IsUnderSwitchFn && ctx.SwitchFn != null)
				{
					foreach (var inst in localFn.Body.Descendants)
					{
						if (TryResolveSwitchLocalFunction(inst, out var targetFn) && targetFn != null)
							groups.Merge(ctx.SwitchFn, targetFn);
					}
				}
				else
				{
					Syntax.SwitchSection? sec = ctx.IsInSwitchSection ? ctx.Section : null;
					ILInstruction? externalLoc = ctx.IsInSwitchSection ? null : (ILInstruction?)localFn.DeclarationScope ?? owningFunction.Body;
					foreach (var inst in localFn.Body.Descendants)
					{
						if (TryResolveSwitchLocalFunction(inst, out var targetFn) && targetFn != null)
						{
							RecordSectionUse(targetFn, sec);
							if (externalLoc != null)
								RecordExternalUse(targetFn, externalLoc);
						}
						else if (inst is IInstructionWithVariableOperand iwvo && capturedVarOwners.TryGetValue(iwvo.Variable, out var varOwnerFn))
						{
							RecordSectionUse(varOwnerFn, sec);
							if (externalLoc != null)
								RecordExternalUse(varOwnerFn, externalLoc);
						}
					}
				}
			}

			var groupSection = new Dictionary<ILFunction, Syntax.SwitchSection>();
			var conflictedGroups = new HashSet<ILFunction>();
			var externalUsesByGroup = new Dictionary<ILFunction, List<ILInstruction>>();
			foreach (var f in switchLocalFunctions)
			{
				var root = groups.Find(f);
				if (externalUses.TryGetValue(f, out var uses))
				{
					if (!externalUsesByGroup.TryGetValue(root, out var groupUses))
					{
						groupUses = new List<ILInstruction>();
						externalUsesByGroup.Add(root, groupUses);
					}
					groupUses.AddRange(uses);
				}
				if (shared.Contains(f))
				{
					conflictedGroups.Add(root);
					continue;
				}
				if (directSection.TryGetValue(f, out var sec))
				{
					if (groupSection.TryGetValue(root, out var existingSec))
					{
						if (existingSec != sec)
							conflictedGroups.Add(root);
					}
					else
					{
						groupSection.Add(root, sec);
					}
				}
			}

			BlockContainer? FindDeferTargetContainer(ILFunction root)
			{
				externalUsesByGroup.TryGetValue(root, out var groupUses);
				// Walk only through enclosing Block/BlockContainer wrappers so we never hoist past an unbraced if/using/try boundary.
				for (ILInstruction? cur = switchContainer.Parent; cur is Block || cur is BlockContainer; cur = cur.Parent)
				{
					if (cur is BlockContainer candidate && activeBlockContainers.Contains(candidate))
					{
						if (groupUses == null || groupUses.All(u => u.IsDescendantOf(candidate)))
							return candidate;
					}
				}
				return null;
			}

			List<ILFunction>? remaining = null;
			foreach (var f in switchLocalFunctions)
			{
				var root = groups.Find(f);
				if (conflictedGroups.Contains(root) || !groupSection.TryGetValue(root, out var targetSection))
				{
					var deferTarget = FindDeferTargetContainer(root);
					if (deferTarget != null)
					{
						if (!deferredSwitchLocalFunctions.TryGetValue(deferTarget, out var deferred))
						{
							deferred = new List<ILFunction>();
							deferredSwitchLocalFunctions.Add(deferTarget, deferred);
						}
						deferred.Add(f);
					}
					else
					{
						remaining ??= new List<ILFunction>();
						remaining.Add(f);
					}
					continue;
				}

				BlockStatement targetBlock;
				if (targetSection.Statements.Count == 1 && targetSection.Statements.FirstOrDefault() is BlockStatement existingBlock)
				{
					targetBlock = existingBlock;
				}
				else
				{
					// Wrap loose section statements so the local function remains scoped to this section.
					targetBlock = new BlockStatement();
					foreach (var s in targetSection.Statements.ToArray())
					{
						s.Remove();
						targetBlock.Add(s);
					}
					targetSection.Statements.Add(targetBlock);
				}
				targetBlock.Add(TranslateLocalFunction(f));
			}
			return remaining;
		}

		private void ConvertSwitchSectionBody(Syntax.SwitchSection astSection, ILInstruction bodyInst)
		{
			var body = Convert(bodyInst);
			astSection.Statements.Add(body);
			if (!bodyInst.HasFlag(InstructionFlags.EndPointUnreachable))
			{
				// we need to insert 'break;'
				BlockStatement? block = body as BlockStatement;
				if (block != null)
				{
					block.Add(new BreakStatement());
				}
				else
				{
					astSection.Statements.Add(new BreakStatement());
				}
			}
		}

		/// <summary>Target block that a 'continue;' statement would jump to</summary>
		Block? continueTarget;
		/// <summary>Number of ContinueStatements that were created for the current continueTarget</summary>
		int continueCount;
		/// <summary>Maps blocks to cases. A null value marks the default case.</summary>
		Dictionary<Block, ConstantResolveResult?>? caseLabelMapping;

		protected internal override TranslatedStatement VisitBranch(Branch inst)
		{
			if (inst.TargetBlock == continueTarget)
			{
				continueCount++;
				return new ContinueStatement().WithILInstruction(inst);
			}
			if (caseLabelMapping != null && caseLabelMapping.TryGetValue(inst.TargetBlock, out var label))
			{
				if (label == null)
					return new GotoDefaultStatement().WithILInstruction(inst);
				return new GotoCaseStatement() { LabelExpression = exprBuilder.ConvertConstantValue(label, allowImplicitConversion: true) }
					.WithILInstruction(inst);
			}
			return new GotoStatement(EnsureUniqueLabel(inst.TargetBlock)).WithILInstruction(inst);
		}

		/// <summary>Target container that a 'break;' statement would break out of</summary>
		BlockContainer? breakTarget;
		/// <summary>Dictionary from BlockContainer to label name for 'goto of_container';</summary>
		readonly Dictionary<BlockContainer, string> endContainerLabels = new Dictionary<BlockContainer, string>();

		protected internal override TranslatedStatement VisitLeave(Leave inst)
		{
			if (inst.TargetContainer == breakTarget)
				return new BreakStatement().WithILInstruction(inst);
			if (inst.TargetContainer == currentReturnContainer)
			{
				if (currentIsIterator)
					return new YieldBreakStatement().WithILInstruction(inst);
				if (!inst.Value.MatchNop())
				{
					bool isLambdaOrExprTree = currentFunction.Kind is ILFunctionKind.ExpressionTree or ILFunctionKind.Delegate;
					var expr = exprBuilder.Translate(inst.Value, typeHint: currentResultType)
						.ConvertTo(currentResultType, exprBuilder, allowImplicitConversion: true);
					if (isLambdaOrExprTree && IsPossibleLossOfTypeInformation(expr.Type, currentResultType))
					{
						expr = new CastExpression(exprBuilder.ConvertType(currentResultType), expr)
							.WithRR(new ConversionResolveResult(currentResultType, expr.ResolveResult, Conversion.IdentityConversion)).WithoutILInstruction();
					}
					return new ReturnStatement(expr).WithILInstruction(inst);

					static bool IsPossibleLossOfTypeInformation(IType givenType, IType expectedType)
					{
						if (expectedType.ContainsAnonymousType())
							return false;
						if (NormalizeTypeVisitor.IgnoreNullability.EquivalentTypes(givenType, expectedType))
							return false;
						if (expectedType is TupleType { ElementNames.IsEmpty: false })
							return true;
						if (expectedType == SpecialType.Dynamic)
							return true;
						if (givenType == SpecialType.NullType)
							return true;
						return false;
					}
				}
				else
				{
					return new ReturnStatement().WithILInstruction(inst);
				}
			}
			if (continueTarget != null
				&& inst.TargetContainer.Parent is TryInstruction tryInstruction
				&& tryInstruction.Parent is Block block
				&& block.Instructions.LastOrDefault() is Branch branch
				&& branch.TargetBlock == continueTarget)
			{
				return new ContinueStatement().WithILInstruction(inst);
			}
			if (!endContainerLabels.TryGetValue(inst.TargetContainer, out string? label))
			{
				label = "end_" + inst.TargetLabel;
				if (!duplicateLabels.TryGetValue(label, out int count))
				{
					duplicateLabels.Add(label, 1);
				}
				else
				{
					duplicateLabels[label]++;
					label += "_" + (count + 1);
				}
				endContainerLabels.Add(inst.TargetContainer, label);
			}
			return new GotoStatement(label).WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitThrow(Throw inst)
		{
			var ex = exprBuilder.Translate(inst.Argument, typeHint: typeSystem.FindType(KnownTypeCode.Exception));
			return new ThrowStatement(ex).WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitRethrow(Rethrow inst)
		{
			return new ThrowStatement().WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitYieldReturn(YieldReturn inst)
		{
			var elementType = currentFunction.AsyncReturnType
				?? currentFunction.ReturnType.GetElementTypeFromIEnumerable(typeSystem, true, out _);
			var expr = exprBuilder.Translate(inst.Value, typeHint: elementType)
				.ConvertTo(elementType, exprBuilder, allowImplicitConversion: true);
			return new YieldReturnStatement {
				Expression = expr
			}.WithILInstruction(inst);
		}

		TryCatchStatement MakeTryCatch(ILInstruction tryBlock)
		{
			var tryBlockConverted = Convert(tryBlock);
			var tryCatch = tryBlockConverted as TryCatchStatement;
			if (tryCatch != null && tryCatch.FinallyBlock is null)
				return tryCatch; // extend existing try-catch
			tryCatch = new TryCatchStatement();
			tryCatch.TryBlock = tryBlockConverted as BlockStatement ?? new BlockStatement { tryBlockConverted };
			return tryCatch;
		}

		protected internal override TranslatedStatement VisitTryCatch(TryCatch inst)
		{
			var tryCatch = new TryCatchStatement();
			tryCatch.TryBlock = ConvertAsBlock(inst.TryBlock);
			foreach (var handler in inst.Handlers)
			{
				var catchClause = new CatchClause();
				catchClause.AddAnnotation(handler);
				var v = handler.Variable;
				if (v != null)
				{
					catchClause.AddAnnotation(new ILVariableResolveResult(v, v.Type));
					if (v.StoreCount > 1 || v.LoadCount > 0 || v.AddressCount > 0)
					{
						catchClause.VariableName = v.Name!;
						catchClause.Type = exprBuilder.ConvertType(v.Type);
					}
					else if (!v.Type.IsKnownType(KnownTypeCode.Object))
					{
						catchClause.Type = exprBuilder.ConvertType(v.Type);
					}
				}
				if (!handler.Filter.MatchLdcI4(1))
					catchClause.Condition = exprBuilder.TranslateCondition(handler.Filter);
				catchClause.Body = ConvertAsBlock(handler.Body);
				tryCatch.CatchClauses.Add(catchClause);
			}
			return tryCatch.WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitTryFinally(TryFinally inst)
		{
			var tryCatch = MakeTryCatch(inst.TryBlock);
			tryCatch.FinallyBlock = ConvertAsBlock(inst.FinallyBlock);
			return tryCatch.WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitTryFault(TryFault inst)
		{
			var tryCatch = new TryCatchStatement();
			tryCatch.TryBlock = ConvertAsBlock(inst.TryBlock);
			var faultBlock = ConvertAsBlock(inst.FaultBlock);
			var tryFaultStatement = new EmptyStatement();
			tryFaultStatement.AddTrailingTrivia(new Comment("try-fault"));
			faultBlock.Statements.InsertBefore(faultBlock.Statements.FirstOrDefault(), tryFaultStatement);
			faultBlock.Add(new ThrowStatement());
			tryCatch.CatchClauses.Add(new CatchClause { Body = faultBlock });
			return tryCatch.WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitLockInstruction(LockInstruction inst)
		{
			return new LockStatement {
				Expression = exprBuilder.Translate(inst.OnExpression),
				EmbeddedStatement = ConvertAsBlock(inst.Body)
			}.WithILInstruction(inst);
		}

		#region foreach construction
		static readonly InvocationExpression getEnumeratorPattern = new InvocationExpression(
			new Choice {
				new MemberReferenceExpression(new AnyNode("collection").ToExpression(), "GetEnumerator"),
				new MemberReferenceExpression(new AnyNode("collection").ToExpression(), "GetAsyncEnumerator")
			}
		);
		static readonly InvocationExpression extensionGetEnumeratorPattern = new InvocationExpression(
			new Choice {
				new MemberReferenceExpression(new AnyNode("type").ToExpression(), "GetEnumerator"),
				new MemberReferenceExpression(new AnyNode("type").ToExpression(), "GetAsyncEnumerator")
			},
			new AnyNode("collection")
		);
		static readonly Expression moveNextConditionPattern = new Choice {
			new InvocationExpression(new MemberReferenceExpression(new NamedNode("enumerator", new IdentifierExpression(Pattern.AnyString)), "MoveNext")),
			new UnaryOperatorExpression(UnaryOperatorType.Await, new InvocationExpression(new MemberReferenceExpression(new NamedNode("enumerator", new IdentifierExpression(Pattern.AnyString)), "MoveNextAsync")))
		};

		protected internal override TranslatedStatement VisitUsingInstruction(UsingInstruction inst)
		{
			var resource = exprBuilder.Translate(inst.ResourceExpression);
			var transformed = TransformToForeach(inst, resource);
			if (transformed != null)
				return transformed.WithILInstruction(inst);
			AstNode usingInit = resource.Expression;
			var var = inst.Variable;
			KnownTypeCode knownTypeCode;
			IType disposeType;
			string disposeTypeMethodName;
			if (inst.IsAsync)
			{
				knownTypeCode = KnownTypeCode.IAsyncDisposable;
				disposeType = exprBuilder.compilation.FindType(KnownTypeCode.IAsyncDisposable);
				disposeTypeMethodName = "DisposeAsync";
			}
			else
			{
				knownTypeCode = KnownTypeCode.IDisposable;
				disposeType = exprBuilder.compilation.FindType(KnownTypeCode.IDisposable);
				disposeTypeMethodName = "Dispose";
			}
			if (!IsValidInCSharp(inst, knownTypeCode))
			{
				Debug.Assert(var.Kind == VariableKind.UsingLocal);
				var.Kind = VariableKind.Local;
				var disposeVariable = currentFunction.RegisterVariable(
					VariableKind.Local, disposeType,
					AssignVariableNames.GenerateVariableName(currentFunction, disposeType, decompileRun.UsingScope)
				);
				Expression disposeInvocation = new InvocationExpression(new MemberReferenceExpression(exprBuilder.ConvertVariable(disposeVariable).Expression, disposeTypeMethodName));
				if (inst.IsAsync)
				{
					disposeInvocation = new UnaryOperatorExpression { Expression = disposeInvocation, Operator = UnaryOperatorType.Await };
				}
				return new BlockStatement {
					new ExpressionStatement(new AssignmentExpression(exprBuilder.ConvertVariable(var).Expression, resource.Expression.Detach())),
					new TryCatchStatement {
						TryBlock = ConvertAsBlock(inst.Body),
						FinallyBlock = new BlockStatement() {
							new ExpressionStatement(new AssignmentExpression(exprBuilder.ConvertVariable(disposeVariable).Expression, new AsExpression(exprBuilder.ConvertVariable(var).Expression, exprBuilder.ConvertType(disposeType)))),
							new IfElseStatement {
								Condition = new BinaryOperatorExpression(exprBuilder.ConvertVariable(disposeVariable), BinaryOperatorType.InEquality, new NullReferenceExpression()),
								TrueStatement = new ExpressionStatement(disposeInvocation)
							}
						}
					},
				}.WithILInstruction(inst);
			}
			else
			{
				if (var.LoadCount > 0 || var.AddressCount > 0)
				{
					var type = settings.AnonymousTypes && var.Type.ContainsAnonymousType() ? new SimpleType("var") : exprBuilder.ConvertType(var.Type);
					if (!type.IsVar())
					{
						// Unlike "using (expr)", the declaration spells out the type, so the
						// resource may leave conversions to it implicit.
						resource = resource.ConvertTo(var.Type, exprBuilder, allowImplicitConversion: true);
					}
					var vds = new VariableDeclarationStatement(type, var.Name!, resource);
					vds.Variables.Single().AddAnnotation(new ILVariableResolveResult(var, var.Type));
					usingInit = vds;
				}
				return new UsingStatement {
					ResourceAcquisition = usingInit,
					IsAsync = inst.IsAsync,
					EmbeddedStatement = ConvertAsBlock(inst.Body)
				}.WithILInstruction(inst);
			}

			bool IsValidInCSharp(UsingInstruction inst, KnownTypeCode code)
			{
				if (inst.ResourceExpression.MatchLdNull())
					return true;
				if (inst.IsRefStruct)
					return true;
				return NullableType.GetUnderlyingType(var.Type).GetAllBaseTypes().Any(b => b.IsKnownType(code));
			}
		}

		bool MatchGetEnumeratorPattern(Expression resource, out Match m, out bool isAsync)
		{
			isAsync = false;
			if (settings.ExtensionMethods && settings.ForEachWithGetEnumeratorExtension)
			{
				// Check if the resource expression matches the GetEnumerator pattern ...
				m = getEnumeratorPattern.Match(resource);
				if (!m.Success)
				{
					// ... or the extension GetEnumeratorPattern. CallBuilder writes the call this
					// way when extension method syntax would not resolve back to the method, e.g.
					// where two imported namespaces both offer a GetEnumerator extension.
					m = extensionGetEnumeratorPattern.Match(resource);
					if (!m.Success)
						return false;
					// Validate that the invocation is an extension method invocation.
					if (!(resource.GetSymbol() is IMethod method
						&& exprBuilder.resolver.CanTransformToExtensionMethodCall(method, true)))
					{
						return false;
					}
				}
			}
			else
			{
				// Check if the resource expression matches the GetEnumerator pattern.
				m = getEnumeratorPattern.Match(resource);
				if (!m.Success)
					return false;
				// An extension GetEnumerator written in extension method syntax is spelled like an
				// instance call, so the pattern alone no longer tells them apart.
				if (resource.GetSymbol() is IMethod { IsExtensionMethod: true })
					return false;
			}
			isAsync = ((MemberReferenceExpression)((InvocationExpression)resource).Target).MemberName == "GetAsyncEnumerator";
			return true;
		}

		Statement? TransformToForeach(UsingInstruction inst, Expression resource)
		{
			if (!settings.ForEachStatement)
			{
				return null;
			}
			if (!MatchGetEnumeratorPattern(resource, out Match m, out bool isAsync))
				return null;
			// The using body must be a BlockContainer.
			if (!(inst.Body is BlockContainer container))
				return null;
			if (isAsync != inst.IsAsync)
				return null;
			// If there's another BlockContainer nested in this container and it only has one child block, unwrap it.
			// If there's an extra leave inside the block, extract it into optionalReturnAfterLoop.
			var loopContainer = UnwrapNestedContainerIfPossible(container, out var optionalLeaveAfterLoop);
			// The using-variable is the enumerator.
			return TransformToForeach(container, loopContainer, optionalLeaveAfterLoop, inst.Variable, isAsync, m, inst.ResourceExpression);
		}

		/// <summary>
		/// Transforms the bare pattern 'enumerator = collection.GetEnumerator(); while (enumerator.MoveNext()) { ... }'
		/// (without any using/try-finally) into a foreach statement. The compiler emits this shape when the
		/// enumerator type can never require disposal: a struct or a sealed class that does not implement
		/// IDisposable.
		/// The pattern spans two consecutive instructions; on success, <paramref name="i"/> is advanced
		/// past the loop container.
		/// </summary>
		Statement? TransformToForeachWithoutDispose(Block block, ref int i)
		{
			if (!(block.Instructions[i] is StLoc storeInst
				&& i + 1 < block.Instructions.Count
				&& block.Instructions[i + 1] is BlockContainer { Kind: ContainerKind.While } loopContainer))
			{
				return null;
			}
			var transformed = TransformToForeachWithoutDispose(storeInst, loopContainer);
			if (transformed == null)
				return null;
			i++;
			return transformed.WithILInstruction(loopContainer);
		}

		Statement? TransformToForeachWithoutDispose(StLoc storeInst, BlockContainer loopContainer)
		{
			if (!settings.ForEachStatement)
				return null;
			var enumeratorVar = storeInst.Variable;
			if (!(enumeratorVar.Kind == VariableKind.Local || enumeratorVar.Kind == VariableKind.StackSlot))
				return null;
			if (!EnumeratorTypeCanNeverBeDisposable(enumeratorVar.Type))
				return null;
			// The enumerator variable must not be used outside of the loop.
			if (!VariableIsOnlyUsedInBlock(storeInst, loopContainer, loopContainer))
				return null;
			var resource = exprBuilder.Translate(storeInst.Value).Expression;
			if (!MatchGetEnumeratorPattern(resource, out Match m, out bool isAsync))
				return null;
			// Async enumerators always implement IAsyncDisposable, so they cannot occur in this pattern.
			if (isAsync)
				return null;
			return TransformToForeach(loopContainer, loopContainer, null, enumeratorVar, isAsync: false, m, storeInst.Value);
		}

		bool EnumeratorTypeCanNeverBeDisposable(IType type)
		{
			ITypeDefinition? typeDef = type.GetDefinition();
			if (typeDef == null)
				return false;
			switch (typeDef.Kind)
			{
				case TypeKind.Struct:
					// A ref struct may use pattern-based disposal via a Dispose method.
					if (typeDef.IsByRefLike)
						return false;
					break;
				case TypeKind.Class:
					// A non-sealed class would be enumerated with a
					// 'finally { (enumerator as IDisposable)?.Dispose(); }' block instead.
					if (!typeDef.IsSealed)
						return false;
					break;
				default:
					return false;
			}
			return !type.GetAllBaseTypes().Any(t => t.IsKnownType(KnownTypeCode.IDisposable));
		}

		Statement? TransformToForeach(BlockContainer container, BlockContainer loopContainer, Leave? optionalLeaveAfterLoop, ILVariable enumeratorVar, bool isAsync, Match m, ILInstruction resourceExpression)
		{
			// Detect whether we're dealing with a while loop with multiple embedded statements.
			if (loopContainer.Kind != ContainerKind.While)
				return null;
			if (!loopContainer.MatchConditionBlock(loopContainer.EntryPoint, out var conditionInst, out var body))
				return null;
			// The loop condition must be a call to enumerator.MoveNext()
			var condition = exprBuilder.TranslateCondition(conditionInst);
			var m2 = moveNextConditionPattern.Match(condition.Expression);
			if (!m2.Success)
				return null;
			if (condition.Expression is UnaryOperatorExpression { Operator: UnaryOperatorType.Await } != isAsync)
				return null;
			// Check enumerator variable references.
			var enumeratorVar2 = m2.Get<IdentifierExpression>("enumerator").Single().GetILVariable();
			if (enumeratorVar2 != enumeratorVar)
				return null;
			// Detect which foreach-variable transformation is necessary/possible.
			var transformation = DetectGetCurrentTransformation(container, body, loopContainer, enumeratorVar, conditionInst, out var singleGetter, out var foreachVariable);
			if (transformation == RequiredGetCurrentTransformation.NoForeach)
				return null;
			// Extract in-expression
			var collectionExpr = m.Get<Expression>("collection").Single();
			// Special case: foreach (var item in this) is decompiled as foreach (var item in base)
			// but a base reference is not valid in this context.
			if (collectionExpr is BaseReferenceExpression)
			{
				collectionExpr = new ThisReferenceExpression().CopyAnnotationsFrom(collectionExpr);
			}
			else if (IsDynamicCastToIEnumerable(collectionExpr, out var dynamicExpr))
			{
				collectionExpr = dynamicExpr.Detach();
			}
			// Handle explicit casts:
			// This is the case if an explicit type different from the collection-item-type was used.
			// For example: foreach (ClassA item in nonGenericEnumerable)
			var type = singleGetter!.Method.ReturnType;
			ILInstruction instToReplace = singleGetter;
			bool useVar = false;
			switch (instToReplace.Parent)
			{
				case CastClass cc:
					type = cc.Type;
					instToReplace = cc;
					break;
				case UnboxAny ua:
					type = ua.Type;
					instToReplace = ua;
					break;
				default:
					if (TupleType.IsTupleCompatible(type, out _))
					{
						// foreach with get_Current returning a tuple type, let's check which type "var" would infer:
						var foreachRR = exprBuilder.resolver.ResolveForeach(collectionExpr.GetResolveResult());
						if (EqualErasedType(type, foreachRR.ElementType))
						{
							type = foreachRR.ElementType;
							useVar = true;
						}
					}
					break;
			}

			VariableDesignation? designation = null;

			// Handle the required foreach-variable transformation:
			switch (transformation)
			{
				case RequiredGetCurrentTransformation.UseExistingVariable:
					if (foreachVariable!.Type.Kind != TypeKind.Dynamic)
						foreachVariable.Type = type;
					foreachVariable.Kind = VariableKind.ForeachLocal;
					foreachVariable.Name = AssignVariableNames.GenerateForeachVariableName(currentFunction, collectionExpr.Annotation<ILInstruction>(), decompileRun.UsingScope, foreachVariable);
					break;
				case RequiredGetCurrentTransformation.IntroduceNewVariable:
					foreachVariable = currentFunction.RegisterVariable(
						VariableKind.ForeachLocal, type,
						AssignVariableNames.GenerateForeachVariableName(currentFunction, collectionExpr.Annotation<ILInstruction>(), decompileRun.UsingScope)
					);
					instToReplace.ReplaceWith(new LdLoc(foreachVariable));
					body.Instructions.Insert(0, new StLoc(foreachVariable, instToReplace));
					break;
				case RequiredGetCurrentTransformation.IntroduceNewVariableAndLocalCopy:
					foreachVariable = currentFunction.RegisterVariable(
						VariableKind.ForeachLocal, type,
						AssignVariableNames.GenerateForeachVariableName(currentFunction, collectionExpr.Annotation<ILInstruction>(), decompileRun.UsingScope)
					);
					var localCopyVariable = currentFunction.RegisterVariable(
						VariableKind.Local, type,
						AssignVariableNames.GenerateVariableName(currentFunction, type, decompileRun.UsingScope)
					);
					instToReplace.Parent!.ReplaceWith(new LdLoca(localCopyVariable));
					body.Instructions.Insert(0, new StLoc(localCopyVariable, new LdLoc(foreachVariable)));
					body.Instructions.Insert(0, new StLoc(foreachVariable, instToReplace));
					break;
				case RequiredGetCurrentTransformation.Deconstruction:
					useVar = true;
					designation = TranslateDeconstructionDesignation((DeconstructInstruction)body.Instructions[0], isForeach: true);
					break;
			}

			if (designation == null)
			{
				designation = new SingleVariableDesignation { Identifier = foreachVariable!.Name! };
				// Add the variable annotation for highlighting
				designation.AddAnnotation(new ILVariableResolveResult(foreachVariable, foreachVariable.Type));
			}

			// Convert the modified body to C# AST:
			var whileLoopBlock = ConvertAsBlock(container);
			var whileLoop = (WhileStatement)whileLoopBlock.First();
			var foreachBody = (BlockStatement)whileLoop.EmbeddedStatement.Detach();

			// Remove the first statement, as it is the foreachVariable = enumerator.Current; statement.
			Statement firstStatement = foreachBody.Statements.First();
			if (firstStatement is LabelStatement)
			{
				// skip the entry-point label, if any; the assignment statement always follows it
				firstStatement = firstStatement.GetNextStatement()!;
			}
			Debug.Assert(firstStatement is ExpressionStatement);
			firstStatement.Remove();

			if (settings.AnonymousTypes && type.ContainsAnonymousType())
				useVar = true;

			// Construct the foreach loop.
			var foreachStmt = new ForeachStatement {
				IsAsync = isAsync,
				VariableType = useVar ? new SimpleType("var") : exprBuilder.ConvertType(foreachVariable!.Type),
				VariableDesignation = designation,
				InExpression = collectionExpr.Detach(),
				EmbeddedStatement = foreachBody
			};
			foreachStmt.AddAnnotation(new ForeachAnnotation(resourceExpression, conditionInst, singleGetter));
			foreachStmt.CopyAnnotationsFrom(whileLoop);
			// If there was an optional return statement, return it as well.
			// If there were labels or any other statements in the whileLoopBlock, move them after the foreach
			// loop.
			if (optionalLeaveAfterLoop != null || whileLoopBlock.Statements.Count > 1)
			{
				var block = new BlockStatement {
					Statements = {
						foreachStmt
					}
				};
				if (optionalLeaveAfterLoop != null)
				{
					block.Statements.Add(optionalLeaveAfterLoop.AcceptVisitor(this));
				}
				if (whileLoopBlock.Statements.Count > 1)
				{
					block.Statements.AddRange(whileLoopBlock.Statements
						.Skip(1)
						.SkipWhile(s => s.Annotations.Any(a => a == optionalLeaveAfterLoop))
						.Select(SyntaxExtensions.Detach));
				}
				return block;
			}
			return foreachStmt;
		}

		internal static VariableDesignation TranslateDeconstructionDesignation(DeconstructInstruction inst, bool isForeach)
		{
			var assignments = inst.Assignments.Instructions;
			int assignmentPos = 0;

			return ConstructDesignation(inst.Pattern);

			VariableDesignation ConstructDesignation(MatchInstruction matchInstruction)
			{
				var designations = new ParenthesizedVariableDesignation();
				foreach (var subPattern in matchInstruction.SubPatterns.Cast<MatchInstruction>())
				{
					if (subPattern.IsVar)
					{
						var designation = new SingleVariableDesignation();
						if (subPattern.HasDesignator)
						{
							ILVariable v = ((StLoc)assignments[assignmentPos]).Variable;
							if (isForeach)
								v.Kind = VariableKind.ForeachLocal;
							designation.Identifier = v.Name!;
							designation.AddAnnotation(new ILVariableResolveResult(v));
							assignmentPos++;
						}
						else
						{
							designation.Identifier = "_";
						}
						designations.VariableDesignations.Add(designation);
					}
					else
					{
						designations.VariableDesignations.Add(ConstructDesignation(subPattern));
					}
				}
				designations.AddAnnotation(matchInstruction);
				return designations;
			}
		}

		static bool EqualErasedType(IType a, IType b)
		{
			return NormalizeTypeVisitor.TypeErasure.EquivalentTypes(a, b);
		}

		private bool IsDynamicCastToIEnumerable(Expression expr, [NotNullWhen(true)] out Expression? dynamicExpr)
		{
			if (!(expr is CastExpression cast))
			{
				dynamicExpr = null;
				return false;
			}
			dynamicExpr = cast.Expression;
			if (!(expr.GetResolveResult() is ConversionResolveResult crr))
				return false;
			if (!crr.Type.IsKnownType(KnownTypeCode.IEnumerable))
				return false;
			return crr.Input.Type.Kind == TypeKind.Dynamic;
		}

		/// <summary>
		/// Unwraps a nested BlockContainer, if container contains only a single block,
		/// and that single block contains only a BlockContainer followed by a Leave instruction.
		/// If the leave instruction is a return that carries a value, the container is unwrapped only
		/// if the value has no side-effects.
		/// Otherwise returns the unmodified container.
		/// </summary>
		/// <param name="optionalLeaveInst">If the leave is a return/break and has no side-effects, we can move the return out of the using-block and put it after the loop, otherwise returns null.</param>
		BlockContainer UnwrapNestedContainerIfPossible(BlockContainer container, out Leave? optionalLeaveInst)
		{
			optionalLeaveInst = null;
			// Check block structure:
			if (container.Blocks.Count != 1)
				return container;
			var nestedBlock = container.Blocks[0];
			if (nestedBlock.Instructions.Count != 2 ||
				!(nestedBlock.Instructions[0] is BlockContainer nestedContainer) ||
				!(nestedBlock.Instructions[1] is Leave leave))
				return container;
			// If the leave has no value, just unwrap the BlockContainer.
			if (leave.MatchLeave(container))
				return nestedContainer;
			// If the leave is a return/break, we can move it out of the using-block and put it after the loop
			// (but only if the value doesn't have side-effects)
			if (SemanticHelper.IsPure(leave.Value.Flags))
			{
				optionalLeaveInst = leave;
				return nestedContainer;
			}
			return container;
		}

		enum RequiredGetCurrentTransformation
		{
			/// <summary>
			/// Foreach transformation not possible.
			/// </summary>
			NoForeach,
			/// <summary>
			/// Uninline the stloc foreachVar(call get_Current()) and insert it as first statement in the loop body.
			/// <code>
			///	... (stloc foreachVar(call get_Current()) ...
			///	=>
			///	stloc foreachVar(call get_Current())
			///	... (ldloc foreachVar) ...
			/// </code>
			/// </summary>
			UseExistingVariable,
			/// <summary>
			/// No store was found, thus create a new variable and use it as foreach variable.
			/// <code>
			///	... (call get_Current()) ...
			///	=>
			///	stloc foreachVar(call get_Current())
			///	... (ldloc foreachVar) ...
			/// </code>
			/// </summary>
			IntroduceNewVariable,
			/// <summary>
			/// No store was found, thus create a new variable and use it as foreach variable.
			/// Additionally it is necessary to copy the value of the foreach variable to another local
			/// to allow safe modification of its value.
			/// <code>
			///	... addressof(call get_Current()) ...
			///	=>
			///	stloc foreachVar(call get_Current())
			///	stloc copy(ldloc foreachVar)
			///	... (ldloca copy) ...
			/// </code>
			/// </summary>
			IntroduceNewVariableAndLocalCopy,
			/// <summary>
			/// call get_Current() is the tested operand of a deconstruct instruction.
			/// and the deconstruct instruction is the first statement in the loop body.
			/// </summary>
			Deconstruction,
		}

		/// <summary>
		/// Determines whether <paramref name="enumerator"/> is only used once inside <paramref name="loopBody"/> for accessing the Current property.
		/// </summary>
		/// <param name="usingContainer">The using body container. This is only used for variable usage checks.</param>
		/// <param name="loopBody">The loop body. The first statement of this block is analyzed.</param>
		/// <param name="enumerator">The current enumerator.</param>
		/// <param name="moveNextUsage">The call MoveNext(ldloc enumerator) pattern.</param>
		/// <param name="singleGetter">Returns the call instruction invoking Current's getter.</param>
		/// <param name="foreachVariable">Returns the the foreach variable, if a suitable was found. This variable is only assigned once and its assignment is the first statement in <paramref name="loopBody"/>.</param>
		/// <returns><see cref="RequiredGetCurrentTransformation"/> for details.</returns>
		RequiredGetCurrentTransformation DetectGetCurrentTransformation(BlockContainer usingContainer, Block loopBody, BlockContainer loopContainer, ILVariable enumerator, ILInstruction moveNextUsage, out CallInstruction? singleGetter, out ILVariable? foreachVariable)
		{
			singleGetter = null;
			foreachVariable = null;
			var loads = enumerator.LoadInstructions.OfType<ILInstruction>()
				.Concat(enumerator.AddressInstructions.OfType<ILInstruction>())
				.Where(ld => !ld.IsDescendantOf(moveNextUsage))
				.ToArray();
			// enumerator is used in multiple locations or not in conjunction with get_Current
			// => no foreach
			if (loads.Length != 1 || !ParentIsCurrentGetter(loads[0]))
				return RequiredGetCurrentTransformation.NoForeach;
			singleGetter = (CallInstruction)loads[0].Parent!;
			// singleGetter is not part of the first instruction in body or cannot be uninlined
			// => no foreach
			if (!(singleGetter.IsDescendantOf(loopBody.Instructions[0])
				&& ILInlining.CanUninline(singleGetter, loopBody.Instructions[0])))
			{
				return RequiredGetCurrentTransformation.NoForeach;
			}
			if (loopBody.Instructions[0] is DeconstructInstruction deconstruction
				&& CanBeDeconstructedInForeach(deconstruction, singleGetter, usingContainer, loopContainer))
			{
				return RequiredGetCurrentTransformation.Deconstruction;
			}
			ILInstruction inst = singleGetter;
			// in some cases, i.e. foreach variable with explicit type different from the collection-item-type,
			// the result of call get_Current is casted.
			while (inst.Parent is UnboxAny || inst.Parent is CastClass)
				inst = inst.Parent;
			// One variable was found.
			if (inst.Parent is StLoc stloc && (stloc.Variable.Kind == VariableKind.Local || stloc.Variable.Kind == VariableKind.StackSlot))
			{
				// Must be a plain assignment expression and variable must only be used in 'body' + only assigned once.
				if (stloc.Parent == loopBody && VariableIsOnlyUsedInBlock(stloc, usingContainer, loopContainer))
				{
					foreachVariable = stloc.Variable;
					return RequiredGetCurrentTransformation.UseExistingVariable;
				}
			}
			// In optimized Roslyn code it can happen that the foreach variable is referenced via addressof
			// We only do this unwrapping if where dealing with a custom struct type.
			if (CurrentIsStructSetterTarget(inst, singleGetter))
			{
				return RequiredGetCurrentTransformation.IntroduceNewVariableAndLocalCopy;
			}
			// No suitable variable was found: we need a new one.
			return RequiredGetCurrentTransformation.IntroduceNewVariable;
		}

		bool CanBeDeconstructedInForeach(DeconstructInstruction deconstruction, ILInstruction singleGetter, BlockContainer usingContainer, BlockContainer loopContainer)
		{
			ILInstruction testedOperand = deconstruction.Pattern.TestedOperand;
			if (testedOperand != singleGetter)
			{
				if (!(testedOperand is AddressOf addressOf && addressOf.Value == singleGetter))
					return false;
			}
			if (deconstruction.Init.Count > 0)
				return false;
			if (deconstruction.Conversions.Instructions.Count > 0)
				return false;
			var operandType = singleGetter.InferType(this.typeSystem);
			var expectedType = deconstruction.Pattern.Variable.Type;
			if (!NormalizeTypeVisitor.TypeErasure.EquivalentTypes(operandType, expectedType))
				return false;
			var usedVariables = new HashSet<ILVariable>(ILVariableEqualityComparer.Instance);
			foreach (var item in deconstruction.Assignments.Instructions)
			{
				if (!item.MatchStLoc(out var v, out var value))
					return false;
				expectedType = ((LdLoc)value).Variable.Type;
				if (!NormalizeTypeVisitor.TypeErasure.EquivalentTypes(v.Type, expectedType))
					return false;
				if (!(v.Kind == VariableKind.StackSlot || v.Kind == VariableKind.Local))
					return false;
				if (!VariableIsOnlyUsedInBlock((StLoc)item, usingContainer, loopContainer))
					return false;
				if (!(v.CaptureScope == null || v.CaptureScope == usingContainer))
					return false;
				if (!usedVariables.Add(v))
					return false;
			}
			return true;
		}

		/// <summary>
		/// Determines whether storeInst.Variable is only assigned once and used only inside <paramref name="usingContainer"/>.
		/// Loads by reference (ldloca) are only allowed in the context of this pointer in call instructions,
		/// or as target of ldobj.
		/// (This only applies to value types.)
		/// </summary>
		bool VariableIsOnlyUsedInBlock(StLoc storeInst, BlockContainer usingContainer, BlockContainer loopContainer)
		{
			if (storeInst.Variable.LoadInstructions.Any(ld => !ld.IsDescendantOf(usingContainer)))
				return false;
			if (storeInst.Variable.AddressInstructions.Any(inst => !AddressUseAllowed(inst)))
				return false;
			if (storeInst.Variable.StoreInstructions.OfType<ILInstruction>().Any(st => st != storeInst))
				return false;
			if (!(storeInst.Variable.CaptureScope == null || storeInst.Variable.CaptureScope == loopContainer))
				return false;
			return true;

			bool AddressUseAllowed(LdLoca la)
			{
				if (!la.IsDescendantOf(usingContainer))
					return false;
				if (ILInlining.IsUsedAsThisPointerInCall(la) && !IsTargetOfSetterCall(la, la.Variable.Type))
					return true;
				var current = la.Parent;
				while (current is LdFlda next)
				{
					current = next.Parent;
				}
				return current is LdObj;
			}
		}

		/// <summary>
		/// Returns true if singleGetter is a value type and its address is used as setter target.
		/// </summary>
		bool CurrentIsStructSetterTarget(ILInstruction inst, CallInstruction singleGetter)
		{
			if (!(inst.Parent is AddressOf addr))
				return false;
			return IsTargetOfSetterCall(addr, singleGetter.Method.ReturnType);
		}

		bool IsTargetOfSetterCall(ILInstruction inst, IType targetType)
		{
			if (inst.ChildIndex != 0)
				return false;
			if (targetType.IsReferenceType ?? false)
				return false;
			switch (inst.Parent!.OpCode)
			{
				case OpCode.Call:
				case OpCode.CallVirt:
					var targetMethod = ((CallInstruction)inst.Parent).Method;
					if (!targetMethod.IsAccessor || targetMethod.IsStatic)
						return false;
					switch (targetMethod.AccessorOwner)
					{
						case IProperty p:
							return targetMethod.AccessorKind == System.Reflection.MethodSemanticsAttributes.Setter;
						default:
							return true;
					}
				default:
					return false;
			}
		}

		bool ParentIsCurrentGetter(ILInstruction inst)
		{
			return inst.Parent is CallInstruction cv && cv.Method.IsAccessor &&
				cv.Method.AccessorKind == System.Reflection.MethodSemanticsAttributes.Getter;
		}
		#endregion

		protected internal override TranslatedStatement VisitPinnedRegion(PinnedRegion inst)
		{
			var fixedStmt = new FixedStatement();
			fixedStmt.Type = exprBuilder.ConvertType(inst.Variable.Type);
			Expression initExpr;
			if (inst.Init is GetPinnableReference gpr)
			{
				if (gpr.Method != null)
				{
					IType expectedType = gpr.Method.IsStatic ? gpr.Method.Parameters[0].Type : gpr.Method.DeclaringType;
					initExpr = exprBuilder.Translate(gpr.Argument, typeHint: expectedType).ConvertTo(expectedType, exprBuilder);
				}
				else
				{
					initExpr = exprBuilder.Translate(gpr.Argument);
				}
			}
			else
			{
				IType refType = inst.Variable.Type;
				if (refType is PointerType pointerType)
				{
					refType = new ByReferenceType(pointerType.ElementType);
				}
				initExpr = exprBuilder.Translate(inst.Init, typeHint: refType).ConvertTo(refType, exprBuilder);
				if (initExpr is DirectionExpression dirExpr)
				{
					if (dirExpr.Expression is UnaryOperatorExpression uoe && uoe.Operator == UnaryOperatorType.Dereference)
					{
						initExpr = uoe.Expression.Detach();
					}
					else
					{
						initExpr = new UnaryOperatorExpression(UnaryOperatorType.AddressOf, dirExpr.Expression.Detach())
							.WithRR(new ResolveResult(inst.Variable.Type));
					}
				}
				if (initExpr.GetResolveResult()?.Type.Kind == TypeKind.Pointer
					&& !IsAddressOfMoveableVar(initExpr)
					&& !IsFixedSizeBuffer(initExpr)
					&& refType is ByReferenceType brt)
				{
					// C# doesn't allow pinning an already-unmanaged pointer
					//   fixed (int* ptr = existing_ptr) {} -> invalid
					//   fixed (int* ptr = &existing_ptr->field) {} -> invalid
					//   fixed (int* ptr = &local_var) {} -> invalid
					// We work around this by instead doing:
					//   fixed (int* ptr = &Unsafe.AsRef<int>(existing_ptr))
					var asRefCall = exprBuilder.CallUnsafeIntrinsic(
						name: "AsRef",
						arguments: new Expression[] { initExpr },
						returnType: brt.ElementType,
						typeArguments: new IType[] { brt.ElementType }
					);
					initExpr = new UnaryOperatorExpression(UnaryOperatorType.AddressOf, asRefCall)
							.WithRR(new ResolveResult(inst.Variable.Type));
				}
			}
			fixedStmt.Variables.Add(new VariableInitializer(inst.Variable.Name!, initExpr).WithILVariable(inst.Variable));
			fixedStmt.EmbeddedStatement = Convert(inst.Body);
			return fixedStmt.WithILInstruction(inst);
		}

		private static bool IsAddressOfMoveableVar(Expression initExpr)
		{
			if (initExpr is UnaryOperatorExpression { Operator: UnaryOperatorType.AddressOf } uoe)
			{
				var inst = uoe.Expression.Annotation<ILInstruction>();
				return !(inst != null && PointerArithmeticOffset.IsFixedVariable(inst));
			}
			return false;
		}

		private static bool IsFixedSizeBuffer(Expression initExpr)
		{
			var mrr = initExpr.GetResolveResult() as MemberResolveResult;
			return mrr?.Member is IField f && CSharpDecompiler.IsFixedField(f, out _, out _);
		}

		protected internal override TranslatedStatement VisitBlock(Block block)
		{
			if (block.Kind != BlockKind.ControlFlow)
				return Default(block);
			// Block without container
			BlockStatement blockStatement = new BlockStatement();
			for (int i = 0; i < block.Instructions.Count; i++)
			{
				if (TransformToForeachWithoutDispose(block, ref i) is Statement foreachStmt)
				{
					blockStatement.Add(foreachStmt);
					continue;
				}
				blockStatement.Add(Convert(block.Instructions[i]));
			}
			if (block.FinalInstruction.OpCode != OpCode.Nop)
				blockStatement.Add(Convert(block.FinalInstruction));
			return blockStatement.WithILInstruction(block);
		}

		protected internal override TranslatedStatement VisitBlockContainer(BlockContainer container)
		{
			if (container.Kind != ContainerKind.Normal && container.EntryPoint.IncomingEdgeCount > 1)
			{
				var oldContinueTarget = continueTarget;
				var oldContinueCount = continueCount;
				var oldBreakTarget = breakTarget;
				activeBlockContainers.Add(container);
				Statement loop;
				try
				{
					loop = ConvertLoop(container);
				}
				finally
				{
					activeBlockContainers.Remove(container);
				}
				loop.AddAnnotation(container);
				continueTarget = oldContinueTarget;
				continueCount = oldContinueCount;
				breakTarget = oldBreakTarget;
				return loop.WithILInstruction(container);
			}
			else if (container.EntryPoint.Instructions.Count == 1 && container.EntryPoint.Instructions[0] is SwitchInstruction switchInst)
			{
				var switchStmt = TranslateSwitch(container, switchInst, out var remainingLocalFunctions).WithILInstruction(container);
				if (remainingLocalFunctions == null)
					return switchStmt;
				// Hoist shared or cross-section switch local functions immediately after the switch when no enclosing container applies.
				var blockStmt = new BlockStatement();
				blockStmt.Add(switchStmt);
				foreach (var localFunction in remainingLocalFunctions)
				{
					blockStmt.Add(TranslateLocalFunction(localFunction));
				}
				return blockStmt.WithoutILInstruction();
			}
			else
			{
				activeBlockContainers.Add(container);
				BlockStatement blockStmt;
				try
				{
					blockStmt = ConvertBlockContainer(container, false);
				}
				finally
				{
					activeBlockContainers.Remove(container);
				}
				return blockStmt.WithILInstruction(container);
			}
		}

		Statement ConvertLoop(BlockContainer container)
		{
			ILInstruction? condition;
			Block? loopBody;
			BlockStatement blockStatement;
			continueCount = 0;
			breakTarget = container;
			switch (container.Kind)
			{
				case ContainerKind.Loop:
					continueTarget = container.EntryPoint;
					blockStatement = ConvertBlockContainer(container, true);
					Debug.Assert(continueCount < container.EntryPoint.IncomingEdgeCount);
					Debug.Assert(blockStatement.Statements.First() is LabelStatement);
					if (container.EntryPoint.IncomingEdgeCount == continueCount + 1)
					{
						// Remove the entrypoint label if all jumps to the label were replaced with 'continue;' statements
						blockStatement.Statements.First().Remove();
					}

					if (blockStatement.LastOrDefault() is ContinueStatement continueStmt)
						continueStmt.Remove();
					DeclareLocalFunctions(currentFunction, container, blockStatement);
					return new WhileStatement(new PrimitiveExpression(true), blockStatement);
				case ContainerKind.While:
					continueTarget = container.EntryPoint;
					if (!container.MatchConditionBlock(continueTarget, out condition, out loopBody))
						throw new NotSupportedException("Invalid condition block in while loop.");
					blockStatement = ConvertAsBlock(loopBody);
					if (!loopBody.HasFlag(InstructionFlags.EndPointUnreachable))
						blockStatement.Add(new BreakStatement());
					blockStatement = ConvertBlockContainer(blockStatement, container, container.Blocks.Skip(1).Except(new[] { loopBody }), true);
					Debug.Assert(continueCount < container.EntryPoint.IncomingEdgeCount);
					if (continueCount + 1 < container.EntryPoint.IncomingEdgeCount)
					{
						// There's an incoming edge to the entry point (=while condition) that wasn't represented as "continue;"
						// -> emit a real label
						// We'll also remove any "continue;" in front of the label, as it's redundant.
						if (blockStatement.LastOrDefault() is ContinueStatement)
							blockStatement.Last().Remove();
						blockStatement.Add(new LabelStatement { Label = EnsureUniqueLabel(container.EntryPoint) });
					}

					if (blockStatement.LastOrDefault() is ContinueStatement continueStmt2)
						continueStmt2.Remove();
					DeclareLocalFunctions(currentFunction, container, blockStatement);
					return new WhileStatement(exprBuilder.TranslateCondition(condition), blockStatement);
				case ContainerKind.DoWhile:
					continueTarget = container.Blocks.Last();
					if (!container.MatchConditionBlock(continueTarget, out condition, out _))
						throw new NotSupportedException("Invalid condition block in do-while loop.");
					blockStatement = ConvertBlockContainer(new BlockStatement(), container, container.Blocks.SkipLast(1), true);
					if (container.EntryPoint.IncomingEdgeCount == 2)
					{
						// Remove the entry-point label, if there are only two jumps to the entry-point:
						// from outside the loop and from the condition-block.
						blockStatement.Statements.First().Remove();
					}
					if (blockStatement.LastOrDefault() is ContinueStatement continueStmt3)
						continueStmt3.Remove();
					if (continueTarget.IncomingEdgeCount > continueCount)
					{
						// if there are branches to the condition block, that were not converted
						// to continue statements, we have to introduce an extra label.
						blockStatement.Add(new LabelStatement { Label = EnsureUniqueLabel(continueTarget) });
					}
					DeclareLocalFunctions(currentFunction, container, blockStatement);
					if (blockStatement.Statements.Count == 0)
					{
						return new WhileStatement {
							Condition = exprBuilder.TranslateCondition(condition),
							EmbeddedStatement = blockStatement
						};
					}
					return new DoWhileStatement {
						EmbeddedStatement = blockStatement,
						Condition = exprBuilder.TranslateCondition(condition)
					};
				case ContainerKind.For:
					continueTarget = container.Blocks.Last();
					if (!container.MatchConditionBlock(container.EntryPoint, out condition, out loopBody))
						throw new NotSupportedException("Invalid condition block in for loop.");
					blockStatement = ConvertAsBlock(loopBody);
					if (!loopBody.HasFlag(InstructionFlags.EndPointUnreachable))
						blockStatement.Add(new BreakStatement());
					if (!container.MatchIncrementBlock(continueTarget))
						throw new NotSupportedException("Invalid increment block in for loop.");
					blockStatement = ConvertBlockContainer(blockStatement, container, container.Blocks.SkipLast(1).Skip(1).Except(new[] { loopBody }), true);
					var forStmt = new ForStatement() {
						Condition = exprBuilder.TranslateCondition(condition),
						EmbeddedStatement = blockStatement
					};
					if (blockStatement.LastOrDefault() is ContinueStatement continueStmt4)
						continueStmt4.Remove();
					for (int i = 0; i < continueTarget.Instructions.Count - 1; i++)
					{
						forStmt.Iterators.Add(Convert(continueTarget.Instructions[i]));
					}
					if (continueTarget.IncomingEdgeCount > continueCount)
						blockStatement.Add(new LabelStatement { Label = EnsureUniqueLabel(continueTarget) });
					DeclareLocalFunctions(currentFunction, container, blockStatement);
					return forStmt;
				default:
					throw new ArgumentOutOfRangeException();
			}
		}

		BlockStatement ConvertBlockContainer(BlockContainer container, bool isLoop)
		{
			var blockStatement = ConvertBlockContainer(new BlockStatement(), container, container.Blocks, isLoop);
			DeclareLocalFunctions(currentFunction, container, blockStatement);
			if (currentFunction.Body == container)
			{
				if (EmitAsRefReadOnly)
				{
					var methodDecl = new MethodDeclaration();
					if (settings.StaticLocalFunctions)
					{
						methodDecl.Modifiers = Modifiers.Static;
					}

					methodDecl.ReturnType = new ComposedType() { HasReadOnlySpecifier = true, HasRefSpecifier = true, BaseType = new SimpleType("T") };
					methodDecl.Name = "ILSpyHelper_AsRefReadOnly";
					methodDecl.TypeParameters.Add(new TypeParameterDeclaration("T"));
					methodDecl.Parameters.Add(new ParameterDeclaration { ParameterModifier = ReferenceKind.In, Type = new SimpleType("T"), Name = "temp" });

					methodDecl.Body = new BlockStatement();
					var commentStatement = new EmptyStatement();
					commentStatement.AddTrailingTrivia(new Comment(
						"ILSpy generated this function to help ensure overload resolution can pick the overload using 'in'"));
					methodDecl.Body.Add(commentStatement);
					methodDecl.Body.Add(new ReturnStatement(new DirectionExpression(FieldDirection.Ref, new IdentifierExpression("temp"))));

					blockStatement.Statements.Add(
						new LocalFunctionDeclarationStatement(methodDecl)
					);
				}
			}
			return blockStatement;
		}

		void DeclareLocalFunctions(ILFunction currentFunction, BlockContainer container, BlockStatement blockStatement)
		{
			IEnumerable<ILFunction> localFunctions = currentFunction.LocalFunctions.Where(f => f.DeclarationScope == container);
			if (deferredSwitchLocalFunctions.TryGetValue(container, out var deferred))
			{
				deferredSwitchLocalFunctions.Remove(container);
				localFunctions = localFunctions.Concat(deferred);
			}
			foreach (var localFunction in localFunctions.OrderBy(f => f.Name, StringComparer.Ordinal))
			{
				blockStatement.Add(TranslateLocalFunction(localFunction));
			}
		}

		LocalFunctionDeclarationStatement TranslateLocalFunction(ILFunction function)
		{
			var astBuilder = exprBuilder.astBuilder;
			var method = (MethodDeclaration)astBuilder.ConvertEntity(function.ReducedMethod!);

			var variables = function.Variables.Where(v => v.Kind == VariableKind.Parameter).ToDictionary(v => v.Index!.Value);

			foreach (var (i, p) in method.Parameters.WithIndex())
			{
				if (variables.TryGetValue(i, out var v))
				{
					p.Name = v.Name!;
				}
			}

			if (function.Method!.HasBody)
			{
				var nestedBuilder = new StatementBuilder(
					typeSystem,
					exprBuilder.decompilationContext,
					function,
					settings,
					decompileRun,
					cancellationToken
				);

				method.Body = nestedBuilder.ConvertAsBlock(function.Body);

				var warningAnchor = method.Body.Statements.FirstOrDefault();
				foreach (string warning in function.Warnings)
				{
					var warningStatement = new EmptyStatement();
					warningStatement.AddTrailingTrivia(new Comment(warning));
					if (warningAnchor != null)
						method.Body.Statements.InsertBefore(warningAnchor, warningStatement);
					else
						method.Body.Statements.Add(warningStatement);
				}
			}
			else
			{
				method.Modifiers |= Modifiers.Extern;
			}

			CSharpDecompiler.AddAnnotationsToDeclaration(function.ReducedMethod!, method, function);
			CSharpDecompiler.CleanUpMethodDeclaration(method, method.Body, function, function.Method.HasBody);
			CSharpDecompiler.RemoveAttribute(method, KnownAttribute.CompilerGenerated);
			var stmt = new LocalFunctionDeclarationStatement(method);
			stmt.AddAnnotation(new MemberResolveResult(null, function.ReducedMethod));
			stmt.WithILInstruction(function);
			return stmt;
		}

		BlockStatement ConvertBlockContainer(BlockStatement blockStatement, BlockContainer container, IEnumerable<Block> blocks, bool isLoop)
		{
			foreach (var block in blocks)
			{
				if (block.IncomingEdgeCount > 1 || block != container.EntryPoint)
				{
					// If there are any incoming branches to this block, add a label:
					blockStatement.Add(new LabelStatement { Label = EnsureUniqueLabel(block) });
				}
				for (int i = 0; i < block.Instructions.Count; i++)
				{
					var inst = block.Instructions[i];
					if (!isLoop && inst is Leave leave && IsFinalLeave(leave))
					{
						// skip the final 'leave' instruction and just fall out of the BlockStatement
						blockStatement.AddAnnotation(new ImplicitReturnAnnotation(leave));
						continue;
					}
					Statement stmt = TransformToForeachWithoutDispose(block, ref i) ?? Convert(inst);
					if (stmt is BlockStatement b)
					{
						foreach (var nested in b.Statements)
							blockStatement.Add(nested.Detach());
					}
					else
					{
						blockStatement.Add(stmt.Detach());
					}
				}
				if (block.FinalInstruction.OpCode != OpCode.Nop)
				{
					blockStatement.Add(Convert(block.FinalInstruction));
				}
			}
			if (endContainerLabels.TryGetValue(container, out string? label))
			{
				if (isLoop && !(blockStatement.LastOrDefault() is ContinueStatement))
				{
					blockStatement.Add(new ContinueStatement());
				}
				blockStatement.Add(new LabelStatement { Label = label });
				if (isLoop)
				{
					blockStatement.Add(new BreakStatement());
				}
			}
			return blockStatement;
		}

		readonly HashSet<BlockContainer> activeBlockContainers = new HashSet<BlockContainer>();
		readonly Dictionary<BlockContainer, List<ILFunction>> deferredSwitchLocalFunctions = new Dictionary<BlockContainer, List<ILFunction>>();
		readonly Dictionary<Block, string> labels = new Dictionary<Block, string>();
		readonly Dictionary<string, int> duplicateLabels = new Dictionary<string, int>();

		string EnsureUniqueLabel(Block block)
		{
			if (labels.TryGetValue(block, out string? label))
				return label;
			if (!duplicateLabels.TryGetValue(block.Label, out int count))
			{
				labels.Add(block, block.Label);
				duplicateLabels.Add(block.Label, 1);
				return block.Label;
			}
			label = $"{block.Label}_{count + 1}";
			duplicateLabels[block.Label]++;
			labels.Add(block, label);
			return label;
		}

		static bool IsFinalLeave(Leave leave)
		{
			if (!leave.Value.MatchNop())
				return false;
			Block block = (Block)leave.Parent!;
			if (leave.ChildIndex != block.Instructions.Count - 1 || block.FinalInstruction.OpCode != OpCode.Nop)
				return false;
			BlockContainer container = (BlockContainer)block.Parent!;
			return block.ChildIndex == container.Blocks.Count - 1
				&& container == leave.TargetContainer;
		}

		protected internal override TranslatedStatement VisitInitblk(Initblk inst)
		{
			var stmt = new ExpressionStatement(
				exprBuilder.CallUnsafeIntrinsic(
					inst.UnalignedPrefix != 0 ? "InitBlockUnaligned" : "InitBlock",
					new Expression[] {
						exprBuilder.Translate(inst.Address),
						exprBuilder.Translate(inst.Value),
						exprBuilder.Translate(inst.Size)
					},
					exprBuilder.compilation.FindType(KnownTypeCode.Void),
					inst
				)
			);
			stmt.AddLeadingTrivia(new Comment(" IL initblk instruction"));
			return stmt.WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitCpblk(Cpblk inst)
		{
			var stmt = new ExpressionStatement(
				exprBuilder.CallUnsafeIntrinsic(
					inst.UnalignedPrefix != 0 ? "CopyBlockUnaligned" : "CopyBlock",
					new Expression[] {
						exprBuilder.Translate(inst.DestAddress),
						exprBuilder.Translate(inst.SourceAddress),
						exprBuilder.Translate(inst.Size)
					},
					exprBuilder.compilation.FindType(KnownTypeCode.Void),
					inst
				)
			);
			stmt.AddLeadingTrivia(new Comment(" IL cpblk instruction"));
			return stmt.WithILInstruction(inst);
		}

		protected internal override TranslatedStatement VisitCkfinite(Ckfinite inst)
		{
			var isFiniteCall = new InvocationExpression {
				Target = new MemberReferenceExpression {
					Target = new TypeReferenceExpression(new Syntax.PrimitiveType("float")),
					MemberName = "IsFinite"
				},
				Arguments = {
					exprBuilder.Translate(inst.Argument)
				}
			};
			var arithmeticException = typeSystem.FindType(typeof(ArithmeticException));
			var arithmeticExceptionSyntax = new SimpleType("ArithmeticException");
			arithmeticExceptionSyntax.AddAnnotation(new TypeResolveResult(arithmeticException));
			return new IfElseStatement {
				Condition = new UnaryOperatorExpression {
					Operator = UnaryOperatorType.Not,
					Expression = isFiniteCall
				},
				TrueStatement = new ThrowStatement(
					new ObjectCreateExpression {
						Type = arithmeticExceptionSyntax
					}
				),
			}.WithILInstruction(inst);
		}
	}
}
