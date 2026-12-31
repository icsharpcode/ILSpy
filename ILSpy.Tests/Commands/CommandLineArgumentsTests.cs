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
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;

using AwesomeAssertions;

using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.AssemblyTree;
using ICSharpCode.ILSpy.Languages;
using ICSharpCode.ILSpy.Metadata;
using ICSharpCode.ILSpy.Metadata.CorTables;
using ICSharpCode.ILSpy.TextView;
using ICSharpCode.ILSpy.TreeNodes;
using ICSharpCode.ILSpy.ViewModels;
using ICSharpCode.ILSpy.Views;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests;

[TestFixture]
public class CommandLineArgumentsTests
{
	[AvaloniaTest]
	public async Task Language_Arg_Selects_The_Named_Language()
	{
		// `-l|--language <name>` switches the active output language at startup. Verifies the
		// command-line consumer maps the name through LanguageService and updates
		// CurrentLanguage so all subsequent decompilations use it.

		// Arrange — boot, capture the default language so the assertion is meaningful.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 1);
		var languageService = AppComposition.Current.GetExport<LanguageService>();
		languageService.CurrentLanguage.Name.Should().NotBe("IL", "baseline must differ from the value we'll assert");

		var args = CommandLineArguments.Create(new[] { "--language", "IL" });

		// Act — apply the parsed arguments through the same path App.OnOpened uses.
		await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

		// Assert — language is now IL.
		languageService.CurrentLanguage.Name.Should().Be("IL");
	}

	[AvaloniaTest]
	public async Task NavigateTo_An_Id_That_Names_Nothing_Reports_What_Was_Searched()
	{
		// An ID that resolves to nothing used to leave the tree untouched and say nothing, so a
		// jump that silently did not happen looked like a jump to the wrong place. The target
		// and the assemblies that were searched are written to the pane the jump would have
		// filled (issue #2093).

		// Arrange - boot, and decompile something so the main tab really is a decompiler tab.
		// Whether one is active at startup is a race, and the report lands elsewhere when it
		// is not; the sibling test below covers that case.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 3);
		await vm.ShowSampleAsync(typeof(DecompileSample));
		vm.DockWorkspace.ActiveDecompilerTab.Should().NotBeNull("the report's preferred sink must exist");

		var args = CommandLineArguments.Create(new[] { "--navigateto", "M:No.Such.Type.NoSuchMember" });

		// Act - apply the args.
		await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

		// Assert - the pane the jump would have filled names the target that was not found.
		var tab = vm.DockWorkspace.ActiveDecompilerTab;
		tab.Should().NotBeNull("the report goes to the decompiler pane");
		tab!.Text.Should().Contain("M:No.Such.Type.NoSuchMember");
	}

	[AvaloniaTest]
	public async Task NavigateTo_Reports_An_Unresolved_Id_Even_Without_An_Active_Decompiler_Tab()
	{
		// DockWorkspace.ShowText writes to the active decompiler tab and silently does nothing
		// when the active content is something else, which is a real state at startup and
		// whenever a metadata table is in front. A report that can go missing is no better than
		// the silence it replaces.

		// Arrange - boot and put a metadata table in front, so there is no decompiler tab.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 3);
		var typeDefNode = vm.AssemblyTreeModel.FindCoreLib()
			.GetChild<MetadataTreeNode>()
			.GetChild<MetadataTablesTreeNode>()
			.GetChild<TypeDefTableTreeNode>();
		vm.AssemblyTreeModel.SelectNode(typeDefNode);
		await vm.DockWorkspace.WaitForMetadataTabAsync();
		vm.DockWorkspace.ActiveDecompilerTab.Should().BeNull("the metadata table must be in front");

		var args = CommandLineArguments.Create(new[] { "--navigateto", "M:No.Such.Type.NoSuchMember" });

		// Act - apply the args.
		await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

		// Assert - the report opened a tab of its own rather than vanishing. ActiveDecompilerTab
		// only ever names the main tab's content, which the metadata table still occupies, so
		// the new tab is looked for among the open documents.
		await Waiters.WaitForAsync(() => ReportTabs(vm).Any());
		ReportTabs(vm).Single().Text.Should().Contain("M:No.Such.Type.NoSuchMember");

		static IEnumerable<DecompilerTabPageModel> ReportTabs(MainWindowViewModel vm)
			=> vm.DockWorkspace.Documents?.VisibleDockables?
				.OfType<ContentTabPage>()
				.Select(t => t.Content)
				.OfType<DecompilerTabPageModel>()
				.Where(t => t.Title == "Navigation")
			?? [];
	}

	[AvaloniaTest]
	public async Task NavigateTo_None_Arg_Leaves_Selection_Empty()
	{
		// `-n none` is a sentinel that tells the consumer to clear (or leave empty) the
		// initial selection — used by the WPF VS add-in which sends the real navigation
		// target later via IPC. Verifies SelectedItem stays null after applying.

		// Arrange — boot, ensure no node is selected initially.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 1);
		// clear selection
		vm.AssemblyTreeModel.SelectedItems.Clear();

		var args = CommandLineArguments.Create(new[] { "--navigateto", "none" });

		// Act — apply the args.
		await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

		// Assert — SelectedItem is still null.
		((object?)vm.AssemblyTreeModel.SelectedItem).Should().BeNull();
	}

	[AvaloniaTest]
	public async Task NavigateTo_Accepts_A_Member_Id_Without_Its_Signature()
	{
		// A cref may name a member without a parameter list, which is what a user reaches for:
		// spelling out the signature means knowing the overload count beforehand. Where the
		// short form names exactly one member, it selects that member.

		// Arrange - boot, and open an assembly with a member that has no overloads.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 3);

		string path = typeof(CommandLineArgumentsTests).Assembly.Location;
		var args = CommandLineArguments.Create(new[] {
			path, "--navigateto", "M:ICSharpCode.ILSpy.Tests.NavigateToSample.OnlyOne" });

		// Act.
		await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

		// Assert - selection landed on the member itself.
		((object?)vm.AssemblyTreeModel.SelectedItem).Should().NotBeNull();
		vm.AssemblyTreeModel.SelectedItem!.GetType().Should().Be(typeof(MethodTreeNode));
		((MethodTreeNode)vm.AssemblyTreeModel.SelectedItem!).MethodDefinition.Name.Should().Be("OnlyOne");
	}

	[AvaloniaTest]
	public async Task NavigateTo_Short_Form_Of_An_Overloaded_Member_Selects_Every_Overload()
	{
		// The short form of an overloaded member names the whole group, and no single overload
		// is a better answer than its siblings. Selecting all of them shows every one without
		// leaving the member level: falling back to the declaring type would bury the group in
		// a large type's decompilation, and picking one would hide that there was a choice.

		// Arrange - boot, and open an assembly with an overloaded member.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 3);

		string path = typeof(CommandLineArgumentsTests).Assembly.Location;
		var args = CommandLineArguments.Create(new[] {
			path, "--navigateto", "M:ICSharpCode.ILSpy.Tests.NavigateToSample.Overloaded" });

		// Act.
		await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

		// Assert - every overload is selected, and nothing else.
		vm.AssemblyTreeModel.SelectedItems.Should().HaveCount(2);
		vm.AssemblyTreeModel.SelectedItems.Should().AllSatisfy(node =>
			((MethodTreeNode)node).MethodDefinition.Name.Should().Be("Overloaded"));
	}

	[AvaloniaTest]
	public async Task NavigateTo_Falls_Back_To_The_Loaded_Assembly_When_The_Id_Does_Not_Resolve()
	{
		// An ID that names nothing must not leave the tree on an empty selection with no
		// indication of what happened: the assembly the user asked to open is still the best
		// answer, and it is what opening it without --navigateto would have selected.

		// Arrange - boot, then ask to open an assembly the default list does not contain.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 3);
		vm.AssemblyTreeModel.SelectedItems.Clear();

		string path = typeof(CommandLineArgumentsTests).Assembly.Location;
		var args = CommandLineArguments.Create(new[] { path, "--navigateto", "M:No.Such.Type.NoSuchMember" });

		// Act.
		await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

		// Assert - the requested assembly is selected.
		((object?)vm.AssemblyTreeModel.SelectedItem).Should().NotBeNull(
			"an unresolvable target must fall back to the assembly that was opened");
		vm.AssemblyTreeModel.SelectedItem!.GetType().Should().Be(typeof(AssemblyTreeNode));
		vm.AssemblyTreeModel.SelectedItem!.ToString().Should().Be(path);
	}

	[AvaloniaTest]
	public async Task NavigateTo_Skips_A_Missing_Session_Assembly_Instead_Of_Crashing()
	{
		// A restored session can still list an assembly whose file has since been deleted or
		// moved. Navigating on launch eagerly loads every relevant assembly's metadata before
		// resolving the target; a gone file must be skipped, not abort startup with an
		// unhandled exception. Regression test for a DirectoryNotFoundException thrown out of
		// that pre-load loop.

		// Arrange — boot, then inject a session assembly whose file does not exist.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 3);

		var missingPath = Path.Combine(
			Path.GetTempPath(), "ILSpyMissing_" + Guid.NewGuid().ToString("N"), "gone.dll");
		vm.AssemblyTreeModel.AssemblyList!.OpenAssembly(missingPath);

		string path = typeof(DecompileSample).Assembly.Location;
		var args = CommandLineArguments.Create(new[] { path, "--navigateto", "T:" + typeof(DecompileSample).FullName });

		// Act — applying the args must complete without throwing despite the missing entry.
		await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

		// Assert — the missing assembly was skipped and the present target still resolved to
		// its TypeTreeNode (ToString returns the ReflectionName; that's a stable identifier
		// independent of the active language).
		((object?)vm.AssemblyTreeModel.SelectedItem).Should().NotBeNull();
		vm.AssemblyTreeModel.SelectedItem!.GetType().Should().Be(typeof(TypeTreeNode));
		vm.AssemblyTreeModel.SelectedItem!.ToString().Should().Be(typeof(DecompileSample).FullName);
	}

	static string CreateTempDirectory(params string[] fileNames)
	{
		string dir = Path.Combine(Path.GetTempPath(), "ILSpyCommandLine_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		foreach (string name in fileNames)
			File.WriteAllText(Path.Combine(dir, name), "");
		return dir;
	}

	[Test]
	public void A_Pattern_Is_Expanded_Against_The_Base_Directory()
	{
		string dir = CreateTempDirectory("a.dll", "b.dll", "b.pdb");
		try
		{
			var args = CommandLineArguments.Create(new[] { "*" }, dir);

			args.AssembliesToLoad.Should().Equal(Path.Combine(dir, "a.dll"), Path.Combine(dir, "b.dll"));
			args.AssembliesFromPatterns.Should().Equal(args.AssembliesToLoad);
			args.UnmatchedPatterns.Should().BeEmpty();
			args.RejectedPatterns.Should().BeEmpty();
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[Test]
	public void Literal_Files_Do_Not_Count_As_An_Expanded_Pattern()
	{
		string dir = CreateTempDirectory("a.dll");
		try
		{
			var args = CommandLineArguments.Create(new[] { "a.dll", "missing.dll" }, dir);

			args.AssembliesToLoad.Should().Equal(Path.Combine(dir, "a.dll"), Path.Combine(dir, "missing.dll"));
			args.AssembliesFromPatterns.Should().BeEmpty();
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[Test]
	public void An_Option_Value_With_A_Wildcard_Is_Not_Expanded()
	{
		// Only the positional arguments are files. "m:*Foo" would match "m:xFoo.dll" as a pattern.
		string dir = CreateTempDirectory("a.dll", "T.dll");
		try
		{
			var args = CommandLineArguments.Create(new[] { "-s", "m:*Foo", "--navigateto", "T*", "--language", "*" }, dir);

			args.Search.Should().Be("m:*Foo");
			args.NavigateTo.Should().Be("T*");
			args.Language.Should().Be("*");
			args.AssembliesToLoad.Should().BeEmpty();
			args.UnmatchedPatterns.Should().BeEmpty();
			args.RejectedPatterns.Should().BeEmpty();
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[Test]
	public void Unmatched_And_Rejected_Patterns_Are_Exposed()
	{
		string dir = CreateTempDirectory("a.dll");
		try
		{
			var args = CommandLineArguments.Create(new[] { "nomatch*.dll", "*/../b.dll", "a.dll" }, dir);

			args.AssembliesToLoad.Should().Equal(Path.Combine(dir, "a.dll"));
			args.UnmatchedPatterns.Should().Equal(Path.Combine(dir, "nomatch*.dll"));
			args.RejectedPatterns.Select(r => r.Pattern).Should().Equal("*/../b.dll");
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[AvaloniaTest]
	public async Task Unmatched_And_Rejected_Patterns_Are_Reported()
	{
		// A pattern that loads nothing must say so: a launch that silently opens nothing looks
		// like a launch that worked.

		// Arrange - boot.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 1);
		string dir = CreateTempDirectory();
		try
		{
			var args = CommandLineArguments.Create(new[] { "nomatch*.dll", "*/../a.dll" }, dir);

			// Act.
			await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

			// Assert - a tab of its own names both patterns.
			await Waiters.WaitForAsync(() => ReportTabs().Any());
			string text = ReportTabs().Single().Text;
			text.Should().Contain(Path.Combine(dir, "nomatch*.dll"));
			text.Should().Contain("*/../a.dll");
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}

		IEnumerable<DecompilerTabPageModel> ReportTabs()
			=> vm.DockWorkspace.Documents?.VisibleDockables?
				.OfType<ContentTabPage>()
				.Select(t => t.Content)
				.OfType<DecompilerTabPageModel>()
				.Where(t => t.Title == "Command line")
			?? [];
	}

	[AvaloniaTest]
	public async Task Pattern_Report_Stays_In_Front_Of_The_File_The_Launch_Loads()
	{
		// The one file a launch loads gets selected, which brings the main tab forward. A report
		// behind that tab makes the launch look as if every argument had worked.

		// Arrange - boot.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 1);
		string dir = CreateTempDirectory();
		try
		{
			string file = typeof(CommandLineArgumentsTests).Assembly.Location;
			var args = CommandLineArguments.Create(new[] { file, "nomatch*.dll" }, dir);

			// Act.
			await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

			// Assert - the file is selected, and the report is the active document.
			(vm.AssemblyTreeModel.SelectedItem as AssemblyTreeNode)?.LoadedAssembly.FileName.Should().Be(file);
			ActiveDocumentTitle(vm).Should().Be("Command line");
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[AvaloniaTest]
	public async Task Pattern_Report_Stays_In_Front_Of_The_Selection_Restored_At_Startup()
	{
		// Arrange - a session that ended with a node selected, and a launch whose only argument
		// matches nothing.
		string savedAssembly = typeof(object).Assembly.Location;
		AppComposition.Current.GetExport<SettingsService>().SessionSettings.ActiveTreeViewPath = [savedAssembly];
		string dir = CreateTempDirectory();
		var originalArguments = App.CommandLineArguments;
		try
		{
			App.CommandLineArguments = CommandLineArguments.Create(new[] { "nomatch*.dll" }, dir);

			// Act - the main window applies the arguments when it opens.
			var window = AppComposition.Current.GetExport<MainWindow>();
			window.Show();
			var vm = (MainWindowViewModel)window.DataContext!;
			await Waiters.WaitForAsync(() => vm.AssemblyTreeModel.SelectedItem != null);
			await Waiters.WaitForAsync(() => ActiveDocumentTitle(vm) == "Command line");

			// Assert - the saved node is selected, and the report is the active document.
			(vm.AssemblyTreeModel.SelectedItem as AssemblyTreeNode)?.LoadedAssembly.FileName.Should().Be(savedAssembly);
			ActiveDocumentTitle(vm).Should().Be("Command line");
		}
		finally
		{
			App.CommandLineArguments = originalArguments;
			Directory.Delete(dir, recursive: true);
		}
	}

	[AvaloniaTest]
	public async Task Named_Files_Do_Not_Count_Towards_The_Confirmation_Threshold()
	{
		// Arrange - boot, a pattern that matches exactly as many files as load without a
		// question, and one more file that is named.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 1);
		int threshold = AssemblyTreeModel.ConfirmPatternLoadThreshold;
		string dir = CreateTempDirectory(Enumerable.Range(0, threshold).Select(i => $"{i}.dll").ToArray());
		var originalConfirm = vm.AssemblyTreeModel.ConfirmLoadingManyFiles;
		try
		{
			vm.AssemblyTreeModel.ConfirmLoadingManyFiles = _ => throw new AssertionException("must not ask");
			int before = vm.AssemblyTreeModel.AssemblyList!.GetAssemblies().Length;
			var args = CommandLineArguments.Create(new[] { typeof(CommandLineArgumentsTests).Assembly.Location, "*.dll" }, dir);

			// Act.
			await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

			// Assert - everything was loaded.
			vm.AssemblyTreeModel.AssemblyList!.GetAssemblies().Length.Should().Be(before + threshold + 1);
		}
		finally
		{
			vm.AssemblyTreeModel.ConfirmLoadingManyFiles = originalConfirm;
			Directory.Delete(dir, recursive: true);
		}
	}

	[AvaloniaTest]
	public async Task A_Second_Pattern_Report_Replaces_The_First()
	{
		// Arrange - boot.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 1);
		string dir = CreateTempDirectory();
		try
		{
			// Act - two launches are handed to this window, each with a pattern that matches nothing.
			await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(CommandLineArguments.Create(new[] { "first*.dll" }, dir));
			await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(CommandLineArguments.Create(new[] { "second*.dll" }, dir));

			// Assert - one report tab, about the last launch.
			var reports = vm.DockWorkspace.Documents!.VisibleDockables!.OfType<ContentTabPage>()
				.Select(tab => tab.Content).OfType<DecompilerTabPageModel>().Where(content => content.Title == "Command line").ToList();
			reports.Should().ContainSingle();
			await Waiters.WaitForAsync(() => reports[0].Text.Contains("second*.dll"));
			reports[0].Text.Should().NotContain("first*.dll");
			ActiveDocumentTitle(vm).Should().Be("Command line");
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	static string? ActiveDocumentTitle(MainWindowViewModel vm)
		=> ((vm.DockWorkspace.Documents?.ActiveDockable as ContentTabPage)?.Content as DecompilerTabPageModel)?.Title;

	[AvaloniaTest]
	public async Task A_Pattern_That_Expands_To_Many_Files_Is_Loaded_Only_After_Confirmation()
	{
		// Arrange - boot, and a pattern that matches one file more than the threshold.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 1);
		int threshold = AssemblyTreeModel.ConfirmPatternLoadThreshold;
		string dir = CreateTempDirectory(Enumerable.Range(0, threshold + 1).Select(i => $"{i}.dll").ToArray());
		var originalConfirm = vm.AssemblyTreeModel.ConfirmLoadingManyFiles;
		try
		{
			var asked = new List<int>();
			vm.AssemblyTreeModel.ConfirmLoadingManyFiles = count => {
				asked.Add(count);
				return Task.FromResult(false);
			};
			int before = vm.AssemblyTreeModel.AssemblyList!.GetAssemblies().Length;
			string named = typeof(CommandLineArgumentsTests).Assembly.Location;
			var args = CommandLineArguments.Create(new[] { named, "*.dll" }, dir);

			// Act.
			await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

			// Assert - the user was asked about the matches only, and declining loads none of
			// them, but still the file that was named.
			asked.Should().Equal(threshold + 1);
			vm.AssemblyTreeModel.AssemblyList!.GetAssemblies().Length.Should().Be(before + 1);
			vm.AssemblyTreeModel.AssemblyList!.GetAssemblies().Select(a => a.FileName).Should().Contain(named);
		}
		finally
		{
			vm.AssemblyTreeModel.ConfirmLoadingManyFiles = originalConfirm;
			Directory.Delete(dir, recursive: true);
		}
	}

	[AvaloniaTest]
	public async Task A_Pattern_That_Expands_To_Few_Files_Is_Loaded_Without_Asking()
	{
		// Arrange - boot, and a pattern that matches exactly this test assembly.
		var window = AppComposition.Current.GetExport<MainWindow>();
		window.Show();
		var vm = (MainWindowViewModel)window.DataContext!;
		await vm.AssemblyTreeModel.WaitForAssembliesAsync(minimumCount: 1);
		string path = typeof(CommandLineArgumentsTests).Assembly.Location;
		var originalConfirm = vm.AssemblyTreeModel.ConfirmLoadingManyFiles;
		try
		{
			vm.AssemblyTreeModel.ConfirmLoadingManyFiles = _ => throw new AssertionException("must not ask");
			var args = CommandLineArguments.Create(new[] { Path.ChangeExtension(path, ".dl?") });
			args.AssembliesToLoad.Should().Equal(path);

			// Act.
			await vm.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);

			// Assert - the one match was loaded.
			vm.AssemblyTreeModel.AssemblyList!.GetAssemblies().Select(a => a.FileName).Should().Contain(path);
		}
		finally
		{
			vm.AssemblyTreeModel.ConfirmLoadingManyFiles = originalConfirm;
		}
	}
}

/// <summary>
/// Fixture for --navigateto: one member with no overloads, and one with several, so the short
/// form of a member ID can be exercised in both shapes.
/// </summary>
public class NavigateToSample
{
	public void OnlyOne(int a, int b) { }

	public void Overloaded(int a) { }

	public void Overloaded(string a) { }
}
