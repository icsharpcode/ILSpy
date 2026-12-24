// Copyright (c) 2026 Siegfried Pammer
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

using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

using AwesomeAssertions;

using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

using ICSharpCode.ILSpy.Docking;
using ICSharpCode.ILSpy.ViewModels;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests.Themes;

/// <summary>
/// The Dock theme gives a hovered selected document tab the accent foreground, which is meant for
/// the accent fill of the active tab. App.axaml fills the selected tab of a dock that is not active
/// with the neutral seam color instead, so it has to set the matching foreground itself.
/// </summary>
[TestFixture]
public class DocumentTabColorTests
{
	// WCAG AA for normal-size text.
	const double MinimumContrast = 4.5;

	[AvaloniaTest]
	public async Task Selected_Tab_Of_An_Inactive_Dock_Stays_Readable_When_Hovered([Values("Light", "Dark")] string variant)
	{
		var app = Application.Current ?? throw new InvalidOperationException("no Application");
		var previous = app.RequestedThemeVariant;
		try
		{
			app.RequestedThemeVariant = variant == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
			var (window, vm) = await TestHarness.BootAsync(3);
			var factory = (ILSpyDockFactory)vm.DockWorkspace.Factory;

			// A frozen tab: the preview tab has its own colors for this state.
			var typeNode = await vm.OpenSampleAsync(typeof(DecompileSample));
			vm.DockWorkspace.OpenNodeInNewTab(typeNode);
			var frozen = vm.DockWorkspace.Documents!.VisibleDockables!.OfType<ContentTabPage>().Last(t => t.SourceNode == typeNode);
			factory.SetActiveDockable(frozen);
			await Waiters.WaitForAsync(() => window.GetVisualDescendants().OfType<DocumentTabStripItem>().Any(i => ReferenceEquals(i.DataContext, frozen)),
				TimeSpan.FromSeconds(10));
			var item = window.GetVisualDescendants().OfType<DocumentTabStripItem>().Single(i => ReferenceEquals(i.DataContext, frozen));

			// Activating a tool pane leaves the tab selected in a dock that is no longer active.
			var tool = factory.Find(d => d is ITool).First();
			factory.SetActiveDockable(tool);
			factory.SetFocusedDockable(factory.Find(d => d is IRootDock).OfType<IDock>().First(), tool);
			Dispatcher.UIThread.RunJobs();

			var center = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window)
				?? throw new InvalidOperationException("tab is not in the window");
			window.MouseMove(center);
			Dispatcher.UIThread.RunJobs();

			item.Classes.Should().Contain(":selected").And.Contain(":pointerover").And.NotContain(":active",
				"the hovered selected tab of an inactive dock is what is under test");
			ThemeManagerTests.Contrast(Solid(item.Foreground).Color, Solid(item.Background).Color)
				.Should().BeGreaterThanOrEqualTo(MinimumContrast, $"foreground {item.Foreground} on background {item.Background}");
		}
		finally
		{
			app.RequestedThemeVariant = previous;
		}
	}

	static ISolidColorBrush Solid(IBrush? brush)
		=> brush as ISolidColorBrush ?? throw new InvalidOperationException("not a solid color brush");
}
