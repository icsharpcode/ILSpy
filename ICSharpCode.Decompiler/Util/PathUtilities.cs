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
			fileName = SanitizeRelativePath(fileName);
			int separator = fileName.IndexOf(Path.DirectorySeparatorChar);
			if (separator > 0)
			{
				// The root obj directory is itself read by build tools, so escape it
				// rather than only changing the name of the file inside it.
				var path = new StringBuilder(fileName);
				if (MayMatchAsciiName(path, 0, separator, "OBJ"))
				{
					path.Insert(separator, ".bin");
					fileName = path.ToString();
				}
			}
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
					if (dot > 0)
					{
						suffix = segment.Slice(dot);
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
			AppendSegment(result, segment, suffix, true);
		}

		/// <summary>Appends a component within its length limit, including its optional extension.</summary>
		/// <param name="result">The builder receiving the component.</param>
		/// <param name="segment">The component basename or directory name.</param>
		/// <param name="suffix">The filename extension, including its leading dot, or an empty span.</param>
		/// <param name="separator">Whether to prepend a directory separator when the builder is not empty.</param>
		static void AppendSegment(StringBuilder result, ReadOnlySpan<char> segment, ReadOnlySpan<char> suffix, bool separator)
		{
			// Truncate the original text before sanitizing it. Leave room for a basename,
			// the reserved-name underscore, and a possible inert extension.
			int available = maxSegmentLength - escapeLength;
			suffix = LimitSegment(suffix, available - 1, out int suffixUnits);
			int suffixEnd = suffix.Length;
			while (suffixEnd > 0 && (suffix[suffixEnd - 1] == '.' || char.IsWhiteSpace(suffix[suffixEnd - 1])))
				suffixEnd--;
			if (suffixEnd == 0)
				suffix = default;
			else
				suffix = suffix.Slice(0, suffixEnd);
			segment = TrimSegment(LimitSegment(segment, available - suffixUnits, out _));
			// Emit separators only between components, keeping the result relative.
			if (separator && result.Length > 0)
				result.Append(Path.DirectorySeparatorChar);
			int segmentStart = result.Length;
			AppendSanitized(result, segment);
			// Every emitted component needs a usable name, even if its basename was empty.
			if (result.Length == segmentStart)
				result.Append('_');
			AppendSanitized(result, suffix);
			// Reserved device names match before the first dot, including conservative Unicode aliases.
			EscapeReservedFileSystemName(result, segmentStart);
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

		/// <summary>Indicates whether component lengths are measured in UTF-16 code units.</summary>
		static readonly bool IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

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

		/// <summary>Appends sanitized characters from an already limited component.</summary>
		/// <param name="result">The builder receiving the sanitized characters.</param>
		/// <param name="text">The input characters to sanitize.</param>
		static void AppendSanitized(StringBuilder result, ReadOnlySpan<char> text)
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
					if (!IsAllowed(c))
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
			foreach (string name in reservedNames)
			{
				if (MayMatchAsciiName(result, start, end - start, name))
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
			var path = new StringBuilder(fileName);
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

		/// <summary>
		/// Inserts "_<paramref name="suffix"/>" before the extension of an already sanitized path,
		/// trimming the basename if the component would otherwise outgrow what the file system
		/// takes - a name already at the limit is an ordinary thing to find in an assembly, and
		/// the write would throw.
		/// </summary>
		/// <param name="fileName">The sanitized relative path whose final component gets the suffix.</param>
		/// <param name="suffix">The number distinguishing this name from the one it collided with.</param>
		internal static string AppendFileNameSuffix(string fileName, int suffix)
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
