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

	[AvaloniaTest]
	public async Task An_Error_Reported_After_Startup_Is_Shown_In_A_Tab()
	{
		// The window reports the collected errors once, when startup has finished. A part that
		// only fails later (a context-menu icon is loaded when the menu first opens) is recorded
		// after that and would otherwise never be seen.
		var (_, vm) = await TestHarness.BootAsync();
		var documents = ((ILSpyDockFactory)vm.DockWorkspace.Factory).Documents!;
		Dispatcher.UIThread.RunJobs();

		CompositionErrors.Report("Icon 'late'", new InvalidOperationException("late-message"));

		await Waiters.WaitForAsync(
			() => documents.ActiveDockable is ContentTabPage { Content: DecompilerTabPageModel { Title: "Composition Errors", Text.Length: > 0 } });
		var tab = (DecompilerTabPageModel)((ContentTabPage)documents.ActiveDockable!).Content!;
		tab.Text.Should().Contain("late-message");
	}
}
