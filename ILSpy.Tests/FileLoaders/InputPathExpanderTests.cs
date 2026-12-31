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
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

using AwesomeAssertions;

using ICSharpCode.ILSpyX.FileLoaders;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests.FileLoaders;

[TestFixture]
public class InputPathExpanderTests
{
	string dir = null!;

	[SetUp]
	public void SetUp()
	{
		dir = Path.Combine(Path.GetTempPath(), "ILSpyInputPathExpander_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
	}

	[TearDown]
	public void TearDown()
	{
		Directory.Delete(dir, recursive: true);
	}

	string Touch(string relativePath)
	{
		string path = InDir(relativePath);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, "");
		return path;
	}

	string InDir(string relativePath) => Path.Combine(dir, relativePath.Replace('/', Path.DirectorySeparatorChar));

	InputExpansion Expand(params string[] args) => InputPathExpander.Expand(args, dir);

	/// <summary>Fails the test as soon as the expander asks the file system anything.</summary>
	sealed class ForbiddenFileSystem : InputFileSystem
	{
		public override bool FileExists(string path) => throw new AssertionException("File.Exists was asked about " + path);

		public override bool IsNetworkDrive(string driveRoot) => throw new AssertionException("The drive type was asked for " + driveRoot);

		public override IEnumerable<FileSystemInfo> EnumerateEntries(string directory) => throw new AssertionException("Enumerated " + directory);
	}

	[Test]
	public void Literal_Existing_File_Is_Returned_As_An_Absolute_Path()
	{
		string file = Touch("a.dll");

		var result = Expand("a.dll");

		result.Files.Should().Equal(file);
		result.Unmatched.Should().BeEmpty();
		result.Rejected.Should().BeEmpty();
	}

	[Test]
	public void Literal_Missing_File_Passes_Through_As_An_Absolute_Path()
	{
		// The helper does not check literal arguments for existence: the caller's own
		// "file not found" handling has to keep seeing them.
		var result = Expand("missing.dll");

		result.Files.Should().Equal(InDir("missing.dll"));
		result.Unmatched.Should().BeEmpty();
		result.Rejected.Should().BeEmpty();
	}

	[Test]
	public void Literal_File_With_A_Non_Loadable_Extension_Is_Not_Filtered()
	{
		string file = Touch("foo.pdb");

		Expand("foo.pdb").Files.Should().Equal(file);
	}

	[Test]
	public void Star_Matches_Only_The_Top_Level()
	{
		string top = Touch("a.dll");
		Touch("sub/b.dll");

		Expand("*.dll").Files.Should().Equal(top);
	}

	[Test]
	public void Double_Star_Recurses()
	{
		string top = Touch("a.dll");
		string nested = Touch("sub/b.dll");
		string deep = Touch("sub/deeper/c.dll");

		Expand("**/*.dll").Files.Should().Equal(top, nested, deep);
	}

	[Test]
	public void Bare_Star_Keeps_Only_Loadable_Files()
	{
		string dll = Touch("a.dll");
		string exe = Touch("b.exe");
		Touch("a.pdb");
		Touch("a.xml");
		Touch("a.deps.json");

		Expand("*").Files.Should().Equal(dll, exe);
	}

	[TestCase("**/*.pdb")]
	[TestCase("**/a.pdb")]
	[TestCase("s?b/*.pdb")]
	public void Pattern_That_Spells_Out_Its_Extension_Is_Not_Limited_To_Loadable_Files(string pattern)
	{
		Touch("sub/a.dll");
		string pdb = Touch("sub/a.pdb");

		Expand(pattern).Files.Should().Equal(pdb);
	}

	[TestCase("**")]
	[TestCase("*.*")]
	[TestCase("a*")]
	[TestCase("a.p*")]
	[TestCase("a.pd?")]
	[TestCase("x.pdb*/*")]
	public void Pattern_That_Leaves_The_Extension_Open_Keeps_Only_Loadable_Files(string pattern)
	{
		Touch("a.pdb");
		Touch("x.pdb1/a.pdb");

		Expand(pattern).Files.Should().BeEmpty();
	}

	[Test]
	public void Extension_Pattern_Does_Not_Match_Longer_Extensions()
	{
		string dll = Touch("x.dll");
		Touch("x.dll_old");
		Touch("x.dllx");

		Expand("*.dll").Files.Should().Equal(dll);
	}

	[Test]
	public void Question_Mark_Matches_Exactly_One_Character()
	{
		Touch("a.dll");
		string one = Touch("ab.dll");
		Touch("abc.dll");
		string inDirectory = Touch("lib1/x.dll");
		Touch("lib/x.dll");
		Touch("lib12/x.dll");

		Expand("a?.dll").Files.Should().Equal(one);
		Expand("lib?/*.dll").Files.Should().Equal(inDirectory);
	}

	[Test]
	public void Matches_Are_Sorted_And_Overlapping_Patterns_Do_Not_Duplicate()
	{
		string b = Touch("b.dll");
		string a = Touch("a.dll");
		string ab = Touch("ab.dll");

		Expand("*.dll", "a*.dll", "b.dll").Files.Should().Equal(a, ab, b);
	}

	[Test]
	public void Arguments_Keep_Their_Order()
	{
		// Only the matches of one pattern are sorted. The order of the arguments is the
		// order the user asked for, and it decides the order of the output.
		string z = Touch("z.dll");
		string a = Touch("a.dll");
		string m = Touch("sub/m.dll");

		Expand("z.dll", "sub/*.dll", "a.dll").Files.Should().Equal(z, m, a);
	}

	[Test]
	public void Relative_Pattern_Resolves_Against_The_Base_Directory()
	{
		string file = Touch("a.dll");
		Path.GetFullPath(Environment.CurrentDirectory).Should().NotBe(Path.GetFullPath(dir),
			"the test must be able to tell the base directory from the current directory");

		Expand("*.dll").Files.Should().Equal(file);
	}

	[Test]
	public void Pattern_Without_A_Match_Is_Unmatched()
	{
		Touch("a.exe");

		var result = Expand("*.dll");

		result.Files.Should().BeEmpty();
		result.Unmatched.Should().Equal(InDir("*.dll"));
		result.Rejected.Should().BeEmpty();
	}

	[Test]
	public void Pattern_That_Matches_Only_Non_Loadable_Files_Is_Unmatched()
	{
		Touch("a.pdb");

		var result = Expand("a.*");

		result.Files.Should().BeEmpty();
		result.Unmatched.Should().Equal(InDir("a.*"));
	}

	[Test]
	public void Pattern_Under_A_Nonexistent_Root_Is_Unmatched()
	{
		var result = Expand("no-such-directory/*.dll");

		result.Files.Should().BeEmpty();
		result.Unmatched.Should().Equal(InDir("no-such-directory/*.dll"));
		result.Rejected.Should().BeEmpty();
	}

	[TestCase(@"a\*\..\b\*.dll")]
	[TestCase("a/*/../b/*.dll")]
	[TestCase("*/..")]
	public void Parent_Segment_After_A_Wildcard_Is_Rejected(string pattern)
	{
		Touch("a/x/y.dll");
		Touch("a/b/z.dll");
		Touch("b/z.dll");

		var result = Expand(pattern);

		result.Files.Should().BeEmpty();
		result.Unmatched.Should().BeEmpty();
		result.Rejected.Select(r => r.Pattern).Should().Equal(pattern);
		result.Rejected[0].Reason.Should().Contain("..");
	}

	[Test]
	public void Parent_Segment_Before_The_First_Wildcard_Is_Allowed()
	{
		string file = Touch("a.dll");
		Directory.CreateDirectory(InDir("sub"));

		Expand("sub/../*.dll").Files.Should().Equal(file);
	}

	[Test]
	public void Square_Brackets_Are_Literal_Characters()
	{
		Touch("a.dll");
		Touch("b.dll");
		string literal = Touch("[ab].dll");
		string literalWithSuffix = Touch("[ab]x.dll");

		Expand("[ab].dll").Files.Should().Equal(literal);
		Expand("[ab]*.dll").Files.Should().Equal(literal, literalWithSuffix);
	}

	[Test]
	[Platform(Exclude = "Win", Reason = "'*' is not a legal file name character on Windows")]
	public void Existing_File_Whose_Name_Contains_A_Wildcard_Is_Taken_Literally()
	{
		string literal = Touch("a*b.dll");
		Touch("aXb.dll");

		var result = Expand("a*b.dll");

		result.Files.Should().Equal(literal);
		result.Unmatched.Should().BeEmpty();
	}

	[Test]
	public void Exceeding_The_Match_Cap_Returns_Nothing_From_That_Pattern()
	{
		Touch("a.dll");
		Touch("b.dll");
		Touch("c.dll");
		string other = Touch("other/x.exe");

		var result = InputPathExpander.Expand(["*.dll", "other/*.exe"], dir, maxMatches: 2);

		result.Files.Should().Equal(other);
		result.Unmatched.Should().BeEmpty();
		result.Rejected.Select(r => r.Pattern).Should().Equal(InDir("*.dll"));
	}

	[Test]
	public void Reaching_The_Match_Cap_Exactly_Is_Allowed()
	{
		string a = Touch("a.dll");
		string b = Touch("b.dll");

		InputPathExpander.Expand(["*.dll"], dir, maxMatches: 2).Files.Should().Equal(a, b);
	}

	[Test]
	public void Exceeding_The_Visited_Entries_Cap_Returns_Nothing_From_That_Pattern()
	{
		Touch("tree/a.dll");
		for (int i = 0; i < 20; i++)
			Touch($"tree/noise/{i}.txt");

		var result = InputPathExpander.Expand(["tree/**/*.dll"], dir, maxVisitedEntries: 10);

		result.Files.Should().BeEmpty();
		result.Unmatched.Should().BeEmpty();
		result.Rejected.Select(r => r.Pattern).Should().Equal(InDir("tree/**/*.dll"));
	}

	[Test]
	[Platform(Exclude = "Win", Reason = "creating a symbolic link needs elevation on Windows; see the junction test")]
	public void Symbolic_Links_To_Directories_Are_Not_Followed()
	{
		string inside = Touch("root/a.dll");
		Touch("outside/secret.dll");
		Directory.CreateSymbolicLink(InDir("root/loop"), InDir("root"));
		Directory.CreateSymbolicLink(InDir("root/escape"), InDir("outside"));

		var result = Expand("root/**/*.dll");

		result.Files.Should().Equal(inside);
		result.Rejected.Should().BeEmpty();
	}

	[Test]
	[Platform(Exclude = "Win", Reason = "creating a symbolic link needs elevation on Windows")]
	public void Symbolic_Link_Named_In_The_Fixed_Part_Of_The_Path_Is_Used()
	{
		Touch("outside/a.dll");
		Directory.CreateSymbolicLink(InDir("link"), InDir("outside"));

		Expand("link/*.dll").Files.Should().Equal(InDir("link/a.dll"));
	}

	[Test]
	[Platform("Win")]
	public void Junctions_Are_Not_Followed()
	{
		string inside = Touch("root/a.dll");
		Touch("outside/secret.dll");
		using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe") {
			ArgumentList = { "/c", "mklink", "/J", InDir("root/escape"), InDir("outside") },
			CreateNoWindow = true,
			UseShellExecute = false,
		})!)
		{
			mklink.WaitForExit();
			mklink.ExitCode.Should().Be(0, "the junction must exist for the test to mean anything");
		}

		try
		{
			Expand(@"root\**\*.dll").Files.Should().Equal(inside);
		}
		finally
		{
			// Remove the junction itself, so the recursive delete cannot reach its target.
			Directory.Delete(InDir("root/escape"));
		}
	}

	[Test]
	public void Double_Star_Does_Not_Enter_Dot_Directories()
	{
		string visible = Touch("src/a.dll");
		string hidden = Touch(".git/objects.dll");
		Touch("src/.vs/cache.dll");

		Expand("**/*.dll").Files.Should().Equal(visible);
		Expand("*/*.dll").Files.Should().Equal(visible);
		// Named in the fixed part of the path, the same directory is an ordinary root.
		Expand(".git/*.dll").Files.Should().Equal(hidden);
	}

	[Test]
	[Platform("Win")]
	public void Double_Star_Does_Not_Enter_Directories_With_The_Hidden_Attribute()
	{
		string visible = Touch("src/a.dll");
		string hidden = Touch("secret/b.dll");
		File.SetAttributes(InDir("secret"), File.GetAttributes(InDir("secret")) | FileAttributes.Hidden);

		Expand(@"**\*.dll").Files.Should().Equal(visible);
		Expand(@"secret\*.dll").Files.Should().Equal(hidden);
	}

	[Test]
	public void Matching_Is_Case_Sensitive_On_Linux_Only()
	{
		string file = Touch("a.dll");

		var result = Expand("A.D*");

		if (OperatingSystem.IsLinux())
		{
			result.Files.Should().BeEmpty();
			result.Unmatched.Should().Equal(InDir("A.D*"));
		}
		else
		{
			result.Files.Should().Equal(file);
		}
	}

	[TestCase(@"\\server\share\*.dll")]
	[TestCase(@"\\?\UNC\server\share\*.dll")]
	[TestCase("//server/share/*.dll")]
	[TestCase(@"\/server/share\*.dll")]
	[TestCase(@"\\?\C:\x\*.dll")]
	[TestCase(@"\\.\C:\x\*.dll")]
	[TestCase(@"\??\C:\x\*.dll")]
	public void Network_And_Device_Patterns_Are_Rejected_Without_Touching_The_File_System(string pattern)
	{
		var result = InputPathExpander.Expand([pattern], dir, 1000, 100_000, new ForbiddenFileSystem());

		result.Files.Should().BeEmpty();
		result.Unmatched.Should().BeEmpty();
		result.Rejected.Should().ContainSingle();
	}

	[TestCase(@"\\server\share")]
	[TestCase(@"\\server\share\sub")]
	[TestCase("//server/share")]
	[TestCase(@"\\?\C:\x")]
	public void Relative_Pattern_Under_A_Network_Base_Directory_Is_Rejected_Without_Touching_The_File_System(string baseDirectory)
	{
		var result = InputPathExpander.Expand(["*.dll"], baseDirectory, 1000, 100_000, new ForbiddenFileSystem());

		result.Files.Should().BeEmpty();
		result.Unmatched.Should().BeEmpty();
		result.Rejected.Should().ContainSingle();
	}

	[TestCase(@"\\server\share\a.dll")]
	[TestCase("//server/share/a.dll")]
	[TestCase(@"\\?\C:\x\a.dll")]
	[TestCase(@"\\?\UNC\server\share\a.dll")]
	[TestCase(@"\??\C:\x\a.dll")]
	public void Literal_Network_Path_Passes_Through_Without_Touching_The_File_System(string path)
	{
		var result = InputPathExpander.Expand([path], dir, 1000, 100_000, new ForbiddenFileSystem());

		result.Files.Should().Equal(Path.GetFullPath(path, dir));
		result.Rejected.Should().BeEmpty();
	}

	[Test]
	[Platform("Win")]
	public void Literal_UNC_Path_Is_Unchanged_On_Windows()
	{
		var result = InputPathExpander.Expand([@"\\server\share\a.dll"], dir, 1000, 100_000, new ForbiddenFileSystem());

		result.Files.Should().Equal(@"\\server\share\a.dll");
	}

	sealed class NetworkDriveFileSystem : InputFileSystem
	{
		public List<string> AskedDrives { get; } = new();

		public override bool FileExists(string path) => false;

		public override bool IsNetworkDrive(string driveRoot)
		{
			AskedDrives.Add(driveRoot);
			return true;
		}

		public override IEnumerable<FileSystemInfo> EnumerateEntries(string directory) => throw new AssertionException("Enumerated " + directory);
	}

	[Test]
	[Platform("Win")]
	public void Pattern_On_A_Network_Drive_Is_Rejected_Without_Enumerating()
	{
		var fileSystem = new NetworkDriveFileSystem();

		var result = InputPathExpander.Expand([@"Z:\share\*.dll"], dir, 1000, 100_000, fileSystem);

		result.Files.Should().BeEmpty();
		result.Rejected.Select(r => r.Pattern).Should().Equal(@"Z:\share\*.dll");
		fileSystem.AskedDrives.Should().Equal(@"Z:\");
	}

	[Test]
	public void Fixed_Directories_Between_Two_Double_Stars_Are_Matched()
	{
		string file = Touch("src/App/bin/Release/net10.0/App.dll");
		Touch("src/App/bin/Debug/net10.0/App.dll");
		Touch("src/App/obj/Release/net10.0/App.dll");

		Expand("src/**/bin/Release/**/*.dll").Files.Should().Equal(file);
	}

	/// <summary>
	/// Lists a directory like the real file system, except that looking at the entries chosen
	/// by <paramref name="entryFails"/>, counted from 1 in ordinal order, fails.
	/// </summary>
	sealed class UnreadableEntryFileSystem(Func<int, bool> entryFails) : InputFileSystem
	{
		public override IEnumerable<FileSystemInfo> EnumerateEntries(string directory)
			=> new Entries(base.EnumerateEntries(directory).OrderBy(entry => entry.Name, StringComparer.Ordinal).GetEnumerator(), entryFails);

		sealed class Entries(IEnumerator<FileSystemInfo> inner, Func<int, bool> entryFails) : IEnumerable<FileSystemInfo>, IEnumerator<FileSystemInfo>
		{
			int position;

			public FileSystemInfo Current => inner.Current;

			object System.Collections.IEnumerator.Current => Current;

			public bool MoveNext() => entryFails(++position) ? throw new IOException("This entry cannot be read.") : inner.MoveNext();

			public void Reset() => throw new NotSupportedException();

			public void Dispose() => inner.Dispose();

			public IEnumerator<FileSystemInfo> GetEnumerator() => this;

			System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
		}
	}

	[Test]
	public void An_Entry_That_Cannot_Be_Read_Does_Not_Hide_The_Entries_After_It()
	{
		string[] files = [Touch("a.dll"), Touch("b.dll"), Touch("c.dll")];

		var result = InputPathExpander.Expand(["*.dll"], dir, 1000, 100_000, new UnreadableEntryFileSystem(position => position == 2));

		result.Files.Should().Equal(files);
		result.Rejected.Should().BeEmpty();
	}

	[Test]
	public void A_Directory_That_Fails_On_Every_Entry_Uses_Up_The_Visited_Entries_Cap()
	{
		Touch("a.dll");

		var result = InputPathExpander.Expand(["*.dll"], dir, 1000, 50, new UnreadableEntryFileSystem(_ => true));

		result.Files.Should().BeEmpty();
		result.Rejected.Should().ContainSingle().Which.Reason.Should().Contain("51 of them could not be read");
	}

	[Test]
	[Platform("Win")]
	public void Drive_Relative_Argument_For_Another_Drive_Than_The_Base_Directory_Uses_The_Current_Directory_Of_Its_Drive()
	{
		string currentDirectory = Environment.CurrentDirectory;
		string drive = currentDirectory[..2];
		Path.GetPathRoot(currentDirectory).Should().NotBe(currentDirectory, "the root would hide the difference");
		string baseDirectory = (char.ToUpperInvariant(drive[0]) == 'Q' ? "R" : "Q") + @":\base";

		var result = InputPathExpander.Expand([drive + "a.dll"], baseDirectory, 1000, 100_000, new ForbiddenFileSystem());

		result.Files.Should().Equal(Path.Combine(currentDirectory, "a.dll"));
	}

	[Test]
	public void Wildcards_Do_Not_Match_Dot_Files()
	{
		string file = Touch("Foo.dll");
		string dotFile = Touch("._Foo.dll");

		Expand("*.dll").Files.Should().Equal(file);
		Expand("**/*.dll").Files.Should().Equal(file);
		Expand("._Foo.dll").Files.Should().Equal(dotFile);
	}

	[Test]
	[Platform("Win")]
	public void Wildcards_Do_Not_Match_Files_With_The_Hidden_Attribute()
	{
		string file = Touch("a.dll");
		string hidden = Touch("b.dll");
		File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);

		Expand("*.dll").Files.Should().Equal(file);
		Expand("b.dll").Files.Should().Equal(hidden);
	}

	[Test]
	[Platform(Exclude = "Win", Reason = "creating a symbolic link needs elevation on Windows")]
	public void Symbolic_Links_To_Files_Are_Not_Matched()
	{
		string outside = Touch("outside/secret.dll");
		string real = Touch("tree/real.dll");
		string link = InDir("tree/link.dll");
		File.CreateSymbolicLink(link, outside);

		Expand("tree/*.dll").Files.Should().Equal(real);
		Expand("tree/link.dll").Files.Should().Equal(link);
	}

	[Test]
	public void Double_Star_Inside_A_Name_Stays_In_One_Directory()
	{
		string top = Touch("in/top.dll");
		Touch("in/sub/s.dll");

		Expand("in/**.dll").Files.Should().Equal(top);
	}

	[Test]
	public void A_Dot_In_A_Pattern_Has_To_Be_In_The_Name()
	{
		string file = Touch("with.dot/x.dll");
		Touch("without/x.dll");

		Expand("*.*/*.dll").Files.Should().Equal(file);
	}

	[Test]
	public void Many_Stars_In_One_Name_Do_Not_Take_Long_On_A_Long_File_Name()
	{
		Touch(new string('.', 240) + "xx.dll");
		var watch = Stopwatch.StartNew();

		var result = Expand("*.*.*.*.*.?.dll");

		result.Files.Should().BeEmpty();
		watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
	}

	[Test]
	public void Existing_File_Is_Taken_Literally_Even_Behind_A_Parent_Segment_After_A_Wildcard()
	{
		// The same file that a program without wildcard expansion opens for this argument.
		string file = Touch("x.dll");

		var result = Expand("a*/../x.dll");

		result.Files.Should().Equal(file);
		result.Rejected.Should().BeEmpty();
	}

	[TestCase("sub/*/")]
	[TestCase(@"sub\*\")]
	[TestCase("sub/**/")]
	public void Pattern_That_Ends_With_A_Separator_Is_Rejected(string pattern)
	{
		Touch("sub/s1.dll");
		Touch("sub/dir/s2.dll");

		var result = Expand(pattern);

		result.Files.Should().BeEmpty();
		result.Rejected.Select(r => r.Pattern).Should().Equal(pattern);
	}

	[Test]
	public void Either_Separator_Works_In_Front_Of_The_First_Wildcard()
	{
		string file = Touch("t8/in/a.dll");
		string inDotDirectory = Touch("lib/.dot/b.dll");
		Directory.CreateDirectory(InDir("sub"));

		Expand(@"sub\..\t8\in\*.dll").Files.Should().Equal(file);
		Expand(@"lib\.dot\*.dll").Files.Should().Equal(inDotDirectory);
		Expand(@"t8\in\nomatch*.dll").Unmatched.Should().Equal(InDir("t8/in/nomatch*.dll"));
	}

	[Test]
	public void Search_That_Goes_Deeper_Than_The_Level_Limit_Is_Rejected()
	{
		string top = Touch("a.dll");
		Touch(string.Concat(Enumerable.Repeat("d/", InputPathExpander.MaxDirectoryDepth + 1)) + "deep.dll");

		var result = Expand("**/*.dll");

		result.Files.Should().BeEmpty();
		result.Rejected.Should().ContainSingle().Which.Reason.Should().Contain("levels");
		Expand("*.dll").Files.Should().Equal(top);
	}

	[Test]
	public void Files_That_Only_A_Pattern_Found_Are_Listed_Separately()
	{
		string named = Touch("a.dll");
		string matched = Touch("b.dll");

		Expand("a.dll", "*.dll").FilesFromPatterns.Should().Equal(matched);
		Expand("*.dll", "a.dll").FilesFromPatterns.Should().Equal(matched);
		Expand("a.dll").FilesFromPatterns.Should().BeEmpty();
	}

	[Test]
	public void Empty_Argument_Passes_Through()
	{
		// Not a path at all; the caller reports it the way it always did.
		Expand("").Files.Should().Equal("");
	}

	[Test]
	public void Loadable_Extensions_Are_Matched_Case_Insensitively()
	{
		InputPathExpander.LoadableExtensions.Should().BeEquivalentTo(".dll", ".exe", ".winmd", ".wasm", ".nupkg");
		InputPathExpander.IsLoadableFile("a.DLL").Should().BeTrue();
		InputPathExpander.IsLoadableFile(Path.Combine("x", "pkg.NuPkg")).Should().BeTrue();
		InputPathExpander.IsLoadableFile("a.pdb").Should().BeFalse();
		InputPathExpander.IsLoadableFile("dll").Should().BeFalse();
	}
}
