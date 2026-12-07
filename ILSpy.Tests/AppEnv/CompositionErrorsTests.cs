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
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;
using Avalonia.Threading;

using AwesomeAssertions;

using ICSharpCode.Decompiler;

using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.Docking;
using ICSharpCode.ILSpy.TextView;
using ICSharpCode.ILSpy.ViewModels;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests.AppEnv;

/// <summary>
/// Composition errors are collected non-fatally and can be rendered to an <see cref="ITextOutput"/>
/// for display to the user (the source label and the exception text both appear).
/// </summary>
[TestFixture]
public class CompositionErrorsTests
{
	// The sink is a process-global static. Leaving entries behind would make every later test that
	// boots MainWindow pop a "Composition Errors" tab, so clear it after each test here.
	[TearDown]
	public void TearDown() => CompositionErrors.Clear();

	[Test]
	public void Report_Collects_The_Error_And_WriteTo_Renders_It()
	{
		var marker = "Plugin 'Marker_" + Guid.NewGuid().ToString("N") + "'";
		CompositionErrors.Report(marker, new InvalidOperationException("boom-message"));

		CompositionErrors.Any.Should().BeTrue();

		var output = new PlainTextOutput();
		CompositionErrors.WriteTo(output);
		var text = output.ToString();

		text.Should().Contain(marker, "the failing part's label is shown");
		text.Should().Contain("boom-message", "the exception detail is shown");
	}

	[Test]
	public void Report_May_Be_Called_From_Any_Thread()
	{
		// Icons are resolved on worker threads too (tree nodes, search results), and a failed
		// load reports from wherever it happens.
		Parallel.For(0, 2000, i => CompositionErrors.Report("Part " + i, new InvalidOperationException()));

		CompositionErrors.Items.Should().HaveCount(2000);
	}

	static DecompilerTabPageModel[] ErrorTabs(Dock.Model.Core.IDock documents)
		=> documents.VisibleDockables!.OfType<ContentTabPage>()
			.Select(tab => tab.Content).OfType<DecompilerTabPageModel>()
			.Where(content => content.Title == "Composition Errors")
			.ToArray();

	[AvaloniaTest]
	public async Task Errors_Reported_After_Startup_Are_Shown_In_One_Tab_That_Does_Not_Take_Over()
	{
		// The window reports the collected errors once, when startup has finished. A part that
		// only fails later (a context-menu icon is loaded when the menu first opens) is recorded
		// after that and would otherwise never be seen. Whatever an earlier test left behind
		// would be reported at startup, so start from nothing.
		CompositionErrors.Clear();
		var (_, vm) = await TestHarness.BootAsync();
		var documents = ((ILSpyDockFactory)vm.DockWorkspace.Factory).Documents!;
		Dispatcher.UIThread.RunJobs();
		ErrorTabs(documents).Should().BeEmpty("nothing failed during startup");
		var active = documents.ActiveDockable;

		// One menu with two broken icons reports twice in a row.
		CompositionErrors.Report("Icon 'first'", new InvalidOperationException("first-message"));
		CompositionErrors.Report("Icon 'second'", new InvalidOperationException("second-message"));
		await Waiters.WaitForAsync(() => ErrorTabs(documents) is [{ Text.Length: > 0 }]);
		Dispatcher.UIThread.RunJobs();

		ErrorTabs(documents).Should().ContainSingle("the two errors share a report")
			.Which.Text.Should().Contain("first-message").And.Contain("second-message");
		documents.ActiveDockable.Should().BeSameAs(active, "the report must not replace what the user is looking at");

		CompositionErrors.Report("Icon 'third'", new InvalidOperationException("third-message"));
		await Waiters.WaitForAsync(() => ErrorTabs(documents) is [var tab] && tab.Text.Contains("third-message"));
		Dispatcher.UIThread.RunJobs();

		ErrorTabs(documents).Should().ContainSingle("a later error goes into the report that is already there")
			.Which.Text.Should().Contain("first-message", "the report lists every error once");
		documents.ActiveDockable.Should().BeSameAs(active);
	}

	[AvaloniaTest]
	public async Task Errors_From_Startup_Are_Shown_Once_The_Window_Is_Up()
	{
		CompositionErrors.Clear();
		CompositionErrors.Report("Plugin 'early'", new InvalidOperationException("early-message"));

		var (_, vm) = await TestHarness.BootAsync();
		var documents = ((ILSpyDockFactory)vm.DockWorkspace.Factory).Documents!;
		await Waiters.WaitForAsync(() => ErrorTabs(documents) is [{ Text.Length: > 0 }]);

		ErrorTabs(documents).Should().ContainSingle().Which.Text.Should().Contain("early-message");
		documents.ActiveDockable.Should().BeOfType<ContentTabPage>()
			.Which.Content.Should().BeSameAs(ErrorTabs(documents)[0], "a failure during startup is put in front of the user");
	}
}
