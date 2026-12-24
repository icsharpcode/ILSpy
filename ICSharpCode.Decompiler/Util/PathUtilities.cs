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

#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace ICSharpCode.Decompiler.Util
{
	/// <summary>Produces relative, portable filesystem names for decompiled output.</summary>
	public static class PathUtilities
	{
		/// <summary>
		/// The component length limit: UTF-16 code units on Windows or UTF-8 bytes on Unix.
		/// </summary>
		const int maxSegmentLength = 255;
		/// <summary>Space reserved for a device-name underscore and an inert extension.</summary>
		const int escapeLength = 5;
		/// <summary>Windows device names reserved even when a filename has an extension.</summary>
		static readonly string[] reservedNames = {
			"AUX", "CON", "NUL", "PRN",
			"COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
			"LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
		};

		/// <summary>Sanitizes a single filename and appends the extension if needed.</summary>
		/// <param name="text">The filename or basename to sanitize.</param>
		/// <param name="extension">The desired extension, with or without a leading dot; or null to preserve an existing extension.</param>
		public static string CleanUpFileName(string text, string? extension)
		{
			return CleanUpName(text, PathMode.FileName, extension);
		}

		/// <summary>Sanitizes a relative resource path.</summary>
		/// <param name="fileName">The resource path; either slash character can separate components.</param>
		public static string SanitizeRelativePath(string fileName)
		{
			return CleanUpName(fileName, PathMode.ResourcePath, null);
		}

		/// <summary>Sanitizes a resource path and prevents build tools from reading it implicitly.</summary>
		/// <param name="fileName">The resource path to sanitize for project export.</param>
		public static string SanitizeProjectResourcePath(string fileName)
		{
			return MakeInertForBuildTools(SanitizeRelativePath(fileName));
		}

		/// <summary>Prevents build tools from reading an already sanitized resource path implicitly.</summary>
		/// <param name="fileName">The sanitized relative resource path, in its final form on disk.</param>
		internal static string MakeInertForBuildTools(string fileName)
		{
			// Build tools read any file below the root obj directory, so every file there is renamed.
			int separator = fileName.IndexOf(Path.DirectorySeparatorChar);
			bool inIntermediateDirectory = separator > 0 && MayMatchAsciiName(fileName.AsSpan(0, separator), "OBJ");
			return inIntermediateDirectory || IsReadByBuildTools(fileName) ? AppendInertExtension(fileName) : fileName;
		}

		/// <summary>Sanitizes a single directory name.</summary>
		/// <param name="text">The directory name to sanitize, not a path.</param>
		public static string CleanUpDirectoryName(string text)
		{
			return CleanUpName(text, PathMode.DirectoryName, null);
		}

		/// <summary>Converts a namespace into a relative directory path.</summary>
		/// <param name="text">The namespace or path to split into directory components.</param>
		public static string NamespaceToDirectoryPath(string text)
		{
			return CleanUpName(text, PathMode.NamespacePath, null);
		}

		/// <summary>Determines which characters separate components and whether the last component has an extension.</summary>
		enum PathMode
		{
			/// <summary>A single filename; path separators are replaced and a final extension is preserved or supplied.</summary>
			FileName,
			/// <summary>A single directory name; path separators are replaced and dots remain within the name.</summary>
			DirectoryName,
			/// <summary>A relative path separated by slashes or backslashes; the final component is a filename.</summary>
			ResourcePath,
			/// <summary>A namespace path separated by dots, slashes, or backslashes; all components are directories.</summary>
			NamespacePath
		}

		/// <summary>Splits the input according to <paramref name="mode"/> and sanitizes its components.</summary>
		/// <param name="text">The input name or path.</param>
		/// <param name="mode">The rules for splitting components and treating the final component as a filename.</param>
		/// <param name="extension">The desired filename extension; used only in filename mode.</param>
		static string CleanUpName(string text, PathMode mode, string? extension)
		{
			// Split into components. Each component is limited, trimmed, cleaned, appended,
			// and then escaped; project items receive their MSBuild escape separately.
			var input = text.AsSpan();
			var result = new StringBuilder(text.Length);
			bool paths = mode is PathMode.ResourcePath or PathMode.NamespacePath;
			bool dotsSeparate = mode == PathMode.NamespacePath;
			// Find the final named resource segment once, avoiding repeated scans of empty segments.
			int lastResourceSegment = mode == PathMode.ResourcePath ? FindLastNamedSegmentStart(input) : -1;
			int start = 0;
			for (int i = 0; i <= input.Length; i++)
			{
				// The end of the input closes the last component just like a separator.
				// Dots separate namespace components but remain part of filenames.
				bool atEnd = i == input.Length;
				if (!atEnd && !(paths && (input[i] is '/' or '\\')) && !(dotsSeparate && input[i] == '.'))
					continue;

				var segment = input.Slice(start, i - start);
				// A leading namespace dot denotes an empty component; repeated separators are skipped.
				if (dotsSeparate && i == 0 && !atEnd && input[i] == '.')
					ProcessSegment(result, "_".AsSpan(), false, null);
				else if (!segment.IsEmpty)
				{
					// Only the last nonempty resource component has a filename extension.
					// A caller-supplied extension applies only to a single filename.
					bool lastFile = mode == PathMode.FileName || (mode == PathMode.ResourcePath && start == lastResourceSegment);
					ProcessSegment(result, segment, lastFile, mode == PathMode.FileName ? extension : null);
				}
				start = i + 1;
			}
			// An entirely empty path still needs a usable relative filename.
			if (result.Length == 0)
			{
				ProcessSegment(result, "_".AsSpan(), mode == PathMode.FileName, extension);
			}
			return result.ToString();
		}

		/// <summary>Limits, trims, cleans, appends, and escapes a path component.</summary>
		/// <param name="result">The builder receiving the component.</param>
		/// <param name="segment">The original component to sanitize.</param>
		/// <param name="isFile">Whether to identify and preserve a filename extension.</param>
		/// <param name="extension">An optional desired extension; ignored when <paramref name="isFile"/> is false.</param>
		static void ProcessSegment(StringBuilder result, ReadOnlySpan<char> segment, bool isFile, string? extension)
		{
			ReadOnlySpan<char> original = segment;
			ReadOnlySpan<char> suffix = default;
			if (isFile)
			{
				// Split the extension before limiting, just as the path is split into components.
				// Extension detection is a special case: ignore trailing dots and whitespace first
				// so they cannot hide or be mistaken for the extension. The basename is still
				// limited before its leading and trailing dots and whitespace are trimmed.
				int end = segment.Length;
				while (end > 0 && (segment[end - 1] == '.' || char.IsWhiteSpace(segment[end - 1])))
					end--;
				if (!string.IsNullOrEmpty(extension))
				{
					// Recognize an existing extension case-insensitively and preserve its casing.
					string normalized = extension![0] == '.' ? extension : "." + extension;
					if (segment.Slice(0, end).EndsWith(normalized.AsSpan(), StringComparison.OrdinalIgnoreCase))
					{
						suffix = segment.Slice(end - normalized.Length, normalized.Length);
						segment = segment.Slice(0, end - normalized.Length);
					}
					else
						suffix = normalized.AsSpan();
				}
				else
				{
					// Without a supplied extension, retain the part after the last dot.
					int dot = segment.Slice(0, end).LastIndexOf('.');
					int basenameStart = 0;
					while (basenameStart < dot && (segment[basenameStart] == '.' || char.IsWhiteSpace(segment[basenameStart])))
						basenameStart++;
					if (dot > basenameStart)
					{
						suffix = segment.Slice(dot, end - dot);
						segment = segment.Slice(0, dot);
					}
				}
			}
			// An oversized existing extension is treated as part of the name.
			if (!suffix.IsEmpty && string.IsNullOrEmpty(extension) && LimitSegment(suffix, maxSegmentLength - escapeLength - 1, out _).Length < suffix.Length)
			{
				segment = original;
				suffix = default;
			}
			// After the extension split, so "`1.baml" keeps its extension.
			segment = RemoveGenericArity(segment);
			suffix = RemoveGenericArity(suffix);
			// Limit the original basename before trimming either end. Reserve space for the
			// extension, a device-name underscore, and an inert extension.
			int available = maxSegmentLength - escapeLength;
			suffix = LimitSegment(suffix, available - 1, out int suffixUnits);
			segment = LimitSegment(segment, available - suffixUnits, out _);
			// Trim once after limiting, including any dots exposed by the cut.
			segment = TrimSegment(segment);
			int suffixEnd = suffix.Length;
			while (suffixEnd > 0 && (suffix[suffixEnd - 1] == '.' || char.IsWhiteSpace(suffix[suffixEnd - 1])))
				suffixEnd--;
			suffix = suffix.Slice(0, suffixEnd);
			// An empty directory is dropped; an empty filename becomes "_" so it cannot take over
			// its parent directory's path.
			if (!isFile && segment.IsEmpty && suffix.IsEmpty)
				return;
			int segmentStart = AppendCleanedSegment(result, segment, suffix);
			// Reserved device names match before the first dot, including conservative Unicode aliases.
			EscapeReservedFileSystemName(result, segmentStart);
		}

		static readonly Regex genericArity = new Regex(@"``?[0-9]+(?![\p{L}\p{N}_])", RegexOptions.CultureInvariant);

		/// <summary>Removes generic arity markers such as "`1" (type) and "``1" (method) that are not followed by
		/// an identifier character. Other backticks are left for sanitizing.</summary>
		/// <param name="text">A component's basename or extension.</param>
		static ReadOnlySpan<char> RemoveGenericArity(ReadOnlySpan<char> text)
		{
			return text.IndexOf('`') < 0 ? text : genericArity.Replace(text.ToString(), "").AsSpan();
		}

		/// <summary>Returns the longest prefix within the filesystem-unit limit.</summary>
		/// <param name="text">The original component text to limit.</param>
		/// <param name="limit">The maximum number of filesystem units.</param>
		/// <param name="units">The number of filesystem units in the returned prefix.</param>
		static ReadOnlySpan<char> LimitSegment(ReadOnlySpan<char> text, int limit, out int units)
		{
			units = 0;
			int i = 0;
			while (i < text.Length)
			{
				char c = text[i];
				int chars = 1;
				int length;
				if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
				{
					chars = 2;
					length = IsWindows ? 2 : 4;
				}
				else
				{
					// UTF-8 encodes an unpaired surrogate as the replacement character.
					length = IsWindows ? 1 : char.IsSurrogate(c) ? 3 : CharacterUnits(c);
				}
				if (units + length > limit)
					break;
				units += length;
				i += chars;
			}
			return text.Slice(0, i);
		}

		/// <summary>Trims leading and trailing whitespace or dots from a component.</summary>
		/// <param name="segment">The component to trim.</param>
		static ReadOnlySpan<char> TrimSegment(ReadOnlySpan<char> segment)
		{
			// Avoid special dot-prefixed names and Windows-ignored trailing dots and spaces.
			int start = 0, end = segment.Length;
			while (start < end && (char.IsWhiteSpace(segment[start]) || segment[start] == '.'))
				start++;
			while (end > start && (char.IsWhiteSpace(segment[end - 1]) || segment[end - 1] == '.'))
				end--;
			return segment.Slice(start, end - start);
		}

		/// <summary>Cleans and appends a limited, trimmed component and returns its starting index.</summary>
		/// <param name="result">The builder receiving the component.</param>
		/// <param name="segment">The component basename or directory name.</param>
		/// <param name="suffix">The filename extension, including its leading dot, or an empty span.</param>
		static int AppendCleanedSegment(StringBuilder result, ReadOnlySpan<char> segment, ReadOnlySpan<char> suffix)
		{
			// Emit separators only between components, keeping the result relative.
			if (result.Length > 0)
				result.Append(Path.DirectorySeparatorChar);
			int segmentStart = result.Length;
			AppendSanitized(result, segment, isSegmentStart: true);
			// Every emitted component needs a usable name, even if its basename was empty.
			if (result.Length == segmentStart)
				result.Append('_');
			AppendSanitized(result, suffix, isSegmentStart: false);
			return segmentStart;
		}

		/// <summary>Finds the start of the last component containing more than dots and whitespace.</summary>
		/// <param name="input">The resource path being processed.</param>
		/// <returns>The component's starting index, or -1 if no named component exists.</returns>
		static int FindLastNamedSegmentStart(ReadOnlySpan<char> input)
		{
			int i = input.Length - 1;
			while (i >= 0 && (input[i] is '/' or '\\' or '.' || char.IsWhiteSpace(input[i])))
				i--;
			if (i < 0)
				return -1;
			while (i >= 0 && input[i] is not ('/' or '\\'))
				i--;
			return i + 1;
		}

		/// <summary>Indicates whether component lengths are measured in UTF-16 code units.</summary>
		static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

		/// <summary>Returns the filesystem length of a non-surrogate character.</summary>
		/// <param name="c">The character to measure.</param>
		static int CharacterUnits(char c)
		{
			// A non-surrogate BMP character takes one UTF-16 unit or up to three UTF-8 bytes.
			return IsWindows || c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
		}

		/// <summary>Determines whether a character is permitted within a sanitized component.</summary>
		/// <param name="c">The character to check.</param>
		static bool IsAllowed(char c)
		{
			// Dots are structural; the caller handles the leading-hyphen restriction.
			return char.IsLetterOrDigit(c) || c is '_' or '.' or '-';
		}

		/// <summary>Appends sanitized characters from an already limited component.</summary>
		/// <param name="result">The builder receiving the sanitized characters.</param>
		/// <param name="text">The input characters to sanitize.</param>
		/// <param name="isSegmentStart">Whether the text begins a path component.</param>
		static void AppendSanitized(StringBuilder result, ReadOnlySpan<char> text, bool isSegmentStart)
		{
			// Replacement never increases the filesystem length of the limited input.
			bool previousDot = false;
			for (int i = 0; i < text.Length; i++)
			{
				char c = text[i];
				if (c == '.' && previousDot)
					continue;
				previousDot = c == '.';
				if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
				{
					// Replace a surrogate pair with one underscore.
					result.Append('_');
					i++;
				}
				else
				{
					if (!IsAllowed(c) || (isSegmentStart && i == 0 && c == '-'))
						c = '_';
					result.Append(c);
				}
			}
		}

		/// <summary>Escapes a possible Windows device name in the final component of the builder.</summary>
		/// <param name="result">The builder containing the component to escape.</param>
		/// <param name="start">The character index at which the final component begins.</param>
		static void EscapeReservedFileSystemName(StringBuilder result, int start)
		{
			// Windows device matching uses the part before the first dot, not the extension.
			int end = start;
			while (end < result.Length && result[end] != '.')
				end++;
			// A component holds at most maxSegmentLength filesystem units and no character takes
			// fewer than one unit, so the part before its first dot always fits in the buffer.
			if (end - start > maxSegmentLength)
				return;
			Span<char> component = stackalloc char[maxSegmentLength];
			for (int i = start; i < end; i++)
				component[i - start] = result[i];
			foreach (string name in reservedNames)
			{
				if (MayMatchAsciiName(component.Slice(0, end - start), name))
				{
					result.Insert(end, '_');
					return;
				}
			}
		}

		/// <summary>Determines whether a relative resource path may be read implicitly by build tools.</summary>
		/// <param name="fileName">The sanitized relative resource path to classify.</param>
		static bool IsReadByBuildTools(string fileName)
		{
			// The final filename can be read by build tools when exported with a project.
			int start = fileName.LastIndexOf(Path.DirectorySeparatorChar) + 1;
			var name = fileName.AsSpan(start);
			if (MayMatchAsciiName(name, "GLOBAL.JSON")
				|| MayMatchAsciiName(name, "NUGET.CONFIG")
				|| MayMatchAsciiName(name, "OMNISHARP.JSON")
				// The dotnet CLI reads this from its current directory and creates the log directory it names.
				|| MayMatchAsciiName(name, "OTEL_DIAGNOSTICS.JSON")
				// Git takes a directory holding HEAD, "objects" and "refs" for a repository and runs
				// commands from the "config" beside it; without HEAD the directory is no repository.
				|| MayMatchAsciiName(name, "HEAD"))
			{
				return true;
			}
			int dot = fileName.LastIndexOf('.');
			if (dot < start)
				return false;
			var extension = fileName.AsSpan(dot);
			if (MayMatchAsciiName(extension, ".PROPS")
				|| MayMatchAsciiName(extension, ".RSP")
				|| MayMatchAsciiName(extension, ".SLN")
				|| MayMatchAsciiName(extension, ".SLNF")
				|| MayMatchAsciiName(extension, ".SLNX")
				|| MayMatchAsciiName(extension, ".TARGETS")
				|| MayMatchAsciiName(extension, ".USER"))
				return true;
			// Project extensions can have arbitrary prefixes, such as "cs" in ".csproj".
			for (int i = dot + 1; i < fileName.Length; i++)
			{
				if (MayMatchAsciiName(fileName.AsSpan(i), "PROJ"))
					return true;
			}
			return false;
		}

		/// <summary>Conservatively compares a path component with an uppercase ASCII name.</summary>
		/// <param name="value">The component characters to compare.</param>
		/// <param name="asciiName">The uppercase ASCII name to match.</param>
		/// <remarks>
		/// Non-ASCII characters are treated as wildcards to account for filesystem case folding,
		/// except for the permanently caseless scripts in <see cref="IsPermanentlyCaseless"/>,
		/// which are compared literally and therefore never match an ASCII name.
		/// </remarks>
		static bool MayMatchAsciiName(ReadOnlySpan<char> value, string asciiName)
		{
			// Non-ASCII characters may be ignored or fold to ASCII on a case-folding file system.
			// Treat each as a wildcard rather than relying on runtime globalization settings.
			int index = 0;
			int nameIndex = 0;
			int wildcardIndex = -1;
			int wildcardNameIndex = 0;
			while (index < value.Length)
			{
				char c = value[index];
				if (c > 0x7f)
				{
					if (IsPermanentlyCaseless(c))
					{
						// A literally compared non-ASCII character cannot match an ASCII name.
						return false;
					}
					wildcardIndex = index++;
					wildcardNameIndex = nameIndex;
				}
				else if (nameIndex < asciiName.Length && char.ToUpperInvariant(c) == asciiName[nameIndex])
				{
					index++;
					nameIndex++;
				}
				else if (wildcardIndex >= 0 && wildcardNameIndex < asciiName.Length)
				{
					// Retry the most recent wildcard with one more ASCII character consumed.
					index = wildcardIndex + 1;
					nameIndex = ++wildcardNameIndex;
				}
				else
				{
					return false;
				}
			}
			// A trailing wildcard can consume the remaining ASCII name.
			return nameIndex == asciiName.Length || (wildcardIndex >= 0 && wildcardIndex == value.Length - 1);
		}

		/// <summary>
		/// Determines whether a character belongs to a script that is caseless in every
		/// Unicode version, so no filesystem case folding can turn it into an ASCII
		/// character. Only the large permanently caseless blocks are listed; cased
		/// scripts and ranges with a compatibility decomposition stay wildcards. So do
		/// the Arabic-Indic digits U+0660 to U+0669, which the best-fit mapping of
		/// Windows code page 1256 converts to the ASCII digits.
		/// </summary>
		/// <param name="c">The character to check.</param>
		static bool IsPermanentlyCaseless(char c)
		{
			return c is (>= '\u0590' and <= '\u05ff') // Hebrew
				or (>= '\u0600' and <= '\u065f') // Arabic, up to the Arabic-Indic digits
				or (>= '\u066a' and <= '\u06ff') // Arabic, after the Arabic-Indic digits
				or (>= '\u0750' and <= '\u077f') // Arabic Supplement
				or (>= '\u08a0' and <= '\u08ff') // Arabic Extended-A
				or (>= '\u0900' and <= '\u097f') // Devanagari
				or (>= '\u0e00' and <= '\u0e7f') // Thai
				or (>= '\u3041' and <= '\u3096') // Hiragana
				or (>= '\u309d' and <= '\u309f') // Hiragana iteration marks
				or (>= '\u30a0' and <= '\u30ff') // Katakana
				or (>= '\u3400' and <= '\u4dbf') // CJK Unified Ideographs Extension A
				or (>= '\u4e00' and <= '\u9fff') // CJK Unified Ideographs
				or (>= '\uac00' and <= '\ud7a3'); // Hangul Syllables
		}

		/// <summary>
		/// Inserts "_<paramref name="suffix"/>" before the extension of an already sanitized path,
		/// trimming the basename if the component would otherwise outgrow what the file system
		/// takes - a name already at the limit is an ordinary thing to find in an assembly, and
		/// the write would throw.
		/// </summary>
		/// <param name="fileName">The sanitized relative path whose final component gets the suffix.</param>
		/// <param name="suffix">The number distinguishing this name from the one it collided with.</param>
		public static string AppendFileNameSuffix(string fileName, int suffix)
		{
			string directory = Path.GetDirectoryName(fileName) ?? string.Empty;
			string marker = "_" + suffix.ToString(CultureInfo.InvariantCulture);
			var extension = Path.GetExtension(fileName).AsSpan();
			// int.MaxValue measures rather than limits: the marker and the extension are kept whole.
			LimitSegment(marker.AsSpan(), int.MaxValue, out int markerUnits);
			LimitSegment(extension, int.MaxValue, out int extensionUnits);
			var name = LimitSegment(Path.GetFileNameWithoutExtension(fileName).AsSpan(),
				maxSegmentLength - markerUnits - extensionUnits, out _);
			return Path.Combine(directory, name.ToString() + marker + extension.ToString());
		}

		/// <summary>Appends an inert extension while keeping the final component within its length limit.</summary>
		/// <param name="fileName">The sanitized relative resource path requiring an inert extension.</param>
		static string AppendInertExtension(string fileName)
		{
			// Every component leaves room for both this extension and a device-name escape.
			return fileName + ".bin";
		}
	}
}
