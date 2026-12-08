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
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Composition;
using System.Linq;

using Avalonia.Media;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;

using ICSharpCode.ILSpyX;
using ICSharpCode.ILSpyX.Search;

using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.AssemblyTree;
using ICSharpCode.ILSpy.Commands;
using ICSharpCode.ILSpy.Languages;
using ICSharpCode.ILSpy.ViewModels;

namespace ICSharpCode.ILSpy.Search
{
	/// <summary>
	/// One entry in the search-mode picker. The <see cref="Mode"/> determines which
	/// <c>ICSharpCode.ILSpyX.Search</c> strategy runs when the user types a query;
	/// <see cref="Name"/> is the label rendered in the ComboBox and <see cref="Image"/>
	/// is the icon shown alongside it (both in the dropdown and in the closed selector).
	/// </summary>
	public sealed class SearchModeEntry
	{
		public required SearchMode Mode { get; init; }
		public required string Name { get; init; }
		// Resolved on first read, i.e. when the picker renders, so that building the mode list
		// in the pane constructor at startup does not touch the icon set yet.
		public required Func<IImage> ImageFactory { get; init; }
		public IImage Image => field ??= ImageFactory();
	}

	[Export]
	[ExportToolPane(ContentId = PaneContentId, Alignment = ToolPaneAlignment.Top, Order = 0, IsVisibleByDefault = false)]
	[Shared]
	public sealed partial class SearchPaneModel : ToolPaneModel, IDisposable
	{
		public const string PaneContentId = "Search";

		public SearchPaneModel()
		{
			Id = PaneContentId;
			Title = "Search";
			SelectedSearchMode = ResolvePersistedMode() ?? SearchModes[0];
			PropertyChanged += OnPropertyChangedDispatch;
			// Refresh search results when the active assembly list mutates, once it settles.
			Util.MessageBus<Util.CurrentAssemblyListChangedEventArgs>.Subscribers += OnAssemblyListChanged;
		}

		// Assemblies arrive in bursts: decompiling what the user clicked loads its references,
		// each of which reports its own change. Restarting per report cancels a walk that is
		// already competing with the decompilation for the thread pool, and only the last of them
		// could finish. Waiting for the list to settle runs one search, over the complete list
		// (issue #3734).
		static readonly TimeSpan AssemblyListSettle = TimeSpan.FromMilliseconds(500);
		// ... but a list that keeps trickling must not defer the results forever.
		static readonly TimeSpan AssemblyListSettleCap = TimeSpan.FromSeconds(2);

		DispatcherTimer? assemblyListSettle;
		DateTime firstUnsettledChange;
		readonly List<LoadedAssembly> assembliesAddedSinceSearch = new();
		bool needsFullRestart;

		void OnAssemblyListChanged(object? sender, Util.CurrentAssemblyListChangedEventArgs e)
		{
			if (string.IsNullOrEmpty(SearchTerm))
				return;

			var inner = e.Inner;
			if (inner.Action == NotifyCollectionChangedAction.Add && inner.NewItems != null)
			{
				// Added assemblies can only add matches, so what is already shown stays valid.
				assembliesAddedSinceSearch.AddRange(inner.NewItems.Cast<LoadedAssembly>());
			}
			else
			{
				// A removal or a reset can invalidate what is on screen; only a full walk is safe.
				needsFullRestart = true;
			}

			if (assemblyListSettle == null)
			{
				firstUnsettledChange = DateTime.UtcNow;
				assemblyListSettle = new DispatcherTimer(AssemblyListSettle,
					DispatcherPriority.Background, (_, _) => SearchTheSettledList());
			}
			else if (DateTime.UtcNow - firstUnsettledChange >= AssemblyListSettleCap)
			{
				SearchTheSettledList();
				return;
			}
			assemblyListSettle.Stop();
			assemblyListSettle.Start();
		}

		void SearchTheSettledList()
		{
			assemblyListSettle?.Stop();
			assemblyListSettle = null;
			var added = assembliesAddedSinceSearch.ToList();
			bool full = needsFullRestart;
			assembliesAddedSinceSearch.Clear();
			needsFullRestart = false;

			if (string.IsNullOrEmpty(SearchTerm))
				return;
			// Extending is only sound on top of a finished walk for the same term: one still in
			// flight has not seen the whole list, and a cancelled one left it partial.
			if (full || currentSearch is not { IsCompleted: true } || added.Count == 0)
				RestartSearch();
			else
				RestartSearch(extendWith: added);
		}

		void OnPropertyChangedDispatch(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
		{
			// Typing is debounced; picking a mode is a single deliberate act, so it restarts at once.
			if (e.PropertyName == nameof(SearchTerm))
				RestartSearchAfterTypingPause();
			if (e.PropertyName == nameof(SelectedSearchMode))
			{
				// This restart already searches for the typed term; a typing pause still running
				// would only start the same search a second time.
				searchTermDebounce?.Stop();
				RestartSearch();
				PersistSelectedMode();
			}
		}

		// Long enough to swallow the gaps within a typed word, short enough that a search still
		// feels like it starts as soon as the user stops.
		static readonly TimeSpan SearchTermDebounce = TimeSpan.FromMilliseconds(200);
		DispatcherTimer? searchTermDebounce;

		/// <summary>
		/// Restarts the search once typing pauses, instead of on every keystroke.
		/// </summary>
		/// <remarks>
		/// Each restart cancels the walk in progress and starts another one on the thread pool, so
		/// typing a twenty-character term used to start and abandon twenty searches, of which only
		/// the last could finish.
		/// </remarks>
		void RestartSearchAfterTypingPause()
		{
			searchTermDebounce ??= new DispatcherTimer(SearchTermDebounce, DispatcherPriority.Input, (_, _) => {
				searchTermDebounce!.Stop();
				RestartSearch();
			});
			// Restarting the timer is what makes the wait "since the last keystroke".
			searchTermDebounce.Stop();
			searchTermDebounce.Start();
		}

		SearchModeEntry? ResolvePersistedMode()
		{
			// Lookup is best-effort: during the very first composition pass SettingsService may
			// not have materialised yet; the default entry from SearchModes[0] is fine in that
			// case and gets overwritten the first time the user picks a mode.
			var saved = AppComposition.TryGetExport<SettingsService>()?.SessionSettings?.SelectedSearchMode;
			if (string.IsNullOrEmpty(saved))
				return null;
			if (!Enum.TryParse(saved, ignoreCase: false, out SearchMode mode))
				return null;
			return SearchModes.FirstOrDefault(m => m.Mode == mode);
		}

		void PersistSelectedMode()
		{
			var sessionSettings = AppComposition.TryGetExport<SettingsService>()?.SessionSettings;
			if (sessionSettings == null)
				return;
			sessionSettings.SelectedSearchMode = SelectedSearchMode?.Mode.ToString();
		}

		/// <summary>
		/// All twelve modes from <see cref="ICSharpCode.ILSpyX.Search.SearchMode"/>, in the
		/// order the WPF pane uses (most inclusive first). Display names mirror the WPF
		/// strings so users moving between builds see the same labels.
		/// </summary>
		public SearchModeEntry[] SearchModes { get; } = new[] {
			new SearchModeEntry { Mode = SearchMode.TypeAndMember, Name = "Types and Members", ImageFactory = () => Images.Library },
			new SearchModeEntry { Mode = SearchMode.Type, Name = "Type", ImageFactory = () => Images.Class },
			new SearchModeEntry { Mode = SearchMode.Member, Name = "Member", ImageFactory = () => Images.Property },
			new SearchModeEntry { Mode = SearchMode.Method, Name = "Method", ImageFactory = () => Images.Method },
			new SearchModeEntry { Mode = SearchMode.Field, Name = "Field", ImageFactory = () => Images.Field },
			new SearchModeEntry { Mode = SearchMode.Property, Name = "Property", ImageFactory = () => Images.Property },
			new SearchModeEntry { Mode = SearchMode.Event, Name = "Event", ImageFactory = () => Images.Event },
			new SearchModeEntry { Mode = SearchMode.Literal, Name = "Constant", ImageFactory = () => Images.Literal },
			new SearchModeEntry { Mode = SearchMode.Token, Name = "Metadata Token", ImageFactory = () => Images.Library },
			new SearchModeEntry { Mode = SearchMode.Resource, Name = "Resource", ImageFactory = () => Images.Resource },
			new SearchModeEntry { Mode = SearchMode.Assembly, Name = "Assembly", ImageFactory = () => Images.Assembly },
			new SearchModeEntry { Mode = SearchMode.Namespace, Name = "Namespace", ImageFactory = () => Images.Namespace },
		};

		/// <summary>
		/// Current query string. Bound two-way to the TextBox in the pane's view. The
		/// setter raises <see cref="ObservableObject.PropertyChanged"/> so the background
		/// streaming orchestrator and the filter cascade through
		/// <c>LanguageSettings.SearchTerm</c> react on every keystroke.
		/// </summary>
		[ObservableProperty]
		public partial string SearchTerm { get; set; } = string.Empty;

		/// <summary>
		/// Active mode in the picker. Defaults to <see cref="SearchMode.TypeAndMember"/>.
		/// </summary>
		[ObservableProperty]
		public partial SearchModeEntry SelectedSearchMode { get; set; }

		/// <summary>
		/// Streaming sink for results from the current search run. The view's ListBox binds
		/// here directly; the background orchestrator inserts rows via
		/// <c>Dispatcher.UIThread.Post</c> as the strategies emit them.
		/// </summary>
		public ObservableCollection<SearchResult> Results { get; } = new();

		/// <summary>
		/// True while the background search is in flight. Bound to the pane's
		/// <c>ProgressBar.IsIndeterminate</c> so the user sees activity for long-running
		/// scans (large assembly lists can take a few seconds). Flips to true at
		/// <see cref="RunningSearch.Start"/> and back to false when
		/// <see cref="RunningSearch.Completed"/> fires.
		/// </summary>
		[ObservableProperty]
		public partial bool IsSearching { get; set; }

		/// <summary>
		/// Raised when the pane should hand keyboard focus to its search input. The view's
		/// code-behind subscribes and calls <c>SearchInput.Focus()</c> on the dispatcher;
		/// the VM stays UI-framework-agnostic. Fires from <see cref="RequestFocus"/>, which
		/// <see cref="Docking.DockWorkspace.ShowSearchCommand"/> calls after bringing the
		/// pane to active.
		/// </summary>
		public event Action? FocusRequested;

		public void RequestFocus() => FocusRequested?.Invoke();

		/// <summary>
		/// User clicked (or double-tapped) a result row. Walks the result's <c>Reference</c>
		/// to the matching assembly-tree node via <see cref="AssemblyTreeModel.FindTreeNode"/>
		/// and moves selection there. Silently no-ops when the reference can't be resolved
		/// (resource and assembly results have non-entity references that the assembly tree
		/// doesn't index — a follow-up commit can extend FindTreeNode to cover them).
		/// </summary>
		public void Activate(SearchResult result) => Activate(result, inNewTabPage: false);

		/// <summary>
		/// Navigates to <paramref name="result"/>. When <paramref name="inNewTabPage"/> is
		/// false the assembly-tree selection moves to the matching node (reusing the active
		/// document tab); when true the node is opened in a fresh document tab via
		/// <see cref="Docking.DockWorkspace.OpenNodeInNewTab"/> -- wired to Ctrl+Enter and a
		/// middle-click on a result row.
		/// </summary>
		public void Activate(SearchResult result, bool inNewTabPage)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (result.Reference is null)
				return;
			var atm = AppComposition.TryGetExport<AssemblyTreeModel>();
			if (atm == null)
				return;
			var node = atm.FindTreeNode(result.Reference);
			if (node == null)
				return;
			if (inNewTabPage)
				AppComposition.TryGetExport<Docking.DockWorkspace>()?.OpenNodeInNewTab(node);
			else
				atm.SelectedItem = node;
		}

		/// <summary>
		/// Selects the picker entry carrying <paramref name="mode"/>, if any. Backs the
		/// Ctrl+T / Ctrl+M / Ctrl+S accelerators in the pane's view; a no-op when no entry
		/// exposes the requested mode.
		/// </summary>
		public void SelectMode(SearchMode mode)
		{
			var entry = SearchModes.FirstOrDefault(m => m.Mode == mode);
			if (entry != null)
				SelectedSearchMode = entry;
		}

		RunningSearch? currentSearch;

		/// <param name="extendWith">
		/// When given, only these assemblies are walked and the results already shown are kept.
		/// </param>
		void RestartSearch(IReadOnlyList<LoadedAssembly>? extendWith = null)
		{
			currentSearch?.Cancel();
			currentSearch = null;
			if (extendWith == null)
				Results.Clear();
			IsSearching = false;

			var term = SearchTerm ?? string.Empty;
			if (string.IsNullOrWhiteSpace(term))
				return;

			var assemblyTreeModel = AppComposition.TryGetExport<AssemblyTreeModel>();
			var assemblyList = assemblyTreeModel?.AssemblyList;
			if (assemblyList == null)
				return;
			var language = AppComposition.TryGetExport<LanguageService>()?.CurrentLanguage;
			if (language == null)
				return;
			var apiVisibility = AppComposition.TryGetExport<SettingsService>()?.SessionSettings?.LanguageSettings?.ShowApiLevel
				?? ApiVisibility.PublicOnly;

			var factory = new AvaloniaSearchResultFactory(language);
			// Capture the comparer at start-of-search (matches WPF SearchPane.xaml.cs:288).
			// Toggling "Sort results by fitness" mid-run won't reshuffle results already on
			// screen — it only takes effect on the next search.
			var sortComparer = (AppComposition.TryGetExport<SettingsService>()?.DisplaySettings.SortResults ?? true)
				? SearchResult.ComparerByFitness
				: SearchResult.ComparerByName;
			var run = new RunningSearch(
				assemblyList,
				term,
				SelectedSearchMode.Mode,
				language,
				apiVisibility,
				factory,
				Results,
				sortComparer,
				extendWith);
			run.Completed += OnRunCompleted;
			currentSearch = run;
			IsSearching = true;
			run.Start();
		}

		// The composition container is the only owner and disposes this model with itself. A search
		// still in flight at that point owns a dispatcher timer and keeps IsSearching (and with it the
		// pane's indeterminate progress animation) on; both would otherwise outlive the container.
		public void Dispose()
		{
			currentSearch?.Cancel();
			currentSearch = null;
			IsSearching = false;
		}

		void OnRunCompleted(RunningSearch sender)
		{
			// Ignore late completions from cancelled runs — those are noise.
			if (!ReferenceEquals(sender, currentSearch))
				return;
			IsSearching = false;
		}

	}
}
