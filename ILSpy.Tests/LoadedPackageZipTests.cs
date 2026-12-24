// Copyright (c) 2026 Roman Zhykhor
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
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Headless.NUnit;

using ICSharpCode.Decompiler;
using ICSharpCode.ILSpy.AppEnv;
using ICSharpCode.ILSpy.Languages;
using ICSharpCode.ILSpyX;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests;

[TestFixture]
public sealed class LoadedPackageZipTests
{
	string zipPath = null!;

	[SetUp]
	public void SetUp()
	{
		zipPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".zip");
	}

	[TearDown]
	public void TearDown()
	{
		File.Delete(zipPath);
	}

	[Test]
	public void TryGetLength_DoesNotReadTheFileAgain()
	{
		WriteZip(("a.dll", "first"), ("lib/b.dll", "second entry"), ("empty.txt", ""));
		var package = LoadedPackage.FromZipFile(zipPath);
		File.Delete(zipPath);

		Assert.That(package.Entries.Select(entry => entry.TryGetLength()), Is.EqualTo(new long?[] { 5, 12, 0 }));
	}

	[Test]
	public void TryOpenStream_AllocatesIndependentlyOfTheEntryCount()
	{
		const int entryCount = 1000;
		WriteZip(Enumerable.Range(0, entryCount).Select(i => (i + ".dll", "x")).ToArray());
		var package = LoadedPackage.FromZipFile(zipPath);

		long before = GC.GetAllocatedBytesForCurrentThread();
		foreach (var entry in package.Entries)
			entry.TryOpenStream()!.Dispose();
		long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.That(allocated / entryCount, Is.LessThan(64 * 1024));
	}

	[Test]
	public void TryOpenStream_InParallel_ReturnsTheContentOfEachEntry()
	{
		var files = Enumerable.Range(0, 200).Select(i => (Name: i + ".dll", Content: new string((char)('a' + i % 26), i * 100))).ToArray();
		WriteZip(files);
		var package = LoadedPackage.FromZipFile(zipPath);

		string[] contents = new string[files.Length];
		Parallel.For(0, files.Length, i => contents[i] = ReadText(package.Entries[i]));

		Assert.That(contents, Is.EqualTo(files.Select(file => file.Content)));
	}

	[Test]
	public void TryOpenStream_DoesNotKeepTheFileOpen()
	{
		WriteZip(("a.dll", "content"));
		var package = LoadedPackage.FromZipFile(zipPath);

		using var stream = package.Entries.Single().TryOpenStream();

		Assert.That(() => new FileStream(zipPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(), Throws.Nothing);
	}

	[Test]
	public void TryOpenStream_ReadsTheCurrentContentOfARewrittenFile()
	{
		WriteZip(("a.dll", "old"), ("removed.dll", "removed"));
		var package = LoadedPackage.FromZipFile(zipPath);
		Assert.That(ReadText(package.Entries[0]), Is.EqualTo("old"));

		WriteZip(("added.dll", "added"), ("a.dll", "new content"));

		Assert.That(ReadText(package.Entries[0]), Is.EqualTo("new content"));
		Assert.That(package.Entries[1].TryOpenStream(), Is.Null);
	}

	[Test]
	public void TryOpenStream_WorksAgainOnceAMissingFileIsBack()
	{
		WriteZip(("a.dll", "content"));
		var package = LoadedPackage.FromZipFile(zipPath);
		var entry = package.Entries.Single();
		Assert.That(ReadText(entry), Is.EqualTo("content"));

		File.Delete(zipPath);
		Assert.That(() => entry.TryOpenStream(), Throws.InstanceOf<FileNotFoundException>());

		WriteZip(("a.dll", "content is back"));
		Assert.That(ReadText(entry), Is.EqualTo("content is back"));
	}

	[AvaloniaTest]
	public async Task Decompile_StopsListingEntriesOnceCanceled()
	{
		WriteZip(("first.dll", "a"), ("second.dll", "b"));
		var (_, vm) = await TestHarness.BootAsync();
		var node = vm.AssemblyTreeModel.FindAssemblyNode(await vm.OpenAssemblyAsync(zipPath));
		var language = AppComposition.Current.GetExport<LanguageService>().CurrentLanguage;
		using var cancellation = new CancellationTokenSource();
		var options = new DecompilationOptions(new DecompilerSettings()) { CancellationToken = cancellation.Token };
		using var writer = new CancelingWriter("first.dll", cancellation);

		Assert.That(() => node!.Decompile(language, new PlainTextOutput(writer), options), Throws.InstanceOf<OperationCanceledException>());

		Assert.That(writer.ToString(), Does.Contain("first.dll").And.Not.Contain("second.dll"));
	}

	void WriteZip(params (string Name, string Content)[] files)
	{
		using var file = new FileStream(zipPath, FileMode.Create);
		using var archive = new ZipArchive(file, ZipArchiveMode.Create);
		foreach (var (name, content) in files)
		{
			using var stream = archive.CreateEntry(name).Open();
			stream.Write(Encoding.UTF8.GetBytes(content));
		}
	}

	static string ReadText(PackageEntry entry)
	{
		using var reader = new StreamReader(entry.TryOpenStream()!);
		return reader.ReadToEnd();
	}

	sealed class CancelingWriter(string trigger, CancellationTokenSource cancellation) : StringWriter
	{
		public override void Write(string? value)
		{
			base.Write(value);
			if (value?.Contains(trigger) == true)
				cancellation.Cancel();
		}
	}
}
