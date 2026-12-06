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
using System.Composition.Hosting;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Platform;
using Avalonia.VisualTree;

using AwesomeAssertions;

using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.Commands;
using ICSharpCode.ILSpy.Languages;
using ICSharpCode.ILSpy.Options;
using ICSharpCode.ILSpy.TreeNodes;
using ICSharpCode.ILSpy.Views.Controls;
using ICSharpCode.ILSpyX.TreeView;

using NUnit.Framework;

using SkiaSharp;

namespace ICSharpCode.ILSpy.Tests.Plugins;

/// <summary>
/// The ported sample plugin (Test.Plugin.dll) exposes its extension points through the same MEF
/// contracts the app composes at startup. This loads the built plugin assembly (not referenced into
/// this test's output, to avoid polluting the headless app's *.Plugin.dll scan) and asserts its
/// exports resolve against the Avalonia app's extension-point types.
/// </summary>
[TestFixture]
public class TestPluginCompositionTests
{
	static Assembly LoadPlugin()
	{
		// AppContext.BaseDirectory is .../ILSpy.Tests/bin/<Config>/net11.0/. The plugin targets net10.0
		// (the host loads it as a library, so its TFM need not track the test project's), and builds to
		// the sibling TestPlugin/bin/<Config>/net10.0/ (the ProjectReference guarantees it's built first).
		var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
		var config = Path.GetFileName(Path.GetDirectoryName(baseDir)!);
		var repo = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
		var dll = Path.Combine(repo, "TestPlugin", "bin", config, "net10.0", "Test.Plugin.dll");

		File.Exists(dll).Should().BeTrue($"the sample plugin must be built at {dll}");
		return Assembly.LoadFrom(dll);
	}

	[Test]
	public void Plugin_Contributes_A_Custom_Language()
	{
		using var container = new ContainerConfiguration().WithAssembly(LoadPlugin()).CreateContainer();

		container.GetExports<Language>().Should().Contain(l => l.Name == "Custom",
			"the plugin exports a Language named 'Custom'");
	}

	[Test]
	public void Plugin_Contributes_An_Options_Page()
	{
		using var container = new ContainerConfiguration().WithAssembly(LoadPlugin()).CreateContainer();

		// [ExportOptionPage] exports under the named "OptionPages" contract, not the default one.
		container.GetExports<IOptionPage>("OptionPages").Should().Contain(p => p.Title == "TestPlugin",
			"the plugin exports an [ExportOptionPage] titled 'TestPlugin'");
	}

	[Test]
	public void Plugin_Contributes_An_About_Page_Addition()
	{
		using var container = new ContainerConfiguration().WithAssembly(LoadPlugin()).CreateContainer();

		container.GetExports<IAboutPageAddition>().Should().NotBeEmpty(
			"the plugin exports an IAboutPageAddition");
	}

	[Test]
	public void Commands_With_A_DI_Constructor_Mark_It_Importing()
	{
		// System.Composition can only instantiate a parameterized command constructor when it is
		// marked [ImportingConstructor]. A command export whose ctor takes services but lacks the
		// attribute throws when the menu/toolbar builder materialises it -- which previously took the
		// whole menu bar down. Guard every exported command in the plugin.
		var commands = LoadPlugin().GetTypes()
			.Where(t => typeof(System.Windows.Input.ICommand).IsAssignableFrom(t) && !t.IsAbstract);

		foreach (var type in commands)
		{
			var ctors = type.GetConstructors();
			if (ctors.Any(c => c.GetParameters().Length == 0))
				continue; // a parameterless ctor is always fine
			ctors.Should().Contain(
				c => c.GetCustomAttribute<System.Composition.ImportingConstructorAttribute>() != null,
				$"{type.Name} has only parameterized constructors, so one must be [ImportingConstructor]");
		}
	}

	[AvaloniaTest]
	public void Plugin_Icon_Resolves_From_The_Plugin_Assembly()
	{
		// An icon path that is not one of the host's built-in icons names an AvaloniaResource in
		// the assembly that declares the command.
		var plugin = LoadPlugin();

		var icon = Images.ResolveByPath("Clear.png", plugin);

		icon.Should().NotBeNull("Test.Plugin embeds Clear.png as an AvaloniaResource");
		// The headless renderer accepts any bytes as a bitmap, so decode the resource with Skia
		// to know that what the plugin embeds is an image.
		using (var stream = AssetLoader.Open(new Uri("avares://Test.Plugin/Clear.png")))
		using (var decoded = SKBitmap.Decode(stream))
		{
			decoded.Should().NotBeNull("the embedded image decodes");
			new PixelSize(decoded.Width, decoded.Height).Should().Be(new PixelSize(16, 16));
		}
		Images.ResolveByPath("Images/Open", plugin).Should().BeSameAs(Images.Open,
			"a plugin can still name one of the host's built-in icons");
		Images.ResolveByPath("Missing.png", plugin).Should().BeNull("there is no such resource");
		Images.ResolveByPath("Clear.png").Should().BeNull("without an owner only built-in icons resolve");
	}

	// The sample plugin under another assembly name, the way a build with that name produces it.
	static Assembly LoadPluginAs(string assemblyName, int index)
	{
		var directory = Path.Combine(AppContext.BaseDirectory, "RenamedPlugins");
		Directory.CreateDirectory(directory);
		// Not named after the assembly: some of the names are no file names on Windows.
		var file = Path.Combine(directory, $"Renamed{index}.dll");
		using (var definition = Mono.Cecil.AssemblyDefinition.ReadAssembly(LoadPlugin().Location))
		{
			definition.Name.Name = assemblyName;
			definition.MainModule.Name = assemblyName + ".dll";
			definition.Write(file);
		}
		return Assembly.LoadFrom(file);
	}

	[AvaloniaTest]
	public void Plugin_Icon_Resolves_Whatever_Characters_The_Assembly_Name_Holds()
	{
		// The assembly name becomes the authority of the resource URI. Some characters end the
		// authority there unless they are escaped, and escaping the others keeps Avalonia from
		// recognizing the loaded assembly by its name.
		string[] names = [
			"O'Reilly.Plugin", "A,B.Plugin", "A=B.Plugin", "Hash#Tag.Plugin", "Per%cent.Plugin", "Per%41cent.Plugin",
			"Quest?ion.Plugin", "My Tools.Plugin", "At@Sign.Plugin", "Plus+Sign.Plugin", "Semi;Colon.Plugin",
			"Brack[et].Plugin", "Größe.Plugin",
		];

		for (int i = 0; i < names.Length; i++)
		{
			var plugin = LoadPluginAs(names[i], i);
			plugin.GetName().Name.Should().Be(names[i]);

			Images.ResolveByPath("Clear.png", plugin).Should().NotBeNull($"'{names[i]}' embeds Clear.png");
		}
	}

	[AvaloniaTest]
	public async Task Plugin_Commands_Show_Their_Icons_In_Toolbar_Menu_And_Context_Menu()
	{
		// The sample plugin goes through the same MEF registries and UI builders as a plugin
		// dropped next to the app, so a builder that ignores the plugin's resources shows here.
		var plugin = LoadPlugin();
		AppComposition.CreateContainer(plugin);
		var (window, vm) = await TestHarness.BootAsync();

		var toolbar = await window.WaitForComponent<MainToolBar>();
		var button = toolbar.GetVisualDescendants().OfType<Button>()
			.SingleOrDefault(b => b.Command?.GetType().Assembly == plugin);
		button.Should().NotBeNull("the plugin exports one toolbar command");
		button!.Content.Should().BeOfType<GrayscaleAwareImage>(
			"a toolbar button without an icon falls back to its tooltip text")
			.Which.Source.Should().NotBeNull();

		var nativeMenu = NativeMenu.GetMenu(window);
		nativeMenu.Should().NotBeNull("MainMenu.Attach sets the native menu on the window");
		var menuItem = nativeMenu!.Items.OfType<NativeMenuItem>()
			.SelectMany(top => top.Menu?.Items.OfType<NativeMenuItem>() ?? [])
			.SingleOrDefault(item => item.Command?.GetType().Assembly == plugin);
		menuItem.Should().NotBeNull("the plugin exports one main-menu command");
		menuItem!.Icon.Should().NotBeNull("the plugin's MenuIcon is rasterized into the menu item");

		var entries = AppComposition.Current.GetExport<ContextMenuEntryRegistry>().Entries
			.Where(e => e.Value.GetType().Assembly == plugin)
			.ToArray();
		entries.Should().ContainSingle("the plugin exports one context-menu entry");
		var node = vm.AssemblyTreeModel.FindNode<AssemblyTreeNode>("System.Linq");
		var contextMenu = ContextMenuProvider.Build(entries, new TextViewContext { SelectedTreeNodes = new SharpTreeNode[] { node } });
		contextMenu.Should().NotBeNull("the plugin's entry is visible when a tree node is selected");
		contextMenu!.Items.OfType<MenuItem>().Single().Icon.Should().BeOfType<Image>(
			"the plugin's context-menu Icon is shown")
			.Which.Source.Should().NotBeNull();
	}

	[AvaloniaTest]
	public void Every_Declared_Icon_Resolves()
	{
		// The builders skip an icon they cannot resolve without any error, so a misspelled name or
		// a resource that was never embedded only shows as a missing picture. Walk every icon the
		// app and the sample plugin declare, across all three extension points.
		var plugin = LoadPlugin();
		var host = AppComposition.CreateContainer(plugin);

		var declared = host.GetExport<ToolbarCommandRegistry>().Commands
			.Select(c => (Icon: c.Metadata.ToolbarIcon, Owner: (object)c.CreateExport().Value))
			.Concat(host.GetExport<MainMenuCommandRegistry>().Commands
				.Select(c => (Icon: c.Metadata.MenuIcon, Owner: (object)c.CreateExport().Value)))
			.Concat(host.GetExport<ContextMenuEntryRegistry>().Entries
				.Select(e => (Icon: e.Metadata.Icon, Owner: (object)e.Value)))
			.Where(d => !string.IsNullOrEmpty(d.Icon))
			.ToList();

		declared.Should().Contain(d => d.Owner.GetType().Assembly == plugin,
			"the sample plugin declares icons of its own");
		foreach (var (icon, owner) in declared)
		{
			Images.ResolveByPath(icon, owner.GetType().Assembly).Should().NotBeNull(
				$"{owner.GetType().FullName} declares the icon '{icon}'");
		}
	}
}
