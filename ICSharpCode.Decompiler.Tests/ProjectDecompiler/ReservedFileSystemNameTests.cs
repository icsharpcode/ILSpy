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

using System.IO;
using System.Linq;

using ICSharpCode.Decompiler.Util;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.ProjectDecompiler;

/// <summary>
/// Windows reserves the device names below as file/directory names — both bare ("CON") and,
/// on many Windows versions, with an extension appended ("CON.cs" resolves to \\.\CON).
/// Every sanitizer in <see cref="PathUtilities"/> must escape the base name (the part
/// before the first dot) with a trailing underscore so the decompiled output is creatable on
/// Windows (issue #3775).
/// </summary>
[TestFixture]
public sealed class ReservedFileSystemNameTests
{
	[TestCase("a........b", "a.b")]
	[TestCase("  .name  ", "name")]
	[TestCase(".....name", "name")]
	[TestCase(". .git", "git")]
	[TestCase("name...", "name")]
	[TestCase("...", "_")]
	[TestCase("a?b", "a_b")]
	[TestCase("a b", "a_b")]
	[TestCase("a+b-c@d", "a_b-c_d")]
	[TestCase("-name", "_name")]
	[TestCase("--name", "_-name")]
	[TestCase(". -name", "_name")]
	[TestCase("a--b", "a--b")]
	[TestCase("name.ext-part", "name.ext-part")]
	[TestCase("Box`1", "Box")]
	[TestCase("Box`1:kept", "Box_kept")]
	[TestCase("Pair`2", "Pair")]
	[TestCase("prefix:name", "prefix_name")]
	[TestCase(":name", "_name")]
	[TestCase("prefix:name.txt", "prefix_name.txt")]
	[TestCase("Res`1[System.String]", "Res_System.String_")]
	[TestCase("List`1+Enumerator", "List_Enumerator")]
	[TestCase("data`one", "data_one")]
	[TestCase("Select``2", "Select")]
	[TestCase("M``1<T>", "M_T_")]
	[TestCase("Foo`1a", "Foo_1a")]
	[TestCase("Foo`12_x", "Foo_12_x")]
	[TestCase("Example\u212A", "Example\u212A")]
	[TestCase("Example\u0301", "Example_")]
	[TestCase("Example\U00010400", "Example_")]
	public void FileNameCleanupPreservesValidCharacters(string input, string expected)
	{
		Assert.That(PathUtilities.CleanUpFileName(input, null), Is.EqualTo(expected));
	}

	[TestCase("name.cs", ".cs", "name.cs")]
	[TestCase("name.CS", ".cs", "name.CS")]
	[TestCase("  name...  ", ".cs", "name.cs")]
	[TestCase("IndexOf(T) : int", ".cs", "IndexOf_T____int.cs")]
	[TestCase(".editorconfig", null, "editorconfig")]
	public void FileNameCleanupAddsExtensionOnce(string input, string? extension, string expected)
	{
		Assert.That(PathUtilities.CleanUpFileName(input, extension), Is.EqualTo(expected));
	}

	[Test]
	public void ResourcePathSkipsEmptySegments()
	{
		Assert.That(PathUtilities.SanitizeRelativePath(@"\\\x\\y/"), Is.EqualTo($"x{Sep}y"));
	}

	[TestCase(@"C:\folder\file.txt", "C_/folder/file.txt")]
	[TestCase("prefix:name/file.txt", "prefix_name/file.txt")]
	[TestCase("folder/name:part.txt", "folder/name_part.txt")]
	[TestCase("folder/file`1.txt", "folder/file.txt")]
	[TestCase("folder`1/file.txt", "folder/file.txt")]
	[TestCase("views/`1.baml", "views/_.baml")]
	[TestCase("dir/`1", "dir/_")]
	[TestCase("folder/data`one.txt", "folder/data_one.txt")]
	[TestCase("dir/`b.png", "dir/_b.png")]
	[TestCase("folder/name.txt`1", "folder/name.txt")]
	[TestCase("folder/img`1a.png", "folder/img_1a.png")]
	public void ResourcePathHandlesGenericSuffixAndColon(string input, string expected)
	{
		Assert.That(PathUtilities.SanitizeRelativePath(input), Is.EqualTo(expected.Replace('/', Sep)));
	}

	[TestCase("a:b:c", "a_b_c")]
	[TestCase("a`b`1", "a_b")]
	public void DirectoryNameReplacesColonAndRemovesArity(string input, string expected)
	{
		Assert.That(PathUtilities.CleanUpDirectoryName(input), Is.EqualTo(expected));
	}

	[Test]
	public void BacktickResourceExtensionStillReceivesBuildToolProtection()
	{
		Assert.That(PathUtilities.SanitizeProjectResourcePath("Directory.Build`1.props"),
			Is.EqualTo("Directory.Build.props.bin"));
	}

	[Test]
	public void ResourcePathFindsLastNamedSegmentBeforeTrailingEmptySegments()
	{
		string name = new string('a', 300);
		string input = string.Concat(Enumerable.Repeat("./", 120000)) + name + ".txt/"
			+ string.Concat(Enumerable.Repeat(" . /", 10));
		var stopwatch = System.Diagnostics.Stopwatch.StartNew();
		Assert.That(PathUtilities.SanitizeRelativePath(input), Is.EqualTo(new string('a', 246) + ".txt"));
		Assert.That(stopwatch.Elapsed, Is.LessThan(System.TimeSpan.FromSeconds(5)));
	}

	[TestCase("folder/file.txt/./  /", "folder/file.txt")]
	[TestCase("folder/file.txt\\..\\ \\", "folder/file.txt")]
	[TestCase("./.../ ", "_")]
	[TestCase("folder./file.txt", "folder/file.txt")]
	[TestCase("a.b./file.cs", "a.b/file.cs")]
	[TestCase("folder /file.txt", "folder/file.txt")]
	public void ResourcePathIgnoresTrailingDotAndWhitespaceSegments(string input, string expected)
	{
		Assert.That(PathUtilities.SanitizeRelativePath(input), Is.EqualTo(expected.Replace('/', Sep)));
	}

	[Test]
	public void NamespacePathFoldsDotsAndHandlesLeadingDot()
	{
		Assert.That(PathUtilities.NamespaceToDirectoryPath(".name...other."), Is.EqualTo($"_{Sep}name{Sep}other"));
	}

	[Test]
	public void PossibleUnicodeDeviceAliasesAreEscaped()
	{
		Assert.That(PathUtilities.CleanUpFileName("\u00e9", ".cs"), Is.EqualTo("\u00e9_.cs"));
	}

	// Scripts that are caseless in every Unicode version cannot fold to an ASCII
	// device name, so names written in them are not escaped (issue #4431).
	[TestCase("\u7528\u6237")] // CJK ideographs
	[TestCase("\u30e6\u30fc\u30b6\u30fc")] // Katakana
	[TestCase("\u3042\u3044")] // Hiragana
	[TestCase("\uc0ac\uc6a9\uc790")] // Hangul syllables
	[TestCase("\u0645\u062d\u0645\u062f")] // Arabic
	[TestCase("\u0645\u062d\u0645\u062f\u0661")] // Arabic followed by an Arabic-Indic digit
	[TestCase("\u05e9\u05dc\u05d5\u05dd")] // Hebrew
	[TestCase("\u0e01\u0e02")] // Thai
	[TestCase("\u0915\u0916")] // Devanagari
	public void CaselessScriptNamesAreNotEscaped(string name)
	{
		using (Assert.EnterMultipleScope())
		{
			Assert.That(PathUtilities.CleanUpFileName(name, ".cs"), Is.EqualTo(name + ".cs"));
			Assert.That(PathUtilities.CleanUpDirectoryName(name), Is.EqualTo(name));
			Assert.That(PathUtilities.NamespaceToDirectoryPath(name + ".Foo"), Is.EqualTo(name + Sep + "Foo"));
		}
	}

	[Test]
	public void CaselessScriptResourceNamesAreNotMadeInert()
	{
		Assert.That(PathUtilities.SanitizeProjectResourcePath("\u753b\u50cf.png"), Is.EqualTo("\u753b\u50cf.png"));
	}

	// Cased scripts can fold, so they keep the conservative wildcard treatment.
	[TestCase("\u041c\u043e\u0434\u0435\u043b\u0438")] // Cyrillic
	[TestCase("\u0395\u03bb\u03bb\u03ac\u03b4\u03b1")] // Greek
	public void CasedScriptNamesRemainEscaped(string name)
	{
		Assert.That(PathUtilities.CleanUpDirectoryName(name), Is.EqualTo(name + "_"));
	}

	// The Arabic-Indic digits are caseless, but the best-fit mapping of Windows code
	// page 1256 converts them to ASCII digits, so an ANSI API reads these as COM1 and LPT9.
	[TestCase("COM\u0661")]
	[TestCase("lpt\u0669")]
	public void ArabicIndicDigitDeviceNamesRemainEscaped(string name)
	{
		using (Assert.EnterMultipleScope())
		{
			Assert.That(PathUtilities.CleanUpFileName(name, ".cs"), Is.EqualTo(name + "_.cs"));
			Assert.That(PathUtilities.CleanUpDirectoryName(name), Is.EqualTo(name + "_"));
			Assert.That(PathUtilities.NamespaceToDirectoryPath(name + ".Foo"), Is.EqualTo(name + "_" + Sep + "Foo"));
		}
	}

	[Test]
	public void LongUnicodeNamePreservesExtensionAndFitsFilesystem()
	{
		string result = PathUtilities.CleanUpFileName(new string('\u00e9', 255), ".cs");
		Assert.That(result, Does.EndWith(".cs"));
		Assert.That(System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)
			? result.Length : System.Text.Encoding.UTF8.GetByteCount(result), Is.LessThanOrEqualTo(255));
	}

	[Test]
	public void Utf8BoundaryIncludesExtension()
	{
		string result = PathUtilities.CleanUpFileName(new string('\u00e9', 127), ".cs");
		Assert.That(result, Does.EndWith(".cs"));
		Assert.That(System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)
			? result.Length : System.Text.Encoding.UTF8.GetByteCount(result), Is.LessThanOrEqualTo(255));
	}

	[Test]
	public void OversizedExtensionIsNotDiscarded()
	{
		string result = PathUtilities.CleanUpFileName("name." + new string('x', 300), null);
		Assert.That(result, Is.EqualTo("name." + new string('x', 245)));
	}

	[Test]
	public void TruncationDoesNotCreateConsecutiveDots()
	{
		string result = PathUtilities.CleanUpFileName(new string('a', 250) + ".bcd", ".cs");
		Assert.That(result, Does.Not.Contain(".."));
		Assert.That(result, Does.EndWith(".cs"));
	}

	/// <summary>
	/// The length limit can cut the basename directly behind an embedded dot; the 246 case
	/// keeps "a...a." before ".cs" is appended.
	/// </summary>
	[Test]
	public void TruncationAtAnEmbeddedDotDoesNotCreateConsecutiveDots([Range(240, 252)] int length)
	{
		string result = PathUtilities.CleanUpFileName(new string('a', length) + ".bcd", ".cs");
		using (Assert.EnterMultipleScope())
		{
			Assert.That(result, Does.Not.Contain(".."));
			Assert.That(result, Does.EndWith(".cs"));
		}
	}

	[Test]
	public void LongExtensionDoesNotThrowOrExceedComponentLimit()
	{
		string result = PathUtilities.CleanUpFileName("abcd", "." + new string('x', 251));
		Assert.That(result.Length, Is.LessThanOrEqualTo(255));
		Assert.That(result, Does.StartWith("a."));
		Assert.That(result.Length, Is.LessThanOrEqualTo(250));
	}

	[Test]
	public void LongReservedDirectoryRemainsEscapedAndWithinLimit()
	{
		string result = PathUtilities.CleanUpDirectoryName("CON." + new string('x', 251));
		Assert.That(result.Length, Is.LessThanOrEqualTo(255));
		Assert.That(result.Split('.')[0], Is.EqualTo("CON_").IgnoreCase);
	}

	[Test]
	public void LongReservedFileRemainsEscapedAndWithinLimit()
	{
		string result = PathUtilities.CleanUpFileName("CON." + new string('x', 125), "." + new string('y', 126));
		Assert.That(result.Length, Is.LessThanOrEqualTo(255));
		Assert.That(result.Split('.')[0], Is.EqualTo("CON_").IgnoreCase);
	}

	[Test]
	public void EveryComponentReservesFiveUnitsForEscapes()
	{
		string name = new string('a', 300);
		string result = PathUtilities.SanitizeRelativePath(name + "/" + name + ".txt");
		var segments = result.Split(Sep);
		Assert.That(segments, Has.Length.EqualTo(2));
		Assert.That(segments[0], Is.EqualTo(new string('a', 250)));
		Assert.That(segments[1], Is.EqualTo(new string('a', 246) + ".txt"));
	}

	[Test]
	public void ReservedBuildToolNameKeepsBothEscapesWithinLimit()
	{
		string result = PathUtilities.SanitizeProjectResourcePath("CON." + new string('a', 246) + ".props");
		Assert.That(result, Does.StartWith("CON_."));
		Assert.That(result, Does.EndWith(".props.bin"));
		Assert.That(result.Length, Is.LessThanOrEqualTo(255));
	}

	[Test]
	public void LongBuildToolInputKeepsExtensionBeforeInertSuffix()
	{
		string result = PathUtilities.SanitizeProjectResourcePath(new string('a', 250) + ".user");
		Assert.That(result, Is.EqualTo(new string('a', 245) + ".user.bin"));
	}

	[Test]
	public void ProjectResourceInTheBuildToolsIntermediateDirectoryIsInert()
	{
		Assert.That(PathUtilities.SanitizeProjectResourcePath("obj/data.txt"), Is.EqualTo($"obj{Sep}data.txt.bin"));
	}

	[Test]
	public void TruncationPrecedesCharacterReplacement()
	{
		string result = PathUtilities.CleanUpDirectoryName("prefix" + new string('?', 300));
		Assert.That(result, Is.EqualTo("prefix" + new string('_', 244)));
	}

	[Test]
	public void TruncationPrecedesTrimmingForDirectoriesAndFiles()
	{
		string input = new string('.', 245) + "abcdefgh";
		Assert.That(PathUtilities.CleanUpDirectoryName(input), Is.EqualTo("abcde"));
		Assert.That(PathUtilities.CleanUpFileName(input, ".cs"), Is.EqualTo("ab.cs"));
		Assert.That(PathUtilities.SanitizeRelativePath(input + "/data.txt"), Is.EqualTo($"abcde{Sep}data.txt"));
		Assert.That(PathUtilities.CleanUpDirectoryName(new string(' ', 245) + "abcdefgh"), Is.EqualTo("abcde"));
		Assert.That(PathUtilities.CleanUpFileName(new string('.', 250) + "name", null), Is.EqualTo("_"));
	}

	[Test]
	public void TrimmingRemovesDotsExposedByTruncation()
	{
		string input = new string('a', 248) + "..more";
		Assert.That(PathUtilities.CleanUpDirectoryName(input), Is.EqualTo(new string('a', 248)));
	}

	[Test]
	public void TruncationMeasuresOriginalMultibyteCharacters()
	{
		string result = PathUtilities.CleanUpDirectoryName("prefix" + new string('\u0301', 200));
		int replacements = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows) ? 200 : 122;
		Assert.That(result, Is.EqualTo("prefix" + new string('_', replacements)));
	}

	[Test]
	public void ResourcePathTrimsLeadingDotsFromComponents()
	{
		Assert.That(PathUtilities.SanitizeRelativePath(".git/.config"), Is.EqualTo($"git{Sep}config"));
		Assert.That(PathUtilities.SanitizeRelativePath("folder/.txt"), Is.EqualTo($"folder{Sep}txt"));
	}

	[Test]
	public void ResourcePathAllowsOnlyNonLeadingHyphens()
	{
		Assert.That(PathUtilities.SanitizeRelativePath("-first/a-b/-file.txt"),
			Is.EqualTo($"_first{Sep}a-b{Sep}_file.txt"));
		Assert.That(PathUtilities.NamespaceToDirectoryPath("-first.a-b"),
			Is.EqualTo($"_first{Sep}a-b"));
	}

	[TestCase("..")]
	[TestCase("a/..")]
	[TestCase("a/../..")]
	public void ResourcePathsNeverContainParentDirectorySegments(string input)
	{
		Assert.That(PathUtilities.SanitizeRelativePath(input).Split(Sep), Does.Not.Contain(".."));
	}

	[TestCase("name.")]
	[TestCase("name ")]
	[TestCase("name. ")]
	[TestCase("name .")]
	public void DirectoryNamesDoNotEndInDotsOrWhitespace(string input)
	{
		string result = PathUtilities.CleanUpDirectoryName(input);
		Assert.That(result, Is.Not.Empty);
		Assert.That(result[^1] == '.' || char.IsWhiteSpace(result[^1]), Is.False);
	}

	[TestCase("glo\u0131al.json")]
	[TestCase("nug\u0131t.config")]
	[TestCase("omn\u0131sharp.json")]
	[TestCase("glo\u1160bal.json")]
	[TestCase("nuget.conf\u0131g")]
	[TestCase("omni\u017Fharp.json")]
	[TestCase("global.j\u017Fon")]
	[TestCase("om\u1160ni\u017Fharp.json")]
	[TestCase("Directory.Build.prop\u017f")]
	public void BuildToolNamesConservativelyMatchNonAsciiCharacters(string name)
	{
		Assert.That(PathUtilities.SanitizeProjectResourcePath(name), Does.EndWith(".bin"));
	}

	[TestCase("o\u0131j/data.txt")]
	[TestCase("o\u1160bj/project.assets.json")]
	[TestCase("\u1160bj/project.assets.json")]
	public void IntermediateDirectoryConservativelyMatchesNonAsciiCharacters(string name)
	{
		string result = PathUtilities.SanitizeProjectResourcePath(name);
		Assert.That(result, Does.EndWith(".bin"));
	}

	[TestCase("ordinary.json")]
	[TestCase("other/project.assets.json")]
	[TestCase("glo\u0131xy.json")]
	public void UnrelatedNamesAreNotTreatedAsBuildFiles(string name)
	{
		Assert.That(PathUtilities.SanitizeProjectResourcePath(name), Does.Not.EndWith(".bin"));
	}

	static readonly string[] ReservedNames = {
		"AUX", "CON", "NUL", "PRN",
		"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
		"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
	};

	static readonly char Sep = Path.DirectorySeparatorChar;

	[Test]
	public void CleanUpFileNameEscapesReservedNames([ValueSource(nameof(ReservedNames))] string name)
	{
		Assert.That(PathUtilities.CleanUpFileName(name, ".cs"), Is.EqualTo($"{name}_.cs"));
	}

	[Test]
	public void CleanUpFileNameEscapesReservedNamesCaseInsensitively([ValueSource(nameof(ReservedNames))] string name)
	{
		string lower = name.ToLowerInvariant();
		Assert.That(PathUtilities.CleanUpFileName(lower, ".cs"), Is.EqualTo($"{lower}_.cs"));
	}

	[Test]
	public void CleanUpFileNameEscapesTheBaseNameOfMultiDotNames()
	{
		// The underscore must land on the base name: Windows device-name parsing ignores
		// everything after the first dot, so "con.fig.cs_" would still resolve to \\.\CON.
		Assert.That(PathUtilities.CleanUpFileName("con.fig", ".cs"), Is.EqualTo("con_.fig.cs"));
	}

	[Test]
	public void SanitizeRelativePathEscapesReservedNames([ValueSource(nameof(ReservedNames))] string name)
	{
		Assert.That(PathUtilities.SanitizeRelativePath(name + ".txt"), Is.EqualTo($"{name}_.txt"));
	}

	[Test]
	public void SanitizeRelativePathEscapesReservedDirectorySegments([ValueSource(nameof(ReservedNames))] string name)
	{
		Assert.That(PathUtilities.SanitizeRelativePath(name + "/data.bin"), Is.EqualTo($"{name}_{Sep}data.bin"));
	}

	[Test]
	public void SanitizeRelativePathEscapesReservedFinalSegments([ValueSource(nameof(ReservedNames))] string name)
	{
		Assert.That(PathUtilities.SanitizeRelativePath($"dir/{name}.png"), Is.EqualTo($"dir{Sep}{name}_.png"));
	}

	[Test]
	public void CleanUpDirectoryNameEscapesReservedNames([ValueSource(nameof(ReservedNames))] string name)
	{
		Assert.That(PathUtilities.CleanUpDirectoryName(name), Is.EqualTo(name + "_"));
	}

	[Test]
	public void NamespaceToDirectoryPathEscapesReservedLeadingSegments([ValueSource(nameof(ReservedNames))] string name)
	{
		Assert.That(PathUtilities.NamespaceToDirectoryPath(name + ".Foo"), Is.EqualTo($"{name}_{Sep}Foo"));
	}

	[Test]
	public void NamespaceToDirectoryPathEscapesReservedTrailingSegments([ValueSource(nameof(ReservedNames))] string name)
	{
		Assert.That(PathUtilities.NamespaceToDirectoryPath("Foo." + name), Is.EqualTo($"Foo{Sep}{name}_"));
	}

	[Test]
	[TestCase("Console")]
	[TestCase("CONtoso")]
	[TestCase("con1")]
	[TestCase("com10")]
	[TestCase("lpt10")]
	public void NamesMerelyStartingWithReservedNamesAreNotEscaped(string name)
	{
		using (Assert.EnterMultipleScope())
		{
			Assert.That(PathUtilities.CleanUpFileName(name, ".cs"), Is.EqualTo(name + ".cs"));
			Assert.That(PathUtilities.SanitizeRelativePath(name + ".txt"), Is.EqualTo(name + ".txt"));
			Assert.That(PathUtilities.CleanUpDirectoryName(name), Is.EqualTo(name));
		}
	}

	[Test]
	public void OrdinaryPathsPassThroughUnchanged()
	{
		using (Assert.EnterMultipleScope())
		{
			Assert.That(PathUtilities.SanitizeRelativePath("config.txt"), Is.EqualTo("config.txt"));
			Assert.That(PathUtilities.SanitizeRelativePath("dir/file.png"), Is.EqualTo($"dir{Sep}file.png"));
			Assert.That(PathUtilities.SanitizeRelativePath("images/\u03B2eta.png"), Is.EqualTo($"images{Sep}\u03B2eta.png"));
			Assert.That(PathUtilities.SanitizeRelativePath("\u03B2eta/logo.json"), Is.EqualTo($"\u03B2eta{Sep}logo.json"));
			Assert.That(PathUtilities.SanitizeRelativePath("\u03B2eta.json"), Is.EqualTo("\u03B2eta.json"));
			Assert.That(PathUtilities.NamespaceToDirectoryPath("Foo.Bar"), Is.EqualTo($"Foo{Sep}Bar"));
		}
	}

	[TestCase("Directory.Build.props")]
	[TestCase("Directory.Build.props.")]
	[TestCase("Project.csproj.user")]
	[TestCase("Directory.Build.pro\u115Fps")]
	public void SanitizeProjectResourcePathMakesBuildFilesInert(string name)
	{
		Assert.That(PathUtilities.SanitizeProjectResourcePath(name), Does.EndWith(".bin"));
	}
}
