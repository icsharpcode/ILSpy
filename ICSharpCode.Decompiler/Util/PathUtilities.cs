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
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ICSharpCode.Decompiler.Util
{
	/// <summary>Produces relative, portable filesystem names for decompiled output.</summary>
	public static class PathUtilities
	{
		/// <summary>
		/// The component length limit: UTF-16 code units on Windows or UTF-8 bytes on Unix.
		/// </summary>
		const int maxSegmentLength = 255;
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
		public static string SanitizeFileName(string fileName)
		{
			return CleanUpName(fileName, PathMode.ResourcePath, null);
		}

		/// <summary>Sanitizes a resource path and prevents build tools from reading it implicitly.</summary>
		/// <param name="fileName">The resource path to sanitize for project export.</param>
		public static string SanitizeResourceFileName(string fileName)
		{
			fileName = SanitizeFileName(fileName);
			return IsReadByBuildTools(fileName) ? AppendInertExtension(fileName) : fileName;
		}

		/// <summary>Sanitizes a single directory name.</summary>
		/// <param name="text">The directory name to sanitize, not a path.</param>
		public static string CleanUpDirectoryName(string text)
		{
			return CleanUpName(text, PathMode.DirectoryName, null);
		}

		/// <summary>Converts a namespace into a relative directory path.</summary>
		/// <param name="text">The namespace or path to split into directory components.</param>
		public static string CleanUpPath(string text)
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
			// Traverse the input by spans so path components need no intermediate strings.
			var input = text.AsSpan();
			var result = new StringBuilder(text.Length);
			bool paths = mode is PathMode.ResourcePath or PathMode.NamespacePath;
			bool dotsSeparate = mode == PathMode.NamespacePath;
			int start = 0;
			for (int i = 0; i <= input.Length; i++)
			{
				// The end of the input closes the last component just like a separator.
				// Dots separate namespace components but remain part of filenames.
				bool atEnd = i == input.Length;
				if (!atEnd && !(paths && (input[i] == '/' || input[i] == '\\')) && !(dotsSeparate && input[i] == '.'))
					continue;

				var segment = TrimSegment(input.Slice(start, i - start));
				// A leading namespace dot denotes an empty component; repeated separators are skipped.
				if (dotsSeparate && i == 0 && !atEnd && input[i] == '.')
					AppendSegment(result, "_".AsSpan(), default, false);
				else if (!segment.IsEmpty)
				{
					// Only the last nonempty resource component has a filename extension.
					// A caller-supplied extension applies only to a single filename.
					bool lastFile = mode == PathMode.FileName || (mode == PathMode.ResourcePath && !HasFollowingSegment(input, i + 1));
					AppendFileOrDirectory(result, segment, lastFile, mode == PathMode.FileName ? extension : null);
				}
				start = i + 1;
			}
			// An entirely empty path still needs a usable relative filename.
			if (result.Length == 0)
			{
				AppendFileOrDirectory(result, "_".AsSpan(), mode == PathMode.FileName, extension);
			}
			return result.ToString();
		}

		/// <summary>Determines whether a nonempty path component follows the specified position.</summary>
		/// <param name="input">The complete path being processed.</param>
		/// <param name="start">The character index at which to begin looking for another component.</param>
		static bool HasFollowingSegment(ReadOnlySpan<char> input, int start)
		{
			// Ignore trailing separators and whitespace-only components when locating the final file.
			while (start < input.Length)
			{
				int end = start;
				while (end < input.Length && input[end] != '/' && input[end] != '\\')
					end++;
				if (!TrimSegment(input.Slice(start, end - start)).IsEmpty)
					return true;
				start = end + 1;
			}
			return false;
		}

		/// <summary>Trims leading whitespace and trailing whitespace or dots from a component.</summary>
		/// <param name="segment">The component to trim.</param>
		static ReadOnlySpan<char> TrimSegment(ReadOnlySpan<char> segment)
		{
			// Windows ignores trailing dots and spaces; do not emit empty or traversal components.
			int start = 0, end = segment.Length;
			while (start < end && char.IsWhiteSpace(segment[start]))
				start++;
			while (end > start && (char.IsWhiteSpace(segment[end - 1]) || segment[end - 1] == '.'))
				end--;
			return segment.Slice(start, end - start);
		}

		/// <summary>Identifies a filename extension, if any, and appends the sanitized component.</summary>
		/// <param name="result">The builder receiving the component.</param>
		/// <param name="segment">The trimmed component to sanitize.</param>
		/// <param name="isFile">Whether to identify and preserve a filename extension.</param>
		/// <param name="extension">An optional desired extension; ignored when <paramref name="isFile"/> is false.</param>
		static void AppendFileOrDirectory(StringBuilder result, ReadOnlySpan<char> segment, bool isFile, string? extension)
		{
			// Preserve a final extension by reserving its space before truncating the basename.
			ReadOnlySpan<char> original = segment;
			ReadOnlySpan<char> suffix = default;
			if (isFile)
			{
				if (!string.IsNullOrEmpty(extension))
				{
					// Recognize an existing extension case-insensitively and preserve its casing.
					string normalized = extension![0] == '.' ? extension : "." + extension;
					if (segment.EndsWith(normalized.AsSpan(), StringComparison.OrdinalIgnoreCase))
					{
						suffix = segment.Slice(segment.Length - normalized.Length);
						segment = segment.Slice(0, segment.Length - normalized.Length);
					}
					else
						suffix = normalized.AsSpan();
				}
				else
				{
					// Without a supplied extension, retain the part after the last dot.
					int dot = segment.LastIndexOf('.');
					// Leading dots belong to the basename, not an empty basename's extension.
					if (dot > 0 && segment.Slice(0, dot).TrimEnd('.').Length > 0)
					{
						suffix = segment.Slice(dot);
						segment = segment.Slice(0, dot);
					}
				}
			}
			// An extension longer than a filesystem component must be truncated with its basename.
			if (CountSanitizedUnits(suffix) >= maxSegmentLength && string.IsNullOrEmpty(extension))
			{
				segment = original;
				suffix = default;
			}
			AppendSegment(result, segment, suffix, true);
		}

		/// <summary>Appends a component within its length limit, including its optional extension.</summary>
		/// <param name="result">The builder receiving the component.</param>
		/// <param name="segment">The component basename or directory name.</param>
		/// <param name="suffix">The filename extension, including its leading dot, or an empty span.</param>
		/// <param name="separator">Whether to prepend a directory separator when the builder is not empty.</param>
		static void AppendSegment(StringBuilder result, ReadOnlySpan<char> segment, ReadOnlySpan<char> suffix, bool separator)
		{
			// Measure the sanitized extension to determine the basename's available length.
			// Leave at least one unit for an empty or truncated basename.
			int suffixUnits = Math.Min(CountSanitizedUnits(suffix), maxSegmentLength - 1);
			// Emit separators only between components, keeping the result relative.
			if (separator && result.Length > 0)
				result.Append(Path.DirectorySeparatorChar);
			int segmentStart = result.Length;
			AppendSanitized(result, segment, maxSegmentLength - suffixUnits);
			// Trim trailing dots and whitespace even when truncation ends inside the component.
			TrimOutputEnd(result, segmentStart);
			// Every emitted component needs a usable name, even if its basename was empty.
			if (result.Length == segmentStart)
				result.Append('_');
			AppendSanitized(result, suffix, suffixUnits);
			TrimOutputEnd(result, segmentStart);
			// Reserved device names match before the first dot, including conservative Unicode aliases.
			EscapeReservedFileSystemName(result, segmentStart);
		}

		/// <summary>Counts filesystem units in the sanitized form of <paramref name="text"/>.</summary>
		/// <param name="text">The text to measure after applying character replacement and dot folding.</param>
		static int CountSanitizedUnits(ReadOnlySpan<char> text)
		{
			// Mirror dot folding, replacement and surrogate handling in AppendSanitized,
			// so the extension's reserved space matches what will be written.
			int units = 0;
			bool previousDot = false;
			for (int i = 0; i < text.Length; i++)
			{
				char c = text[i];
				if (c == '.' && previousDot)
					continue;
				previousDot = c == '.';
				if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
				{
					// A supplementary character is represented by two chars, neither of which
					// is accepted by char.IsLetterOrDigit. Replace the pair once.
					units++;
					i++;
				}
				else
					units += CharacterUnits(IsAllowed(c) ? c : '_');
			}
			return units;
		}

		/// <summary>Indicates whether component lengths are measured in UTF-16 code units.</summary>
		static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

		/// <summary>Returns the filesystem length of a non-surrogate character.</summary>
		/// <param name="c">The character to measure.</param>
		static int CharacterUnits(char c)
		{
			// A non-surrogate BMP character takes one UTF-16 unit or up to three UTF-8 bytes.
			return IsWindows || c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
		}

		/// <summary>Determines whether a character is retained in a sanitized component.</summary>
		/// <param name="c">The character to check.</param>
		static bool IsAllowed(char c)
		{
			// Dots are structural; the remaining characters are limited to letters, digits and underscores.
			return char.IsLetterOrDigit(c) || c == '_' || c == '.';
		}

		/// <summary>Appends sanitized characters without exceeding the specified filesystem-unit limit.</summary>
		/// <param name="result">The builder receiving the sanitized characters.</param>
		/// <param name="text">The input characters to sanitize.</param>
		/// <param name="limit">The maximum number of filesystem units to append from <paramref name="text"/>.</param>
		static void AppendSanitized(StringBuilder result, ReadOnlySpan<char> text, int limit)
		{
			// Fold consecutive dots and count the sanitized characters against the filesystem limit.
			int units = 0;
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
					if (units + 1 > limit)
						break;
					result.Append('_');
					i++;
					units++;
				}
				else
				{
					if (!IsAllowed(c))
						c = '_';
					int length = CharacterUnits(c);
					if (units + length > limit)
						break;
					result.Append(c);
					units += length;
				}
			}
		}

		/// <summary>Removes trailing dots and whitespace from the component beginning at <paramref name="start"/>.</summary>
		/// <param name="result">The builder containing the component to trim.</param>
		/// <param name="start">The character index at which the final component begins.</param>
		static void TrimOutputEnd(StringBuilder result, int start)
		{
			// Find the retained length before changing the builder, which may have multiple chunks.
			int end = result.Length;
			while (end > start && (result[end - 1] == '.' || char.IsWhiteSpace(result[end - 1])))
				end--;
			if (end != result.Length)
				result.Length = end;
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
			foreach (string name in reservedNames)
			{
				if (MayMatchAsciiName(result, start, end - start, name))
				{
					// Keep the escape within the component limit, without cutting a surrogate pair.
					// Trim from the basename so an existing extension remains intact.
					while (SegmentLength(result.ToString(start, result.Length - start)) >= maxSegmentLength)
					{
						int remove = end - 1;
						if (remove > start && char.IsLowSurrogate(result[remove]) && char.IsHighSurrogate(result[remove - 1]))
							remove--;
						result.Remove(remove, end - remove);
						end = remove;
					}
					result.Insert(end, '_');
					return;
				}
			}
		}

		/// <summary>Determines whether a relative resource path may be read implicitly by build tools.</summary>
		/// <param name="fileName">The sanitized relative resource path to classify.</param>
		static bool IsReadByBuildTools(string fileName)
		{
			// Only the root directory and final filename affect build-tool pickup.
			// Such resources receive an inert extension when exported with a project.
			var path = new StringBuilder(fileName);
			int firstSeparator = fileName.IndexOf(Path.DirectorySeparatorChar);
			if (firstSeparator > 0 && MayMatchAsciiName(path, 0, firstSeparator, "OBJ"))
				return true;
			int start = fileName.LastIndexOf(Path.DirectorySeparatorChar) + 1;
			int length = fileName.Length - start;
			if (MayMatchAsciiName(path, start, length, "GLOBAL.JSON")
				|| MayMatchAsciiName(path, start, length, "NUGET.CONFIG")
				|| MayMatchAsciiName(path, start, length, "OMNISHARP.JSON"))
			{
				return true;
			}
			int dot = fileName.LastIndexOf('.');
			if (dot < start)
				return false;
			int extensionLength = fileName.Length - dot;
			if (MayMatchAsciiName(path, dot, extensionLength, ".PROPS")
				|| MayMatchAsciiName(path, dot, extensionLength, ".RSP")
				|| MayMatchAsciiName(path, dot, extensionLength, ".SLN")
				|| MayMatchAsciiName(path, dot, extensionLength, ".SLNF")
				|| MayMatchAsciiName(path, dot, extensionLength, ".SLNX")
				|| MayMatchAsciiName(path, dot, extensionLength, ".TARGETS")
				|| MayMatchAsciiName(path, dot, extensionLength, ".USER"))
				return true;
			// Project extensions can have arbitrary prefixes, such as "cs" in ".csproj".
			for (int i = dot + 1; i < fileName.Length; i++)
			{
				if (MayMatchAsciiName(path, i, fileName.Length - i, "PROJ"))
					return true;
			}
			return false;
		}

		/// <summary>Conservatively compares a builder range with an uppercase ASCII name.</summary>
		/// <param name="value">The builder containing the range to compare.</param>
		/// <param name="start">The character index at which the range begins.</param>
		/// <param name="length">The number of characters in the range.</param>
		/// <param name="asciiName">The uppercase ASCII name to match.</param>
		/// <remarks>Non-ASCII characters are treated as wildcards to account for filesystem case folding.</remarks>
		static bool MayMatchAsciiName(StringBuilder value, int start, int length, string asciiName)
		{
			// Non-ASCII characters may be ignored or fold to ASCII on a case-folding file system.
			// Treat each as a wildcard rather than relying on runtime globalization settings.
			int end = start + length;
			int index = start;
			int nameIndex = 0;
			int wildcardIndex = -1;
			int wildcardNameIndex = 0;
			while (index < end)
			{
				char c = value[index];
				if (c > 0x7f)
				{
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
			return nameIndex == asciiName.Length || (wildcardIndex >= 0 && wildcardIndex == end - 1);
		}

		/// <summary>Appends an inert extension while keeping the final component within its length limit.</summary>
		/// <param name="fileName">The sanitized relative resource path requiring an inert extension.</param>
		static string AppendInertExtension(string fileName)
		{
			const string extension = ".bin";
			// Make room for the inert suffix without splitting a surrogate pair.
			int units = SegmentLength(Path.GetFileName(fileName));
			var result = new StringBuilder(fileName);
			while (units + extension.Length > maxSegmentLength)
			{
				int index = result.Length - 1;
				char c = result[index];
				if (char.IsLowSurrogate(c) && index > 0 && char.IsHighSurrogate(result[index - 1]))
				{
					result.Length -= 2;
					units -= IsWindows ? 2 : 4;
				}
				else
				{
					result.Length--;
					units -= CharacterUnits(c);
				}
			}
			return result.Append(extension).ToString();
		}

		/// <summary>Measures a component in UTF-16 code units on Windows or UTF-8 bytes elsewhere.</summary>
		/// <param name="text">The component to measure.</param>
		static int SegmentLength(string text)
		{
			return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? text.Length : Encoding.UTF8.GetByteCount(text);
		}
	}
}
