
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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

using AvaloniaEdit.Highlighting;

using ICSharpCode.Decompiler.Util;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using ICSharpCode.ILSpyX;
using ICSharpCode.ILSpyX.FileLoaders;
using ICSharpCode.ILSpyX.PdbProvider;
using ICSharpCode.ILSpyX.TreeView;

using ICSharpCode.ILSpy;
using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.Controls.TreeView;
using ICSharpCode.ILSpy.Languages;

using TypeDefinitionHandle = System.Reflection.Metadata.TypeDefinitionHandle;

namespace ICSharpCode.ILSpy.TreeNodes
{
	/// <summary>
	/// Tree node representing an assembly.
	/// This class is responsible for loading both namespace and type nodes.
	/// </summary>
	public sealed class AssemblyTreeNode : ILSpyTreeNode, IRichTextNode
	{
		readonly LoadedAssembly assembly;
		string? loadError;
		MetadataFile? cachedModule;

		// Full (unescaped) namespace name -> node, and type handle -> node. Both are filled by the
		// single pass in LoadChildren and are what make the Find* lookups O(1) and correct at any
		// nesting depth: in nested-namespace mode the node for "System.Collections.Generic" is a
		// descendant, not a child, so walking Children by name cannot find it.
		readonly Dictionary<string, NamespaceTreeNode> namespaces = new(StringComparer.Ordinal);
		readonly Dictionary<TypeDefinitionHandle, TypeTreeNode> typeDict = new();

		public LoadedAssembly LoadedAssembly => assembly;

		/// <summary>
		/// When this node represents a .dll/.exe entry inside a <see cref="LoadedPackage"/>
		/// (zip or .NET bundle), this is the package entry it was created from. Null for
		/// stand-alone assemblies.
		/// </summary>
		public PackageEntry? PackageEntry { get; }

		/// <summary>
		/// If this assembly is itself a bundle/package (nuget .zip or .NET single-file
		/// bundle), returns the package kind. Returns <see langword="null"/> for plain
		/// stand-alone assemblies and for any assembly that hasn't finished loading yet
		/// or failed to load.
		/// </summary>
		public LoadedPackage.PackageKind? PackageKind {
			get {
				if (LoadedAssembly.HasLoadError || !LoadedAssembly.IsLoaded)
					return null;
				var loadResult = LoadedAssembly.GetLoadResultAsync().GetAwaiter().GetResult();
				return loadResult.Package?.Kind;
			}
		}

		public AssemblyTreeNode(LoadedAssembly assembly) : this(assembly, null)
		{
		}

		/// <summary>
		/// Walks up from <paramref name="node"/> (inclusive) to the nearest enclosing assembly node,
		/// or null when the node sits outside any assembly.
		/// </summary>
		public static AssemblyTreeNode? FindEnclosing(SharpTreeNode? node)
		{
			while (node != null)
			{
				if (node is AssemblyTreeNode a)
					return a;
				node = node.Parent;
			}
			return null;
		}

		// Drag-drop (handled generically by SharpTreeView, which delegates to these). The drag
		// payload is the assemblies' file paths so a reorder and an external file drop unify through
		// AssemblyListTreeNode.Drop -> OpenAssembly (which dedupes) + Move.
		internal const string DataFormat = "ILSpyAssemblies";

		public override bool CanDrag(SharpTreeNode[] nodes)
			=> nodes.All(n => n is AssemblyTreeNode { PackageEntry: null });

		public override ICSharpCode.ILSpyX.TreeView.PlatformAbstractions.IPlatformDataObject Copy(SharpTreeNode[] nodes)
		{
			var data = new ICSharpCode.ILSpy.Controls.TreeView.AvaloniaDataObject();
			data.SetData(DataFormat, nodes.OfType<AssemblyTreeNode>().Select(n => n.LoadedAssembly.FileName).ToArray());
			return data;
		}

		internal AssemblyTreeNode(LoadedAssembly assembly, PackageEntry? packageEntry)
		{
			ArgumentNullException.ThrowIfNull(assembly);
			this.assembly = assembly;
			this.PackageEntry = packageEntry;
			LazyLoading = true;
			// Observe the load OUTCOME without triggering it — the cooldown sweep and
			// explicit user actions (path-restore, expand) are what start the load.
			// If we called GetLoadResultAsync here we'd flatten the lazy strategy and
			// every assembly in the list would load the moment its tree node is built.
			assembly.Loaded += OnAssemblyLoaded;
			if (assembly.IsLoaded)
				OnAssemblyLoaded(); // already finished before we subscribed — catch up
		}

		void OnAssemblyLoaded()
		{
			// The Loaded event fires from a thread-pool ContinueWith. Marshal to the UI
			// thread before mutating tree-node state and raising change notifications;
			// SharpTreeNode's RaisePropertyChanged is not thread-safe.
			global::Avalonia.Threading.Dispatcher.UIThread.Post(InitFromLoadResult,
				global::Avalonia.Threading.DispatcherPriority.Background);
		}

		void InitFromLoadResult()
		{
			try
			{
				// GetLoadResultAsync is a no-op now — the load is already complete.
				var loadResult = assembly.GetLoadResultAsync().GetAwaiter().GetResult();
				cachedModule = loadResult.MetadataFile;
				if (cachedModule == null && loadResult.Package == null)
				{
					loadError = File.Exists(assembly.FileName)
						? $"Failed to load '{assembly.FileName}'."
						: $"File not found:\n{assembly.FileName}";
				}
			}
			catch (Exception ex)
			{
				loadError = $"Failed to load '{assembly.FileName}':\n{ex.GetBaseException().Message}";
			}
			RaisePropertyChanged(nameof(Text));
			RaisePropertyChanged(nameof(Icon));
			RaisePropertyChanged(nameof(ToolTip));
			RaisePropertyChanged(nameof(ShowExpander));
		}

		// Assemblies nested in NuGet packages can't be unloaded individually — the parent
		// package entry owns them.
		public override bool CanDelete() => PackageEntry == null;

		public override void Delete() => DeleteCore();

		public override void DeleteCore() => assembly.AssemblyList.Unload(assembly);

		// Removing the assemblies one at a time makes every listener of the list (navigation
		// history, running search, command re-query, open tabs) do its full reaction once per
		// assembly; UnloadRange raises a single change for the whole set instead.
		public override void Delete(SharpTreeNode[] nodes)
		{
			ArgumentNullException.ThrowIfNull(nodes);
			assembly.AssemblyList.UnloadRange(nodes.OfType<AssemblyTreeNode>().Select(n => n.assembly));
			// A set that also holds other deletable node types still has to lose those.
			foreach (var node in nodes)
			{
				if (node is not AssemblyTreeNode)
					node.Delete();
			}
		}

		public override bool Save()
		{
			// Intercept the File → Save Code flow for valid managed assemblies whose active
			// language supports project export (e.g. C#). Offers both the .csproj and the
			// single-file filter; the picked extension drives the export mode. Languages
			// without a ProjectFileExtension (the IL disassembler) fall through to the base
			// single-file path.
			if (!assembly.IsLoadedAsValidAssembly)
				return false;
			var languageService = TryGetLanguageService();
			if (languageService == null)
				return false;
			var language = languageService.CurrentLanguage;
			if (string.IsNullOrEmpty(language.ProjectFileExtension))
				return false;
			SaveAsProjectOrSingleFileAsync(language).HandleExceptions();
			return true;
		}

		async Task SaveAsProjectOrSingleFileAsync(Language language)
		{
			var filter = $"{language.Name} project (*{language.ProjectFileExtension})|*{language.ProjectFileExtension}"
				+ $"|{language.Name} (*{language.FileExtension})|*{language.FileExtension}"
				+ "|All files (*.*)|*.*";
			var defaultName = PathUtilities.CleanUpFileName(assembly.ShortName, language.ProjectFileExtension);
			var path = await Commands.FilePickers.SaveAsync(filter, defaultName, "Save Code").ConfigureAwait(true);
			if (string.IsNullOrEmpty(path))
				return;

			var ext = Path.GetExtension(path);
			var isProject = string.Equals(ext, language.ProjectFileExtension, StringComparison.OrdinalIgnoreCase);

			var dockWorkspace = AppEnv.AppComposition.TryGetExport<Docking.DockWorkspace>();

			// A whole-assembly .csproj export is the expensive case, so route it through the same
			// determinate-progress export path as the Export Project command (a dedicated frozen tab, so
			// browsing the tree while it runs can't cancel it).
			if (isProject && dockWorkspace != null
				&& Path.GetDirectoryName(path) is { Length: > 0 } projectDirectory)
			{
				var settings = AppEnv.AppComposition.TryGetExport<SettingsService>()?.CreateEffectiveDecompilerSettings()
					?? new ICSharpCode.Decompiler.DecompilerSettings();
				await Commands.ProjectExport.ExportSingleAssemblyAsync(
					assembly, projectDirectory, settings, language, dockWorkspace).ConfigureAwait(true);
				return;
			}

			// Single-file save: the same cancellable progress overlay normal decompilation uses.
			if (dockWorkspace != null)
			{
				await Commands.SaveCodeHelper.SaveNodeToFileWithProgressAsync(this, language, path, dockWorkspace).ConfigureAwait(true);
				return;
			}

			// No DockWorkspace (non-interactive host): fall back to a plain, non-cancellable write.
			var fallbackSettings = AppEnv.AppComposition.TryGetExport<SettingsService>()?.CreateEffectiveDecompilerSettings()
				?? new ICSharpCode.Decompiler.DecompilerSettings();
			await Task.Run(() => {
				var options = new DecompilationOptions(fallbackSettings) {
					FullDecompilation = true,
					EscapeInvalidIdentifiers = true,
				};
				if (isProject)
					options.SaveAsProjectDirectory = Path.GetDirectoryName(path);
				using var writer = new StreamWriter(path);
				var output = new PlainTextOutput(writer);
				try
				{
					language.DecompileAssembly(assembly, output, options);
				}
				catch (Exception ex)
				{
					output.WriteLine();
					output.WriteLine("/* Save failed:");
					output.WriteLine(ex.ToString());
					output.WriteLine("*/");
				}
			}).ConfigureAwait(false);
		}

		static LanguageService? TryGetLanguageService()
		{
			try
			{ return AppEnv.AppComposition.Current.GetExport<LanguageService>(); }
			catch { return null; }
		}

		public override object Text => assembly.Text;

		/// <summary>
		/// The label already embeds the effective target framework in parentheses (see
		/// <see cref="LoadedAssembly.Text"/>, e.g. "Foo (1.0.0.0, .NETFramework, v4.8)"). When that
		/// framework comes from a user override, this bolds just that TFM fragment so overridden
		/// assemblies stand out without bolding the whole row. Returns null (plain <see cref="Text"/>)
		/// when there is no override.
		/// </summary>
		public RichText? CreateRichText()
		{
			if (assembly.TargetFrameworkIdOverride is not { } tfmOverride)
				return null;
			string label = assembly.Text;
			// LoadedAssembly.Text renders the TFM as the effective id with "Version=" replaced by a
			// space; reproduce that and locate it so only the framework fragment is emphasized.
			string fragment = tfmOverride.Replace("Version=", " ");
			int start = label.LastIndexOf(fragment, StringComparison.Ordinal);
			if (start < 0)
				return null;
			var model = new RichTextModel();
			model.SetFontWeight(start, fragment.Length, FontWeight.Bold);
			return new RichText(label, model);
		}

		// ToString is the stable identity used by SessionSettings.ActiveTreeViewPath — must not
		// depend on the active language. The full file path uniquely identifies the assembly.
		public override string ToString() => assembly.FileName;

		public override object Icon {
			get {
				if (assembly.HasLoadError || loadError != null)
					return Images.AssemblyWarning;
				if (!assembly.IsLoaded)
					return Images.AssemblyLoading;

				var loadResult = assembly.GetLoadResultAsync().GetAwaiter().GetResult();
				if (loadResult.Package != null)
				{
					return loadResult.Package.Kind switch {
						LoadedPackage.PackageKind.Zip => Images.NuGet,
						_ => Images.Library,
					};
				}
				if (loadResult.MetadataFile != null)
				{
					return loadResult.MetadataFile.Kind switch {
						MetadataFile.MetadataFileKind.PortableExecutable => Images.Assembly,
						MetadataFile.MetadataFileKind.ProgramDebugDatabase => Images.ProgramDebugDatabase,
						MetadataFile.MetadataFileKind.WebCIL => Images.WebAssemblyFile,
						_ => Images.MetadataFile,
					};
				}
				return Images.Assembly;
			}
		}

		public override object? ToolTip {
			get {
				if (assembly.HasLoadError || loadError != null)
					return loadError ?? "Assembly could not be loaded.";
				if (!assembly.IsLoaded || cachedModule == null)
					return assembly.FileName;

				var tb = new TextBlock { TextWrapping = TextWrapping.Wrap };

				var metadata = cachedModule.Metadata;
				if (metadata?.IsAssembly == true && metadata.TryGetFullAssemblyName(out var assemblyName))
				{
					tb.Inlines!.Add(BoldRun("Name: "));
					tb.Inlines.Add(new Run(assemblyName));
					tb.Inlines.Add(new LineBreak());
				}

				tb.Inlines!.Add(BoldRun("Location: "));
				tb.Inlines.Add(new Run(assembly.FileName));

				if (cachedModule is PEFile peFile)
				{
					tb.Inlines.Add(new LineBreak());
					tb.Inlines.Add(BoldRun("Architecture: "));
					tb.Inlines.Add(new Run(GetPlatformDisplayName(peFile)));
				}

				string? runtime = GetRuntimeDisplayName(cachedModule);
				if (runtime != null)
				{
					tb.Inlines.Add(new LineBreak());
					tb.Inlines.Add(BoldRun("Runtime: "));
					tb.Inlines.Add(new Run(runtime));
				}

				return tb;
			}
		}

		public override bool ShowExpander => !assembly.HasLoadError && loadError == null && base.ShowExpander;

		public override bool IsAutoLoaded => assembly.IsAutoLoaded;

		/// <summary>
		/// Finds the <see cref="NamespaceTreeNode"/> for the given full (unescaped) namespace
		/// string, at any nesting depth, or <c>null</c> if the namespace has no top-level types in
		/// this assembly. The empty string resolves to the global-namespace node.
		/// </summary>
		public NamespaceTreeNode? FindNamespaceNode(string namespaceName)
		{
			ArgumentNullException.ThrowIfNull(namespaceName);
			EnsureLazyChildren();
			return namespaces.GetValueOrDefault(namespaceName);
		}

		/// <summary>
		/// Finds the <see cref="TypeTreeNode"/> for the given top-level type definition.
		/// </summary>
		public TypeTreeNode? FindTypeNode(ITypeDefinition type)
		{
			ArgumentNullException.ThrowIfNull(type);
			EnsureLazyChildren();
			return typeDict.GetValueOrDefault((TypeDefinitionHandle)type.MetadataToken);
		}

		protected override void LoadChildren()
		{
			LoadResult loadResult;
			try
			{
				loadResult = assembly.GetLoadResultAsync().GetAwaiter().GetResult();
			}
			catch
			{
				return;
			}

			// Zip / .NET-bundle packages: surface their folder structure instead of trying to
			// decompile the package itself.
			if (loadResult.Package != null)
			{
				foreach (var child in PackageFolderTreeNode.LoadChildrenForFolder(loadResult.Package.RootFolder))
					Children.Add(child);
				return;
			}

			var module = loadResult.MetadataFile ?? cachedModule;
			if (module == null)
				return;

			if (module.Kind != MetadataFile.MetadataFileKind.PortableExecutable
				&& module.Kind != MetadataFile.MetadataFileKind.WebCIL)
			{
				// Standalone metadata-only files (a portable .pdb, or a raw metadata stream)
				// are entirely metadata, so surface the tables and heaps directly under the
				// file node rather than nesting them inside a "Metadata" folder.
				Children.Add(new ICSharpCode.ILSpy.Metadata.MetadataTablesTreeNode(module));
				Children.Add(new ICSharpCode.ILSpy.Metadata.StringHeapTreeNode(module));
				Children.Add(new ICSharpCode.ILSpy.Metadata.UserStringHeapTreeNode(module));
				Children.Add(new ICSharpCode.ILSpy.Metadata.GuidHeapTreeNode(module));
				Children.Add(new ICSharpCode.ILSpy.Metadata.BlobHeapTreeNode(module));
				return;
			}

			Children.Add(new ICSharpCode.ILSpy.Metadata.MetadataTreeNode(module, ICSharpCode.ILSpy.Properties.Resources.Metadata));

			// Surface portable PDB metadata (embedded or side-by-side) as a top-level sibling
			// of the host Metadata folder so PDB browsing is one click away instead of buried
			// under Metadata → Debug Directory. Reuses the cached PdbProvider that the rest of
			// the app already opened for decompilation — no second parse of the PDB blob.
			var debugInfo = assembly.GetDebugInfoOrNull();
			if (debugInfo is PortableDebugInfoProvider ppdb
				&& ppdb.GetMetadataReader() is not null)
			{
				var label = $"Debug Metadata ({(ppdb.IsEmbedded ? "Embedded" : "From portable PDB")})";
				Children.Add(new ICSharpCode.ILSpy.Metadata.MetadataTreeNode(ppdb.ToMetadataFile(), label));
			}

			Children.Add(new ReferenceFolderTreeNode(module, this));

			if (module.Resources.Any())
				Children.Add(new ResourceListTreeNode(module));

			namespaces.Clear();
			typeDict.Clear();
			bool useNestedStructure = TryGetUseNestedNamespaceNodes();

			// The band is built from the type system rather than raw metadata: every TypeTreeNode is
			// handed the resolved ITypeDefinition it renders from, so painting a cell never has to
			// re-enter the settings-keyed type-system cache. Resolving the module's types is what the
			// tree ends up doing anyway the moment a namespace is expanded.
			if (module.GetTypeSystemWithCurrentOptionsOrNull()?.MainModule is not MetadataModule mainModule)
				return;

			// One pass over the module's top-level types builds the entire namespace band, ordered by
			// full reflection name. Sorting by the full name is what interleaves a namespace's types
			// and its sub-namespaces into one alphabetical run: a sub-namespace node is attached the
			// moment its first descendant type is reached, which lands it at its own alphabetical
			// position among the sibling types.
			//
			// Every namespace string is represented — INCLUDING the empty string for types declared at
			// module scope, which becomes a node whose Text renders as "-"; without it the global
			// namespace's types (every PE's <Module> pseudo-type plus any user-declared ones) would
			// have no parent node and the long-standing tree shape would break.
			foreach (var type in mainModule.TopLevelTypeDefinitions
				.OrderBy(t => t.ReflectionName, NaturalStringComparer.Instance))
			{
				var namespaceNode = GetOrCreateNamespaceTreeNode(type.Namespace);
				var typeNode = new TypeTreeNode(type, module);
				typeDict[(TypeDefinitionHandle)type.MetadataToken] = typeNode;
				namespaceNode.Children.Add(typeNode);
			}

			// Attach the roots last, once they are fully populated. The filter cascade computes a
			// node's IsHidden as "all children are hidden", which is vacuously true for an empty
			// child collection — so a node attached while still empty latches hidden, stranding
			// every namespace below it.
			var roots = namespaces.Values
				.Where(ns => ns.Children.Count > 0 && ns.Parent == null)
				.OrderBy(ns => ns.Name, NaturalStringComparer.Instance)
				.ToList();
			foreach (var ns in roots)
				Children.Add(ns);

			NamespaceTreeNode GetOrCreateNamespaceTreeNode(string namespaceName)
			{
				if (namespaces.TryGetValue(namespaceName, out var existing))
					return existing;
				NamespaceTreeNode node;
				int lastDot = useNestedStructure ? namespaceName.LastIndexOf('.') : -1;
				if (lastDot < 0)
				{
					// Flat mode, or a single-segment namespace: the display label is the full name.
					node = new NamespaceTreeNode(namespaceName, module);
				}
				else
				{
					// Nested mode: hang the node off the namespace one segment shorter, creating
					// that ancestor first if the module declares no types directly in it.
					var parent = GetOrCreateNamespaceTreeNode(namespaceName.Substring(0, lastDot));
					node = new NamespaceTreeNode(namespaceName.Substring(lastDot + 1), namespaceName, module);
					parent.Children.Add(node);
				}
				namespaces.Add(namespaceName, node);
				return node;
			}
		}

		static bool TryGetUseNestedNamespaceNodes()
		{
			try
			{
				return AppComposition.Current.GetExport<SettingsService>().DisplaySettings.UseNestedNamespaceNodes;
			}
			catch
			{
				return false;
			}
		}

		public override FilterResult Filter(LanguageSettings settings)
		{
			if (settings.SearchTermMatches(LoadedAssembly.ShortName))
				return FilterResult.Match;
			else
				return FilterResult.Recurse;
		}

		public override void Decompile(Language language, ITextOutput output, DecompilationOptions options)
		{
			void HandleException(Exception ex, string message)
			{
				language.WriteCommentLine(output, message);
				output.WriteLine();
				output.WriteExceptionDetails(ex);
			}

			try
			{
				var loadResult = assembly.GetLoadResultAsync().GetAwaiter().GetResult();
				if (loadResult.MetadataFile != null)
				{
					switch (loadResult.MetadataFile.Kind)
					{
						case MetadataFile.MetadataFileKind.ProgramDebugDatabase:
						case MetadataFile.MetadataFileKind.Metadata:
							output.WriteLine("// " + assembly.FileName);
							break;
						default:
							language.DecompileAssembly(assembly, output, options);
							break;
					}
				}
				else if (loadResult.Package != null)
				{
					output.WriteLine("// " + assembly.FileName);
					DecompilePackage(loadResult.Package, output, options.CancellationToken);
				}
				else if (loadResult.FileLoadException != null)
				{
					HandleException(loadResult.FileLoadException, loadResult.FileLoadException.Message);
				}
			}
			catch (BadImageFormatException badImage)
			{
				HandleException(badImage, "This file does not contain a managed assembly.");
			}
			catch (FileNotFoundException fileNotFound) when (options.SaveAsProjectDirectory == null)
			{
				HandleException(fileNotFound, "The file was not found.");
			}
			catch (DirectoryNotFoundException dirNotFound) when (options.SaveAsProjectDirectory == null)
			{
				HandleException(dirNotFound, "The directory was not found.");
			}
			catch (MetadataFileNotSupportedException notSupported)
			{
				HandleException(notSupported, notSupported.Message);
			}
		}

		static void DecompilePackage(LoadedPackage package, ITextOutput output, CancellationToken cancellationToken)
		{
			switch (package.Kind)
			{
				case LoadedPackage.PackageKind.Zip:
					output.WriteLine("// File format: .zip file");
					break;
				case LoadedPackage.PackageKind.Bundle:
					var header = package.BundleHeader;
					output.WriteLine($"// File format: .NET bundle {header.MajorVersion}.{header.MinorVersion}");
					break;
			}
			output.WriteLine();
			output.WriteLine("Entries:");
			foreach (var entry in package.Entries)
			{
				cancellationToken.ThrowIfCancellationRequested();
				output.WriteLine($" {entry.Name} ({entry.TryGetLength()} bytes)");
			}
		}

		static Run BoldRun(string text) => new(text) { FontWeight = FontWeight.Bold };

		static string GetPlatformDisplayName(PEFile file)
		{
			return file.Reader.PEHeaders.CoffHeader.Machine switch {
				System.Reflection.PortableExecutable.Machine.I386 => "x86",
				System.Reflection.PortableExecutable.Machine.Amd64 => "x64",
				System.Reflection.PortableExecutable.Machine.IA64 => "Itanium",
				System.Reflection.PortableExecutable.Machine.Arm => "ARM",
				System.Reflection.PortableExecutable.Machine.Arm64 => "ARM64",
				_ => file.Reader.PEHeaders.CoffHeader.Machine.ToString(),
			};
		}

		static string? GetRuntimeDisplayName(MetadataFile module)
		{
			return module.Metadata.MetadataKind switch {
				System.Reflection.Metadata.MetadataKind.Ecma335 => module.Metadata.MetadataVersion,
				System.Reflection.Metadata.MetadataKind.WindowsMetadata => "WinRT",
				System.Reflection.Metadata.MetadataKind.ManagedWindowsMetadata => "Managed WinRT",
				_ => null,
			};
		}

		// Right-click → "Remove" — unloads every selected assembly from the active list. Only
		// visible when the entire selection is assembly nodes, so it doesn't pollute right-click
		// menus opened on member / namespace / resource rows. MEF discovers this via the
		// [ExportContextMenuEntry] attribute and surfaces it through ContextMenuEntryRegistry.
		[ExportContextMenuEntry(Header = nameof(ICSharpCode.ILSpy.Properties.Resources._Remove), Icon = "Images/Delete", Order = 910)]
		[System.Composition.Shared]
		sealed class RemoveAssembly : IContextMenuEntry
		{
			public bool IsVisible(TextViewContext context)
			{
				var nodes = context.SelectedTreeNodes;
				return nodes is { Length: > 0 } && nodes.All(n => n is AssemblyTreeNode);
			}

			public bool IsEnabled(TextViewContext context) => true;

			public void Execute(TextViewContext context)
			{
				if (context.SelectedTreeNodes == null)
					return;
				// Snapshot before mutation — unloading reshapes the tree and the live selection.
				var nodes = context.SelectedTreeNodes.OfType<AssemblyTreeNode>().ToArray();
				if (nodes.Length > 0)
					nodes[0].Delete(nodes);
			}
		}

		// Right-click → "Reload" — re-reads each selected assembly from disk so the user can
		// pick up edits made by an external build without restarting ILSpy. Same visibility
		// shape as Remove (assembly nodes only). The model's existing path-restoration plumbing
		// handles re-selecting equivalent nodes after the reload churns the tree.
		[ExportContextMenuEntry(Header = nameof(ICSharpCode.ILSpy.Properties.Resources._Reload), Icon = "Images/Refresh", Order = 900)]
		[System.Composition.Shared]
		[method: System.Composition.ImportingConstructor]
		sealed class ReloadAssembly(AssemblyTree.AssemblyTreeModel assemblyTreeModel) : IContextMenuEntry
		{
			public bool IsVisible(TextViewContext context)
			{
				var nodes = context.SelectedTreeNodes;
				return nodes is { Length: > 0 } && nodes.All(n => n is AssemblyTreeNode);
			}

			public bool IsEnabled(TextViewContext context) => true;

			public void Execute(TextViewContext context)
			{
				if (context.SelectedTreeNodes == null)
					return;
				// Snapshot before mutation — ReloadAssembly mutates the AssemblyList and the
				// live tree selection.
				var nodes = context.SelectedTreeNodes.OfType<AssemblyTreeNode>().ToArray();
				var paths = nodes.Select(n => AssemblyTree.AssemblyTreeModel.GetPathForNode(n)).ToArray();
				foreach (var node in nodes)
				{
					var loaded = node.LoadedAssembly;
					loaded.AssemblyList.ReloadAssembly(loaded.FileName);
				}
				// Re-select using the saved paths so the user keeps their position after the
				// LoadedAssembly instances are swapped out.
				if (paths.Length > 0)
				{
					var restored = paths
						.Select(p => assemblyTreeModel.FindNodeByPath(p, returnBestMatch: true))
						.OfType<ICSharpCode.ILSpyX.TreeView.SharpTreeNode>()
						.LastOrDefault();
					if (restored != null)
						assemblyTreeModel.SelectNode(restored);
				}
			}
		}

		// Right-click → "Load Dependencies" — resolves every AssemblyReference on every
		// selected assembly through that assembly's resolver, in parallel. Useful when
		// IL references types from assemblies that haven't been loaded yet; running this
		// first turns "unresolved type" placeholders into linked, decompilable nodes.
		// Visible when the selection is exactly one or more valid loaded assemblies.
		[ExportContextMenuEntry(Header = nameof(ICSharpCode.ILSpy.Properties.Resources._LoadDependencies), Category = nameof(ICSharpCode.ILSpy.Properties.Resources.Dependencies), Order = 700)]
		[System.Composition.Shared]
		[method: System.Composition.ImportingConstructor]
		sealed class LoadDependencies(AssemblyTree.AssemblyTreeModel assemblyTreeModel) : IContextMenuEntry
		{
			public bool IsVisible(TextViewContext context)
			{
				var nodes = context.SelectedTreeNodes;
				return nodes is { Length: > 0 }
					&& nodes.All(n => n is AssemblyTreeNode { LoadedAssembly.IsLoadedAsValidAssembly: true });
			}

			public bool IsEnabled(TextViewContext context) => true;

			public async void Execute(TextViewContext context)
			{
				if (context.SelectedTreeNodes == null)
					return;
				await assemblyTreeModel.LoadDependenciesAsync(context.SelectedTreeNodes);
			}
		}

		// Promotes an auto-loaded (on-demand resolved) dependency into a permanent member of the
		// assembly list, so it survives a list reload. Visible only when an auto-loaded assembly is
		// selected. Mirrors the previous version's "Add to main list".
		[ExportContextMenuEntry(Header = nameof(ICSharpCode.ILSpy.Properties.Resources._AddMainList), Category = nameof(ICSharpCode.ILSpy.Properties.Resources.Dependencies), Order = 710)]
		[System.Composition.Shared]
		[method: System.Composition.ImportingConstructor]
		sealed class AddToMainList(AssemblyTree.AssemblyTreeModel assemblyTreeModel) : IContextMenuEntry
		{
			public bool IsVisible(TextViewContext context)
				=> context.SelectedTreeNodes?.OfType<AssemblyTreeNode>().Any(n => n.IsAutoLoaded) == true;

			public bool IsEnabled(TextViewContext context)
				=> context.SelectedTreeNodes?.OfType<AssemblyTreeNode>().Any() == true;

			public void Execute(TextViewContext context)
			{
				if (context.SelectedTreeNodes == null)
					return;
				foreach (var node in context.SelectedTreeNodes.OfType<AssemblyTreeNode>())
				{
					if (node.LoadedAssembly.HasLoadError)
						continue;
					node.LoadedAssembly.IsAutoLoaded = false;
					node.RaisePropertyChanged(nameof(ILSpyTreeNode.IsAutoLoaded));
				}
				assemblyTreeModel.AssemblyList?.RefreshSave();
			}
		}
	}
}
