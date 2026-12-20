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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.ILSpyX;
using ICSharpCode.ILSpyX.Analyzers;

using ICSharpCode.ILSpy.Analyzers;
using ICSharpCode.ILSpy.Analyzers.TreeNodes;
using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.TreeNodes;
using ICSharpCode.ILSpy.ViewModels;
using ICSharpCode.ILSpy.Views;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests.Analyzers;

[TestFixture]
public class AnalyzerSearchTreeNodeTests
{
	[AvaloniaTest]
	public async Task Expanding_A_Search_Node_Runs_The_Analyzer_And_Surfaces_Result_Rows()
	{
		// The search-node is the bridge between an IAnalyzer's enumeration and the UI tree:
		// LoadChildren spins up a background fetch, posts results as Analyzed*TreeNode
		// children, and once the task settles the row's Text gains the result count plus
		// the elapsed-time stamp ("Used By (N in M ms)"). This single test exercises all
		// three contracts on a small fixture so it stays fast.

		var (_, vm) = await TestHarness.BootAsync();

		// Pick a small target so the analyzer completes quickly in headless. The "Used By"
		// analyzer applies to every concrete type; we use a relatively unused type from
		// System.Linq to keep the result count tame.
		var typeNode = vm.AssemblyTreeModel.FindNode<TypeTreeNode>(
			"System.Linq", "System.Linq", "System.Linq.Enumerable");
		var target = (ICSharpCode.Decompiler.TypeSystem.ITypeDefinition)typeNode.Member!;

		// "Used By" is the header for both TypeUsedByAnalyzer and MethodUsedByAnalyzer —
		// pick the one whose Show(target) accepts the type.
		var analyzer = AnalyzerTreeNode.Analyzers
			.Where(a => a.Metadata?.Header == "Used By")
			.Select(a => a.CreateExport().Value)
			.First(a => a.Show(target));

		var search = new AnalyzerSearchTreeNode(target, analyzer, "Used By");
		search.IsExpanded = true; // triggers LazyLoading → LoadChildren
		search.EnsureLazyChildren();

		await Waiters.WaitForAsync(
			() => search.Children.Count > 0 && !search.IsLoading,
			timeout: TimeSpan.FromSeconds(30));

		TestCapture.Step("before-search-results");
		search.Children.Should().NotBeEmpty(
			"the Used By analyzer must surface at least one entity that references Enumerable");
		search.Children.Should().AllBeAssignableTo<AnalyzerTreeNode>(
			"every search result must wrap into an analyzer-tree-node so the user can drill further");

		search.Text.ToString().Should().StartWith("Used By",
			"the header text must persist as the prefix of the row label");
		search.Text.ToString().Should().MatchRegex(@"Used By \(\d+ in \d+ ms\)",
			"once the fetch completes, the row appends '(<count> in <ms> ms)'");
	}

	[AvaloniaTest]
	public async Task Collapsing_A_Search_Node_Mid_Fetch_Cancels_And_Re_Arms_It_For_The_Next_Expand()
	{
		// Cancellation contract: collapsing the row while results are still streaming should
		// stop the analyzer task and wipe the partial results so a subsequent re-expand sees
		// a clean fetch. The "Used By" analyzer over a deeply-referenced type takes long
		// enough that we can race a collapse against it.

		var (_, vm) = await TestHarness.BootAsync();

		// Object is referenced by almost every type — the analyzer streams for a while.
		var assemblyNode = vm.AssemblyTreeModel.FindCoreLib();
		var module = assemblyNode.LoadedAssembly.GetMetadataFileOrNull();
		module.Should().NotBeNull();
		var typeSystem = module!.GetTypeSystemOrNull();
		typeSystem.Should().NotBeNull();
		var target = typeSystem!.MainModule.TopLevelTypeDefinitions
			.Single(t => t.FullName == "System.Object");

		var analyzer = AnalyzerTreeNode.Analyzers
			.Where(a => a.Metadata?.Header == "Used By")
			.Select(a => a.CreateExport().Value)
			.First(a => a.Show(target));

		var search = new AnalyzerSearchTreeNode(target, analyzer, "Used By");
		search.IsExpanded = true;
		search.EnsureLazyChildren();

		// Collapse before completion to exercise the cancellation path.
		search.IsExpanded = false;
		TestCapture.Step("before-collapse-cancelled");
		search.IsLoading.Should().BeFalse(
			"cancellation must stop the background task synchronously from the collapse handler");
		search.Children.Should().BeEmpty(
			"cancelling must wipe any partial results so the next expand sees a clean state");
		search.LazyLoading.Should().BeTrue(
			"the node re-arms LazyLoading so the next expand re-triggers LoadChildren");
	}

	// How long a test keeps the UI thread blocked so that a worker which has enumerated its last
	// result can also queue its completion and return. Nothing observable marks that moment.
	static readonly TimeSpan WorkerGrace = TimeSpan.FromMilliseconds(250);

	[AvaloniaTest]
	public async Task A_Fetch_Stays_Loading_Until_Its_Results_Have_Reached_The_Children()
	{
		// The worker posts every result to the UI thread separately, so it can be done while
		// its results are still queued. A caller that waits for IsLoading to turn false must
		// find all of the results then, not the part that happened to be delivered.

		var (_, vm) = await TestHarness.BootAsync();
		var types = CoreLibTypes(vm, 3);

		using var enumerated = new ManualResetEventSlim();

		IEnumerable<ISymbol> Results()
		{
			foreach (var type in types)
				yield return type;
			enumerated.Set();
		}

		var search = new AnalyzerSearchTreeNode(types[0], new StubAnalyzer(Results), "Stub");
		search.IsExpanded = true;

		// From here to the first await this test occupies the UI thread, so nothing the worker
		// posts can run.
		enumerated.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the analyzer must run to its end");
		SpinWait.SpinUntil(() => !search.IsLoading, WorkerGrace).Should().BeFalse(
			"the results are still queued for the UI thread, so the fetch is not over");
		search.Children.OfType<AnalyzerEntityTreeNode>().Should().BeEmpty(
			"the UI thread was blocked, so no result can have been delivered yet");

		await Waiters.WaitForAsync(() => !search.IsLoading);

		search.Children.Should().HaveCount(types.Count, "the placeholder is gone and every result is in");
		search.Children.OfType<AnalyzerEntityTreeNode>().Select(n => n.Member).Should().Equal(types);
	}

	[AvaloniaTest]
	public async Task A_Cancelled_Fetch_That_Finishes_Late_Does_Not_End_The_Fetch_That_Replaced_It()
	{
		// Collapsing cancels a fetch, but a worker that had already run to its end has its
		// completion queued for the UI thread by then. That completion belongs to the cancelled
		// fetch and must leave the fetch started by the next expand alone.

		var (_, vm) = await TestHarness.BootAsync();
		var types = CoreLibTypes(vm, 1);

		using var firstEnumerated = new ManualResetEventSlim();
		using var releaseSecond = new ManualResetEventSlim();

		IEnumerable<ISymbol> Results()
		{
			if (!firstEnumerated.IsSet)
			{
				firstEnumerated.Set();
				yield break;
			}
			releaseSecond.Wait(TimeSpan.FromSeconds(30));
			yield return types[0];
		}

		var search = new AnalyzerSearchTreeNode(types[0], new StubAnalyzer(Results), "Stub");
		search.IsExpanded = true;
		firstEnumerated.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("the first fetch must run to its end");
		Thread.Sleep(WorkerGrace);

		search.IsExpanded = false;
		search.IsExpanded = true;
		Dispatcher.UIThread.RunJobs();

		search.IsLoading.Should().BeTrue("the second fetch has not produced its result yet");
		search.Children.Should().ContainSingle("the running fetch still shows its placeholder");

		releaseSecond.Set();
		await Waiters.WaitForAsync(() => !search.IsLoading);

		search.Children.Should().ContainSingle("the placeholder made way for the one result");
		search.Children.OfType<AnalyzerEntityTreeNode>().Select(n => n.Member).Should().Equal(types);
	}

	static IReadOnlyList<ITypeDefinition> CoreLibTypes(MainWindowViewModel vm, int count)
	{
		var module = vm.AssemblyTreeModel.FindCoreLib().LoadedAssembly.GetMetadataFileOrNull();
		module.Should().NotBeNull();
		var typeSystem = module!.GetTypeSystemOrNull();
		typeSystem.Should().NotBeNull();
		return typeSystem!.MainModule.TopLevelTypeDefinitions.Take(count).ToList();
	}

	/// <summary>
	/// An analyzer that returns whatever the test hands it, which lets the test decide when a
	/// fetch produces its results and when it ends.
	/// </summary>
	sealed class StubAnalyzer(Func<IEnumerable<ISymbol>> analyze) : IAnalyzer
	{
		public bool Show(ISymbol? symbol) => true;

		public IEnumerable<ISymbol> Analyze(ISymbol analyzedSymbol, AnalyzerContext context) => analyze();
	}
}
