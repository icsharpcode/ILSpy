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
using System.ComponentModel;
using System.Composition;
using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;

using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.ViewModels;

namespace ICSharpCode.ILSpy.Views
{
	[Export]
	[Shared]
	public partial class MainWindow : Window
	{
		readonly SettingsService? settingsService;

		public MainWindow()
		{
			// Parameterless ctor — design-time / preview only. The runtime path uses the
			// ImportingConstructor below, which sets DataContext BEFORE inflating XAML so
			// that DockControl's Layout binding (and the cascade of Layout.Id, Layout.Title,
			// Layout.CanDrag, Layout.CanDrop, Layout.DockGroup template bindings) sees a
			// non-null source on first evaluation. Without that ordering, every binding
			// throws + logs at startup, which adds up to ~30 errors per launch.
			AppLog.Mark("MainWindow parameterless ctor entered (XAML inflation about to start)");
			InitializeComponent();
			AppLog.Mark("MainWindow parameterless ctor exited (XAML inflation done)");
		}

		[ImportingConstructor]
		public MainWindow(
			MainWindowViewModel viewModel,
			SettingsService settingsService,
			ICSharpCode.ILSpy.Analyzers.AnalyzeCommand analyzeCommand)
		{
			AppLog.Mark("MainWindow ctor entered");
			this.settingsService = settingsService;
			DataContext = viewModel;
			AppLog.Mark("MainWindow XAML inflation about to start (DataContext set)");
			InitializeComponent();
			AppLog.Mark("MainWindow XAML inflation done");
			// Records every mouse/keyboard interaction under ILSPY_LOG=DBUSDEBUG so an unobserved
			// DBus error (which surfaces later on the finalizer thread) can be traced back to the
			// gesture that triggered the DBus call. No-op unless that category is enabled.
			InputDiagnostics.Attach(this);
			ICSharpCode.ILSpy.MainMenu.Attach(this);
			KeyBindings.Add(new KeyBinding {
				Gesture = new KeyGesture(Key.R, KeyModifiers.Control),
				Command = analyzeCommand,
			});
			// Mouse back/forward buttons navigate the history, like Alt+Left / Alt+Right. There is
			// no KeyBinding equivalent for pointer buttons, so listen window-wide. The press is
			// swallowed while tunnelling (the window is the first stop) so the control under the
			// pointer never sees it as a click: Dock would activate the pane, AvaloniaEdit would
			// focus the editor or toggle a folding marker. The release then navigates;
			// handledEventsToo because inner controls handle pointer events for their own gestures
			// without ever using the X buttons.
			AddHandler(PointerPressedEvent, OnBrowserNavigationPointerPressed, RoutingStrategies.Tunnel);
			AddHandler(PointerReleasedEvent, OnBrowserNavigationPointerReleased,
				RoutingStrategies.Bubble, handledEventsToo: true);
			ApplySessionSettings(settingsService.SessionSettings);
			if (OperatingSystem.IsWindows())
				Win32Properties.AddWndProcHookCallback(this, TaskbarIconWndProcHook);
			Opened += async (_, _) => {
				AppLog.Mark("MainWindow.Opened fired");
				using (AppLog.Phase("AssemblyTreeModel.Initialize"))
					viewModel.AssemblyTreeModel.Initialize();
				AppLog.Mark("MainWindow.Opened handler returning");
				if (App.CommandLineArguments is { } args)
					await viewModel.AssemblyTreeModel.HandleCommandLineArgumentsAsync(args);
				// Surface any non-fatal composition failures (failed plugins, uninstantiable menu/
				// toolbar commands) once the menu and toolbar have finished building. Deferred to a
				// later dispatcher turn so those builders' own Loaded handlers have run first.
				Avalonia.Threading.Dispatcher.UIThread.Post(() => SurfaceCompositionErrors(activate: true),
					Avalonia.Threading.DispatcherPriority.Background);
				// A part that only fails after this first report gets a report when it does.
				AppEnv.CompositionErrors.Reported += SurfaceCompositionErrorsLater;
				Closed += (_, _) => AppEnv.CompositionErrors.Reported -= SurfaceCompositionErrorsLater;
			};
			AppLog.Mark("MainWindow ctor exited");
		}

		void OnBrowserNavigationPointerPressed(object? sender, PointerPressedEventArgs e)
		{
			if (e.GetCurrentPoint(this).Properties.PointerUpdateKind
				is PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)
			{
				e.Handled = true;
			}
		}

		void OnBrowserNavigationPointerReleased(object? sender, PointerReleasedEventArgs e)
		{
			if (DataContext is not MainWindowViewModel viewModel)
				return;
			var command = e.InitialPressMouseButton switch {
				MouseButton.XButton1 => viewModel.DockWorkspace.NavigateBackCommand,
				MouseButton.XButton2 => viewModel.DockWorkspace.NavigateForwardCommand,
				_ => null
			};
			if (command?.CanExecute(null) == true)
			{
				command.Execute(null);
				e.Handled = true;
			}
		}

		int compositionReportQueued;

		// Errors come in bursts (one menu with several broken icons) and from any thread. Those
		// recorded before the queued report runs share it.
		void SurfaceCompositionErrorsLater()
		{
			if (System.Threading.Interlocked.Exchange(ref compositionReportQueued, 1) != 0)
				return;
			Avalonia.Threading.Dispatcher.UIThread.Post(() => {
				System.Threading.Volatile.Write(ref compositionReportQueued, 0);
				// Behind the active document: the user is in the middle of something else.
				SurfaceCompositionErrors(activate: false);
			}, Avalonia.Threading.DispatcherPriority.Background);
		}

		static void SurfaceCompositionErrors(bool activate)
		{
			if (!AppEnv.CompositionErrors.Any)
				return;
			try
			{
				// One tab holds the complete list, however often it is reported.
				var output = new TextView.AvaloniaEditTextOutput { Title = "Composition Errors" };
				AppEnv.CompositionErrors.WriteTo(output);
				AppEnv.AppComposition.Current
					.GetExport<ICSharpCode.ILSpy.Docking.DockWorkspace>()
					.ShowTextInSingletonTab("Composition Errors", output, activate);
			}
			catch (System.Exception ex)
			{
				// Surfacing the report must never itself crash startup.
				System.Diagnostics.Debug.WriteLine($"[MainWindow] SurfaceCompositionErrors failed: {ex}");
			}
		}

		const uint WM_SETTINGCHANGE = 0x001A;
		const uint WM_POWERBROADCAST = 0x0218;
		const int PBT_APMRESUMEAUTOMATIC = 0x12;

		bool windowIconRefreshPending;

		// The Windows taskbar re-queries window icons when the system theme flips. A query that
		// arrives while the UI thread is not pumping messages (typically right after resume from
		// hibernate, which is also when a scheduled light/dark switch fires) goes unanswered, and
		// the taskbar button stays blank because nothing prompts the taskbar to ask again.
		// These messages are only dispatched once the thread pumps again, so re-sending the icon
		// shortly afterwards repairs the button. The delay coalesces the burst of
		// ImmersiveColorSet broadcasts a single theme flip produces.
		IntPtr TaskbarIconWndProcHook(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
		{
			bool iconMayBeLost = (msg == WM_POWERBROADCAST && wParam == PBT_APMRESUMEAUTOMATIC)
				|| (msg == WM_SETTINGCHANGE && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet");
			if (iconMayBeLost && !windowIconRefreshPending)
			{
				windowIconRefreshPending = true;
				DispatcherTimer.RunOnce(() => {
					windowIconRefreshPending = false;
					ReapplyWindowIcon();
				}, TimeSpan.FromSeconds(2));
			}
			return IntPtr.Zero;
		}

		// The platform window ignores an assignment of the WindowIcon instance it already holds,
		// so re-sending the icon to the OS requires a new instance.
		internal void ReapplyWindowIcon()
		{
			using var stream = AssetLoader.Open(new Uri("avares://ILSpy/Assets/ILSpy.ico"));
			Icon = new WindowIcon(stream);
		}

		void ApplySessionSettings(SessionSettings session)
		{
			Position = session.WindowPosition;
			Width = session.WindowSize.Width;
			Height = session.WindowSize.Height;
			WindowState = session.WindowState;
		}

		protected override void OnClosing(WindowClosingEventArgs e)
		{
			if (settingsService != null)
			{
				var session = settingsService.SessionSettings;
				session.WindowState = WindowState;
				// Only update bounds when the window is in Normal state. Otherwise Position/Width/
				// Height reflect the maximized rect, which would clobber the last "restore" bounds.
				if (WindowState == WindowState.Normal)
				{
					session.WindowPosition = Position;
					session.WindowSize = new Size(Width, Height);
				}
			}
			// Persist the dock layout to ILSpy.Layout.json so the user's pane positions
			// + splitter ratios survive the next launch. Resolved via composition so the
			// window doesn't need to be wired with a direct DockWorkspace reference.
			try
			{
				ICSharpCode.ILSpy.AppEnv.AppComposition.Current
					.GetExport<ICSharpCode.ILSpy.Docking.DockWorkspace>()
					.SaveLayout();
			}
			catch (System.Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"[MainWindow] SaveLayout on close failed: {ex}");
			}
			base.OnClosing(e);
		}
	}
}
