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
using System.Globalization;
using System.Text;

#nullable enable

using ICSharpCode.Decompiler.Util;

namespace ICSharpCode.Decompiler.CSharp.ProjectDecompiler
{
	/// <summary>
	/// Quotes text that goes into a generated project file so MSBuild reads it back as the literal
	/// it was, and not as syntax.
	/// </summary>
	/// <remarks>
	/// An exported project carries a lot of text the decompiled assembly chose: resource names in
	/// LogicalName metadata, the assembly name, the names of referenced assemblies. MSBuild expands
	/// property references, item references and property functions inside attribute and element
	/// values, so an assembly whose resource is named
	/// "$([System.IO.File]::ReadAllText('/etc/passwd'))" gets that evaluated the moment the exported
	/// project is opened or built. Assemblies get decompiled precisely because nobody trusts them,
	/// so none of their text may reach MSBuild unquoted.
	/// <para>
	/// The escape form is MSBuild's own: a percent sign and the character's two hex digits, which
	/// MSBuild resolves back to the character before anything else looks at the value. Quoting text
	/// that has nothing to quote returns it unchanged, so this is safe to apply to any value that is
	/// not meant to be MSBuild syntax.
	/// </para>
	/// </remarks>
	static class MSBuildEscaping
	{
		/// <summary>
		/// The characters MSBuild treats as syntax, matching the set its own escaping uses.
		/// </summary>
		static readonly char[] specialCharacters = { '%', '*', '?', '@', '$', '(', ')', ';', '\'' };

		public static string Escape(string? value)
		{
			if (string.IsNullOrEmpty(value))
				return string.Empty;
			if (value!.IndexOfAny(specialCharacters) < 0)
				return value;
			StringBuilder b = new StringBuilder(value.Length + 8);
			foreach (char c in value)
			{
				// '%' is in the set, so escaping in one pass cannot produce a sequence that gets
				// unescaped twice.
				if (Array.IndexOf(specialCharacters, c) >= 0)
					b.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
				else
					b.Append(c);
			}
			return b.ToString();
		}

		/// <summary>
		/// Cleans assembly names before escaping them for a project file. Assembly names cannot contain
		/// directory or volume separators; leaving one in Reference Include would make MSBuild probe a
		/// file outside the exported project.
		/// </summary>
		public static string EscapeAssemblyName(string name)
		{
			return Escape(PathUtilities.CleanUpFileName(name, extension: null));
		}

		/// <summary>
		/// Escapes the value of item metadata. Build tasks pass metadata on to tool command lines:
		/// the Csc task appends LogicalName to "/resource:". MSBuild quotes such a value, but not
		/// correctly for all of them, and the rest of a value that ends its argument early becomes
		/// compiler options of the decompiled assembly's choosing, "/analyzer:" among them. No
		/// project file escape helps, as MSBuild resolves them before the task sees the value, so
		/// the value itself changes, and only where the quoting fails:
		/// <list type="bullet">
		/// <item>The compiler reads 2n+1 backslashes before a double quote as n backslashes and a
		/// literal quote, and 2n as n backslashes and the end of the argument. MSBuild writes n+2
		/// for a run of n, which is right for a single backslash only, so a run of n is written as
		/// 2n-1. The double quote itself stays.</item>
		/// <item>A trailing backslash becomes '_'. On Unix, ToolTask turns every backslash MSBuild
		/// writes there into a slash, except the last, which then escapes the closing quote.</item>
		/// <item>A line break becomes '_'. The compiler splits a response file into lines before
		/// it looks at quotes.</item>
		/// </list>
		/// Other characters below U+0020 are escaped, because most of them are not valid in XML.
		/// </summary>
		public static string EscapeItemMetadata(string? value)
		{
			string escaped = Escape(value);
			StringBuilder b = new StringBuilder(escaped.Length + 8);
			int backslashes = 0;
			for (int i = 0; i < escaped.Length; i++)
			{
				char c = escaped[i];
				if (c == '"' && backslashes > 0)
					b.Append('\\', backslashes - 1);
				backslashes = c == '\\' ? backslashes + 1 : 0;
				if (c is '\r' or '\n' || (c == '\\' && i == escaped.Length - 1))
					b.Append('_');
				else if (c < ' ')
					b.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
				else
					b.Append(c);
			}
			return b.ToString();
		}

		/// <summary>
		/// Escapes the path of a referenced assembly for HintPath metadata, or returns null if no
		/// HintPath can be written for it. The Csc task appends HintPath to "/reference:", so what
		/// <see cref="EscapeItemMetadata"/> guards against applies here as well, but the path names
		/// an existing file and changing a character would name a different one. A line break ends
		/// the argument. .NET Framework, which MSBuild runs on inside Visual Studio, throws on a
		/// path that holds a double quote, an angle bracket, a vertical bar or a control character,
		/// and that fails the build where a missing file only leaves the reference unresolved.
		/// </summary>
		public static string? EscapeHintPath(string path)
		{
			foreach (char c in path)
			{
				if (c is '"' or '<' or '>' or '|' || char.IsControl(c))
					return null;
			}
			return Escape(path);
		}

		public static string Unescape(string value)
		{
			if (value.IndexOf('%') < 0)
				return value;

			StringBuilder b = new StringBuilder(value.Length);
			for (int i = 0; i < value.Length; i++)
			{
				if (value[i] == '%' && i + 2 < value.Length
					&& TryParseHexByte(value[i + 1], value[i + 2], out int c))
				{
					b.Append((char)c);
					i += 2;
				}
				else
				{
					b.Append(value[i]);
				}
			}
			return b.ToString();
		}

		static bool TryParseHexByte(char high, char low, out int value)
		{
			int highValue = HexValue(high);
			int lowValue = HexValue(low);
			if (highValue < 0 || lowValue < 0)
			{
				value = 0;
				return false;
			}
			value = (highValue << 4) | lowValue;
			return true;
		}

		static int HexValue(char c)
		{
			if (c is >= '0' and <= '9')
				return c - '0';
			if (c is >= 'A' and <= 'F')
				return c - 'A' + 10;
			if (c is >= 'a' and <= 'f')
				return c - 'a' + 10;
			return -1;
		}
	}
}
