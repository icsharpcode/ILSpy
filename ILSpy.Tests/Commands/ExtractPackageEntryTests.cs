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
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;

using AwesomeAssertions;

using ICSharpCode.ILSpy.Commands;
using ICSharpCode.ILSpyX.TreeView;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests.Commands;

[TestFixture]
public class ExtractPackageEntryTests
{
	[AvaloniaTest]
	public async Task Extracting_a_package_to_a_folder_makes_entries_read_by_tools_inert()
	{
		// Git takes a folder holding HEAD, "objects" and "refs" for a repository and runs the
		// commands its "config" names; MSBuild imports Directory.Build.props from any parent folder.
		string dir = Directory.CreateDirectory(
			Path.Combine(Path.GetTempPath(), "ILSpy.Tests.Extract", Guid.NewGuid().ToString("N"))).FullName;
		try
		{
			string packagePath = Path.Combine(dir, "package.zip");
			using (var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create))
			{
				foreach (string name in new[] { "HEAD", "config", "objects/x", "refs/x", "Directory.Build.props" })
				{
					using var writer = new StreamWriter(zip.CreateEntry(name).Open());
					writer.Write(name);
				}
			}
			var (_, vm) = await TestHarness.BootAsync();
			var package = await vm.OpenAssemblyAsync(packagePath);
			var packageNode = vm.AssemblyTreeModel.FindAssemblyNode(package);
			((object?)packageNode).Should().NotBeNull();

			string target = Path.Combine(dir, "out");
			await ExtractPackageEntryContextMenuEntry.SaveAsync(
				vm.DockWorkspace, new SharpTreeNode[] { packageNode! }, target, isFile: false);

			Directory.GetFiles(target, "*", SearchOption.AllDirectories)
				.Should().BeEquivalentTo(new[] {
					Path.Combine(target, "HEAD.bin"),
					Path.Combine(target, "config"),
					Path.Combine(target, "objects", "x"),
					Path.Combine(target, "refs", "x"),
					Path.Combine(target, "Directory.Build.props.bin")
				});
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[AvaloniaTest]
	public async Task Extracting_colliding_entries_keeps_long_names_within_the_file_name_limit()
	{
		// '+' and '&' both sanitize to '_', so the two entries claim the same name on disk, and
		// that name is already as long as a file name can be once it carries the inert extension.
		string dir = Directory.CreateDirectory(
			Path.Combine(Path.GetTempPath(), "ILSpy.Tests.Extract", Guid.NewGuid().ToString("N"))).FullName;
		try
		{
			string packagePath = Path.Combine(dir, "package.zip");
			string longName = new string('a', 249) + ".user";
			using (var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create))
			{
				foreach (string name in new[] { "+" + longName, "&" + longName })
				{
					using var writer = new StreamWriter(zip.CreateEntry(name).Open());
					writer.Write(name);
				}
			}
			var (_, vm) = await TestHarness.BootAsync();
			var package = await vm.OpenAssemblyAsync(packagePath);
			var packageNode = vm.AssemblyTreeModel.FindAssemblyNode(package);
			((object?)packageNode).Should().NotBeNull();

			string target = Path.Combine(dir, "out");
			await ExtractPackageEntryContextMenuEntry.SaveAsync(
				vm.DockWorkspace, new SharpTreeNode[] { packageNode! }, target, isFile: false);

			Directory.GetFiles(target, "*", SearchOption.AllDirectories)
				.Should().BeEquivalentTo(new[] {
					Path.Combine(target, "_" + new string('a', 244) + ".user.bin"),
					Path.Combine(target, "_" + new string('a', 244) + ".use_2.bin")
				});
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[AvaloniaTest]
	public async Task Extracting_over_a_longer_file_replaces_its_whole_content()
	{
		string dir = Directory.CreateDirectory(
			Path.Combine(Path.GetTempPath(), "ILSpy.Tests.Extract", Guid.NewGuid().ToString("N"))).FullName;
		try
		{
			string packagePath = Path.Combine(dir, "package.zip");
			using (var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create))
			{
				using var writer = new StreamWriter(zip.CreateEntry("data.txt").Open());
				writer.Write("new");
			}
			var (_, vm) = await TestHarness.BootAsync();
			var package = await vm.OpenAssemblyAsync(packagePath);
			var packageNode = vm.AssemblyTreeModel.FindAssemblyNode(package);
			((object?)packageNode).Should().NotBeNull();

			string target = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName;
			string file = Path.Combine(target, "data.txt");
			File.WriteAllText(file, "old and longer");
			await ExtractPackageEntryContextMenuEntry.SaveAsync(
				vm.DockWorkspace, new SharpTreeNode[] { packageNode! }, target, isFile: false);

			File.ReadAllText(file).Should().Be("new");
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}
}
