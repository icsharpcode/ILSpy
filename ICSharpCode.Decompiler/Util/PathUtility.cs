// Copyright (c) 2026 Siegfried Pammer
// Copyright (c) 2016 Daniel Grunwald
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
	/// <summary>
	/// Produces file system names from metadata and resource names.
	/// </summary>
	public static class PathUtility
	{
		/// <summary>
		/// Maximum file system name segment length used when generating file names.
		/// </summary>
		public const int MaxSegmentLength = 255;

		static bool IsReadByBuildTools(string fileName)
		{
			string[] segments = fileName.Split(Path.DirectorySeparatorChar);
			if (segments.Length > 1 && segments[0].TrimEnd('.').Equals("obj", StringComparison.OrdinalIgnoreCase))
				return true;
			string name = segments[segments.Length - 1].TrimEnd('.');
			if (name.Equals("global.json", StringComparison.OrdinalIgnoreCase)
				|| name.Equals("nuget.config", StringComparison.OrdinalIgnoreCase)
				|| name.Equals("omnisharp.json", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			string extension = Path.GetExtension(name);
			return extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
				|| extension.Equals(".rsp", StringComparison.OrdinalIgnoreCase)
				|| extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
				|| extension.Equals(".slnf", StringComparison.OrdinalIgnoreCase)
				|| extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
				|| extension.Equals(".targets", StringComparison.OrdinalIgnoreCase)
				|| extension.Equals(".user", StringComparison.OrdinalIgnoreCase)
				|| extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase);
		}

		static string AppendInertExtension(string fileName)
		{
			const string extension = ".bin";
			int overflow = SegmentLength(Path.GetFileName(fileName)) + SegmentLength(extension) - MaxSegmentLength;
			if (overflow > 0)
				fileName = fileName.Substring(0, fileName.Length - overflow);
			return fileName + extension;
		}

		/// <summary>
		/// Inserts "_<paramref name="suffix"/>" before the extension, trimming the name if the segment
		/// would otherwise outgrow what the file system takes - a name already at the limit is an
		/// ordinary thing to find in an assembly, and the write would throw.
		/// </summary>
		internal static string AppendFileNameSuffix(string fileName, int suffix)
		{
			string directory = Path.GetDirectoryName(fileName) ?? string.Empty;
			string name = Path.GetFileNameWithoutExtension(fileName);
			string extension = Path.GetExtension(fileName);
			string marker = "_" + suffix.ToString(CultureInfo.InvariantCulture);
			// Trimming whole characters removes at least as many bytes as it has to, so measuring the
			// overflow the way CleanUpName measures a segment cannot leave the result over the limit.
			int overflow = SegmentLength(name) + SegmentLength(marker) + SegmentLength(extension) - MaxSegmentLength;
			if (overflow > 0)
				name = name.Substring(0, Math.Max(0, name.Length - overflow));
			return Path.Combine(directory, name + marker + extension);
		}

		static int SegmentLength(string text)
		{
			return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? text.Length : Encoding.UTF8.GetByteCount(text);
		}

		/// <summary>
		/// Cleans up a node name for use as a file name.
		/// </summary>
		public static string CleanUpFileName(string text, string? extension)
		{
			if (string.IsNullOrEmpty(extension) || extension.StartsWith(".", StringComparison.Ordinal))
				text = $"{text}{extension}";
			else
				text = $"{text}.{extension}";

			return CleanUpName(text, separateAtDots: false, treatAsFileName: !string.IsNullOrEmpty(extension), treatAsPath: false);
		}

		/// <summary>
		/// Cleans up a file name and appends a suffix without exceeding the segment length limit.
		/// </summary>
		public static string CleanUpFileNameWithSuffix(string text, string suffix)
		{
			if (SegmentLength(suffix) > MaxSegmentLength)
				throw new ArgumentException("The suffix exceeds the maximum segment length.", nameof(suffix));

			string name = CleanUpFileName(text, null);
			int overflow = SegmentLength(name) + SegmentLength(suffix) - MaxSegmentLength;
			if (overflow > 0)
			{
				// Removing a UTF-16 code unit removes at least one UTF-8 byte.
				int length = Math.Max(0, name.Length - overflow);
				if (length > 0 && char.IsHighSurrogate(name[length - 1]))
					length--;
				name = name.Substring(0, length);
			}
			return name + suffix;
		}

		public static string SanitizeFileName(string fileName)
		{
			fileName = CleanUpName(fileName, separateAtDots: false, treatAsFileName: true, treatAsPath: true);
			return IsReadByBuildTools(fileName) ? AppendInertExtension(fileName) : fileName;
		}

		/// <summary>
		/// Cleans up a node name for use as a file system name. If <paramref name="separateAtDots"/> is active,
		/// dots are seen as segment separators. Each segment is limited to MaxSegmentLength characters.
		/// If <paramref name="treatAsFileName"/> is active, we check for file a extension and try to preserve it,
		/// if it's valid.
		/// </summary>
		static string CleanUpName(string text, bool separateAtDots, bool treatAsFileName, bool treatAsPath)
		{
			// Normalize compatibility characters before checking names that filesystems may treat as equivalent.
			text = text.Normalize(NormalizationForm.FormKC);
			string? extension = null;
			int currentSegmentLength = 0;
			// Extract extension from the end of the name, if valid
			if (treatAsFileName)
			{
				// Check if input is a file name, i.e., has a valid extension
				// If yes, preserve extension and append it at the end.
				// But only, if the extension length does not exceed MaxSegmentLength,
				// if that's the case we just give up and treat the extension no different
				// from the file name.
				int lastDot = text.LastIndexOf('.');
				if (lastDot >= 0 && text.Length - lastDot < MaxSegmentLength)
				{
					string originalText = text;
					extension = text.Substring(lastDot);
					text = text.Remove(lastDot);
					foreach (var c in extension)
					{
						if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.'))
						{
							// extension contains an invalid character, therefore cannot be a valid extension.
							extension = null;
							text = originalText;
							break;
						}
					}
				}
			}
			// Remove anything that could be confused with a rooted path.
			int pos = text.IndexOf(':');
			if (pos > 0)
				text = text.Substring(0, pos);
			text = text.Trim();
			// Remove generics
			pos = text.IndexOf('`');
			if (pos > 0)
			{
				text = text.Substring(0, pos).Trim();
			}
			// Whitelist allowed characters, replace everything else:
			StringBuilder b = new StringBuilder(text.Length + (extension?.Length ?? 0));
			bool countBytes = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
			int segmentStart = 0;
			int baseNameEnd = -1;
			foreach (var c in text)
			{
				if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
				{
					unsafe
					{
						currentSegmentLength += countBytes ? Encoding.UTF8.GetByteCount(&c, 1) : 1;
					}
					// if the current segment exceeds MaxSegmentLength characters,
					// skip until the end of the segment.
					if (currentSegmentLength <= MaxSegmentLength)
						b.Append(c);
				}
				else if (c == '.' && b.Length > 0 && b[^1] != '.')
				{
					currentSegmentLength++;
					if (separateAtDots)
					{
						// The dot ends the current segment.
						EscapeReservedFileSystemName(b, segmentStart, baseNameEnd);
						b.Append('.');
						segmentStart = b.Length;
						baseNameEnd = -1;
						// Reset length at end of segment.
						currentSegmentLength = 0;
					}
					else if (currentSegmentLength <= MaxSegmentLength)
					{
						// The first dot ends the segment's base name, the part Windows
						// device-name parsing looks at.
						if (baseNameEnd < 0)
							baseNameEnd = b.Length;
						b.Append('.'); // allow dot, but never two in a row
					}
				}
				else if (treatAsPath && (c is '/' or '\\') && currentSegmentLength > 0)
				{
					// if we treat this as a file name, we've started a new segment
					EscapeReservedFileSystemName(b, segmentStart, baseNameEnd);
					b.Append(Path.DirectorySeparatorChar);
					segmentStart = b.Length;
					baseNameEnd = -1;
					currentSegmentLength = 0;
				}
				else
				{
					if (char.IsHighSurrogate(c))
					{
						// only add one replacement character for surrogate pairs
						continue;
					}

					currentSegmentLength++;
					// if the current segment exceeds MaxSegmentLength characters,
					// skip until the end of the segment.
					if (currentSegmentLength <= MaxSegmentLength)
						b.Append('-');
				}
			}
			if (b.Length == 0)
				b.Append('-');
			EscapeReservedFileSystemName(b, segmentStart, baseNameEnd);
			string name = b.ToString();
			if (extension != null)
			{
				// make sure that adding the extension to the filename
				// does not exceed MaxSegmentLength.
				// trim the name, if necessary.
				if (name.Length + extension.Length > MaxSegmentLength)
					name = name.Remove(name.Length - extension.Length);
				name += extension;
			}

			if (name == ".")
				return "_";
			else
				return name;
		}

		/// <summary>
		/// Cleans up a node name for use as a directory name.
		/// </summary>
		public static string CleanUpDirectoryName(string text)
		{
			return CleanUpName(text, separateAtDots: false, treatAsFileName: false, treatAsPath: false);
		}

		public static string CleanUpPath(string text)
		{
			return CleanUpName(text, separateAtDots: true, treatAsFileName: false, treatAsPath: true)
				.Replace('.', Path.DirectorySeparatorChar);
		}

		/// <summary>
		/// Appends an underscore to the segment [<paramref name="segmentStart"/>..) of
		/// <paramref name="b"/> if its base name (the part before <paramref name="baseNameEnd"/>,
		/// or the whole segment when there was no dot) is a reserved Windows device name
		/// (CON, PRN, AUX, NUL, COM1-9, LPT1-9): "con" becomes "con_" and "con.txt" becomes
		/// "con_.txt". Windows device-name parsing ignores everything after the first dot, so the
		/// underscore must be inserted before it, not appended at the end.
		/// </summary>
		static void EscapeReservedFileSystemName(StringBuilder b, int segmentStart, int baseNameEnd)
		{
			if (baseNameEnd < 0)
				baseNameEnd = b.Length;
			int baseNameLength = baseNameEnd - segmentStart;
			// All reserved names are 3 or 4 characters long; checking the length first avoids
			// allocating a substring for segments that cannot be reserved anyway.
			if (baseNameLength is 3 or 4 && IsReservedFileSystemName(b.ToString(segmentStart, baseNameLength)))
				b.Insert(baseNameEnd, '_');
		}

		static bool IsReservedFileSystemName(string name)
		{
			switch (name.ToUpperInvariant())
			{
				case "AUX":
				case "COM1":
				case "COM2":
				case "COM3":
				case "COM4":
				case "COM5":
				case "COM6":
				case "COM7":
				case "COM8":
				case "COM9":
				case "CON":
				case "LPT1":
				case "LPT2":
				case "LPT3":
				case "LPT4":
				case "LPT5":
				case "LPT6":
				case "LPT7":
				case "LPT8":
				case "LPT9":
				case "NUL":
				case "PRN":
					return true;
				default:
					return false;
			}
		}

	}
}
