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
using System.Linq;
using System.Reflection.Metadata.Ecma335;
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;

using AwesomeAssertions;

using ICSharpCode.ILSpy;
using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.AssemblyTree;
using ICSharpCode.ILSpy.Docking;
using ICSharpCode.ILSpy.Languages;
using ICSharpCode.ILSpy.Tests.TabRebinding;
using ICSharpCode.ILSpy.TextView;
using ICSharpCode.ILSpy.TreeNodes;
using ICSharpCode.ILSpy.ViewModels;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests;

/// <summary>
/// Frozen tabs keep their own <see cref="DecompilerTabPageModel"/> with cached output.
/// Output-affecting global changes — the language/version combos and the
/// Redecompile-class display settings — must re-decompile EVERY decompiler tab, not just
/// the active preview tab, or frozen tabs silently keep showing stale output.
/// </summary>
[TestFixture]
public class FrozenTabRefreshTests
{
	/// <summary>
	/// Boots the app, decompiles one sample method into the preview tab, freezes it, then
	/// routes another sample method into a fresh preview tab. Returns both tab models settled.
	/// </summary>
	static async Task<(DecompilerTabPageModel Frozen, DecompilerTabPageModel Preview, MainWindowViewModel Vm)> BootWithFrozenAndPreviewTabsAsync()
	{
		var (_, vm) = await TestHarness.BootAsync();

		var typeNode = await vm.OpenSampleAsync(typeof(DecompileSample));
		typeNode.IsExpanded = true;
		var selectNode = typeNode.Children.OfType<MethodTreeNode>()
			.First(m => m.MethodDefinition.Name == nameof(DecompileSample.Describe));
		var whereNode = typeNode.Children.OfType<MethodTreeNode>()
			.First(m => m.MethodDefinition.Name == nameof(DecompileSample.Twice));

		vm.AssemblyTreeModel.SelectNode(selectNode);
		vm.DockWorkspace.SettleSelection();
		var frozen = await vm.DockWorkspace.WaitForDecompiledTextAsync();

		vm.DockWorkspace.FreezeCurrentTab();

		vm.AssemblyTreeModel.SelectNode(whereNode);
		vm.DockWorkspace.SettleSelection();
		var preview = await vm.DockWorkspace.WaitForDecompiledTextAsync();

		preview.Should().NotBeSameAs(frozen,
			"setup precondition — selecting after freeze must route to a fresh preview tab");
		return (frozen, preview, vm);
	}

	[AvaloniaTest]
	public async Task Switching_The_Language_Redecompiles_Frozen_Tabs_Too()
	{
		var (frozen, preview, _) = await BootWithFrozenAndPreviewTabsAsync();
		var frozenCSharp = frozen.Text;
		var previewCSharp = preview.Text;

		var languageService = AppComposition.Current.GetExport<LanguageService>();
		languageService.CurrentLanguage = languageService.GetLanguage("IL");

		await Waiters.WaitForAsync(
			() => !frozen.IsDecompiling && !preview.IsDecompiling
				&& frozen.Text != frozenCSharp && preview.Text != previewCSharp,
			description: "both the frozen tab and the preview tab to re-decompile after the language change");

		frozen.Language.Name.Should().Be("IL",
			"the frozen tab must adopt the newly selected language");
		frozen.Text.Should().Contain(".method",
			"the frozen tab must show IL output after the switch");
		preview.Text.Should().Contain(".method",
			"the preview tab must show IL output after the switch");
	}

	[AvaloniaTest]
	public async Task Toggling_A_Redecompile_Display_Setting_Refreshes_Frozen_Tabs_Too()
	{
		var (frozen, preview, _) = await BootWithFrozenAndPreviewTabsAsync();
		var frozenBefore = frozen.Text;
		var previewBefore = preview.Text;

		// IndentationUseTabs is in the Redecompile reaction class (DisplaySettingReactions)
		// and changes every indented line, so the refresh is observable on any output.
		var display = AppComposition.Current.GetExport<SettingsService>().DisplaySettings;
		display.IndentationUseTabs = !display.IndentationUseTabs;

		await Waiters.WaitForAsync(
			() => !frozen.IsDecompiling && !preview.IsDecompiling
				&& frozen.Text != frozenBefore && preview.Text != previewBefore,
			description: "both the frozen tab and the preview tab to re-decompile after the display-setting change");

		frozen.Text.Should().NotBe(frozenBefore,
			"the frozen tab must re-render with the new indentation setting");
	}

	[AvaloniaTest]
	public async Task Switching_The_Language_Version_On_A_Frozen_Tab_Keeps_Every_Tab_On_Its_Own_Node()
	{
		var (frozen, preview, vm) = await BootWithFrozenAndPreviewTabsAsync();
		var docs = vm.DockWorkspace.Documents!;
		var frozenPage = docs.VisibleDockables!.OfType<ContentTabPage>().Single(t => t.Content == frozen);
		vm.DockWorkspace.Factory.SetActiveDockable(frozenPage);
		var tabCount = docs.VisibleDockables!.Count;
		var frozenPath = AssemblyTreeModel.GetPathForNode(frozen.CurrentNode);
		var previewPath = AssemblyTreeModel.GetPathForNode(preview.CurrentNode);
		var staleFrozenNode = frozen.CurrentNode;

		var languageService = AppComposition.Current.GetExport<LanguageService>();
		var originalVersion = languageService.CurrentVersion;
		try
		{
			// C# 1 switches off the language features that map onto TypeSystemOptions, so the
			// tree is rebuilt and every node below an assembly is replaced.
			languageService.CurrentVersion = languageService.CurrentLanguage.LanguageVersions.First();
			await Waiters.WaitForAsync(
				() => !frozen.IsDecompiling && !preview.IsDecompiling,
				description: "both tabs to settle after the language version change");

			using var _ = Assert.EnterMultipleScope();
			Assert.That(docs.ActiveDockable, Is.SameAs(frozenPage),
				"changing the version while a frozen tab is active must not move the user to another tab");
			Assert.That(docs.VisibleDockables!.Count, Is.EqualTo(tabCount),
				"the tree rebuild must not spawn a preview tab for the re-established selection");
			Assert.That(frozen.CurrentNode, Is.Not.SameAs(staleFrozenNode),
				"the frozen tab must be rebound to the rebuilt tree's node, not keep the detached one");
			Assert.That(AssemblyTreeModel.GetPathForNode(frozen.CurrentNode), Is.EqualTo(frozenPath),
				"the frozen tab must still show the member it was frozen on");
			Assert.That(AssemblyTreeModel.GetPathForNode(preview.CurrentNode), Is.EqualTo(previewPath),
				"the preview tab must keep its own member instead of adopting the frozen tab's");
			Assert.That(vm.AssemblyTreeModel.SelectedItem, Is.SameAs(frozen.CurrentNode),
				"the tree selection must follow the active frozen tab's rebound node");
			Assert.That(frozen.Text, Does.Contain(nameof(DecompileSample.Describe)).And.Not.Contain(nameof(DecompileSample.Twice)),
				"the frozen tab must show its own member's code after the re-decompile");
			Assert.That(preview.Text, Does.Contain(nameof(DecompileSample.Twice)),
				"the preview tab must show its own member's code after the re-decompile");
			Assert.That(frozenPage.SourceNode, Is.SameAs(frozen.CurrentNode),
				"the tab's source node must be rebound along with its content");
		}
		finally
		{
			languageService.CurrentVersion = originalVersion;
		}
	}

	/// <summary>
	/// Boots the app with a frozen tab on the node <paramref name="pick"/> returns for
	/// <see cref="TabRebindSample"/>, and the preview tab on the sample type itself.
	/// </summary>
	static async Task<(DecompilerTabPageModel Frozen, ContentTabPage FrozenPage, MainWindowViewModel Vm)> BootWithTabFrozenOnAsync(Func<TypeTreeNode, ILSpyTreeNode> pick)
	{
		var (_, vm) = await TestHarness.BootAsync();
		var typeNode = await vm.OpenSampleAsync(typeof(TabRebindSample));
		typeNode.IsExpanded = true;

		vm.AssemblyTreeModel.SelectNode(pick(typeNode));
		vm.DockWorkspace.SettleSelection();
		var frozen = await vm.DockWorkspace.WaitForDecompiledTextAsync();
		vm.DockWorkspace.FreezeCurrentTab();

		vm.AssemblyTreeModel.SelectNode(typeNode);
		vm.DockWorkspace.SettleSelection();
		var preview = await vm.DockWorkspace.WaitForDecompiledTextAsync();
		preview.Should().NotBeSameAs(frozen,
			"setup precondition - selecting after freeze must route to a fresh preview tab");

		var frozenPage = vm.DockWorkspace.Documents!.VisibleDockables!.OfType<ContentTabPage>().Single(t => t.Content == frozen);
		return (frozen, frozenPage, vm);
	}

	/// <summary>
	/// Switches to C# 1 and runs <paramref name="assert"/> once <paramref name="frozen"/> has
	/// settled. C# 1 switches off the language features that map onto TypeSystemOptions, so the
	/// tree is rebuilt and every node below an assembly is replaced.
	/// </summary>
	static async Task AfterTreeRebuildAsync(DecompilerTabPageModel frozen, Action assert)
	{
		var languageService = AppComposition.Current.GetExport<LanguageService>();
		var originalVersion = languageService.CurrentVersion;
		try
		{
			languageService.CurrentVersion = languageService.CurrentLanguage.LanguageVersions.First();
			await Waiters.WaitForAsync(
				() => !frozen.IsDecompiling,
				description: "the frozen tab to settle after the language version change");
			assert();
		}
		finally
		{
			languageService.CurrentVersion = originalVersion;
		}
	}

	/// <summary>
	/// Switches the tree to nested namespace nodes, which replaces every namespace node without
	/// rebinding the tabs, and asserts that this left <paramref name="node"/> outside the tree.
	/// Dispose to switch back.
	/// </summary>
	static IDisposable DetachByReshapingNamespaces(MainWindowViewModel vm, ILSpyTreeNode node)
	{
		var display = AppComposition.Current.GetExport<SettingsService>().DisplaySettings;
		display.UseNestedNamespaceNodes = true;
		Assert.That(RootOf(node), Is.Not.SameAs(vm.AssemblyTreeModel.Root),
			"setup precondition - reshaping the namespaces must detach the tab's node");
		return new Decompiler.Util.CallbackOnDispose(() => display.UseNestedNamespaceNodes = false);
	}

	static object RootOf(ILSpyTreeNode node) => node.AncestorsAndSelf().Last();

	static void AssertReboundToSameMethod(MainWindowViewModel vm, DecompilerTabPageModel tab, MethodTreeNode stale)
	{
		Assert.That(tab.CurrentNodes, Has.Count.EqualTo(1), "the tab must still show exactly one node");
		Assert.That(tab.CurrentNode, Is.InstanceOf<MethodTreeNode>(),
			"the tab must still show a method, not one of its ancestors");
		var rebound = (MethodTreeNode)tab.CurrentNode!;
		using var _ = Assert.EnterMultipleScope();
		Assert.That(rebound, Is.Not.SameAs(stale),
			"the tab must be rebound to the rebuilt tree's node, not keep the replaced one");
		Assert.That(MetadataTokens.GetToken(rebound.MethodDefinition.MetadataToken), Is.EqualTo(MetadataTokens.GetToken(stale.MethodDefinition.MetadataToken)),
			"the tab must show the method it was frozen on");
		Assert.That(RootOf(rebound), Is.SameAs(vm.AssemblyTreeModel.Root),
			"the tab's node must be part of the tree");
	}

	[AvaloniaTest]
	public async Task A_Frozen_Tab_Stays_On_A_Member_Whose_Label_Depends_On_The_Language_Version()
	{
		var (frozen, _, vm) = await BootWithTabFrozenOnAsync(type => type.Children.OfType<MethodTreeNode>()
			.Single(m => m.MethodDefinition.Name == nameof(TabRebindSample.Pick)));
		var stale = (MethodTreeNode)frozen.CurrentNode!;
		var label = stale.ToString();

		await AfterTreeRebuildAsync(frozen, () => {
			AssertReboundToSameMethod(vm, frozen, stale);
			Assert.That(frozen.CurrentNode!.ToString(), Is.Not.EqualTo(label),
				"test precondition - the member's label must differ between the two language versions");
		});
	}

	[AvaloniaTest]
	public async Task A_Frozen_Tab_Stays_On_Its_Overload_When_Another_One_Has_The_Same_Label()
	{
		var (frozen, _, vm) = await BootWithTabFrozenOnAsync(type => type.Children.OfType<MethodTreeNode>()
			.Last(m => m.MethodDefinition.Name == nameof(TabRebindSample.Start)));
		var stale = (MethodTreeNode)frozen.CurrentNode!;
		Assert.That(stale.Parent!.Children.Where(sibling => sibling.ToString() == stale.ToString()).First(), Is.Not.SameAs(stale),
			"test precondition - an earlier sibling must carry the same label as the tab's node");

		await AfterTreeRebuildAsync(frozen, () => AssertReboundToSameMethod(vm, frozen, stale));
	}

	[AvaloniaTest]
	public async Task A_Frozen_Tab_On_A_Node_Without_A_Member_Is_Rebound_By_Its_Path()
	{
		var (frozen, _, vm) = await BootWithTabFrozenOnAsync(type => (ILSpyTreeNode)type.Parent!);
		var stale = frozen.CurrentNode!;
		var path = AssemblyTreeModel.GetPathForNode(stale);

		await AfterTreeRebuildAsync(frozen, () => {
			using var _ = Assert.EnterMultipleScope();
			Assert.That(frozen.CurrentNode, Is.InstanceOf<NamespaceTreeNode>().And.Not.SameAs(stale),
				"the tab must be rebound to the rebuilt tree's namespace node");
			Assert.That(AssemblyTreeModel.GetPathForNode(frozen.CurrentNode), Is.EqualTo(path),
				"the tab must show the namespace it was frozen on");
		});
	}

	[AvaloniaTest]
	public async Task A_Frozen_Tab_Whose_Member_Was_Already_Outside_The_Tree_Is_Rebound_To_That_Member()
	{
		var (frozen, _, vm) = await BootWithTabFrozenOnAsync(type => type.Children.OfType<MethodTreeNode>()
			.Single(m => m.MethodDefinition.Name == nameof(TabRebindSample.Pick)));
		var stale = (MethodTreeNode)frozen.CurrentNode!;
		using var reshaped = DetachByReshapingNamespaces(vm, stale);

		await AfterTreeRebuildAsync(frozen, () => AssertReboundToSameMethod(vm, frozen, stale));
	}

	[AvaloniaTest]
	public async Task A_Frozen_Tab_Whose_Node_Has_No_Counterpart_In_The_Rebuilt_Tree_Is_Closed()
	{
		var (frozen, frozenPage, vm) = await BootWithTabFrozenOnAsync(type => (ILSpyTreeNode)type.Parent!);
		using var reshaped = DetachByReshapingNamespaces(vm, frozen.CurrentNode!);

		await AfterTreeRebuildAsync(frozen, () =>
			Assert.That(vm.DockWorkspace.Documents!.VisibleDockables, Has.No.Member(frozenPage),
				"a tab that can no longer name a node of the tree must be closed, not left open and empty"));
	}
}
