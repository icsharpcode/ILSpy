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
using System.Linq;
using System.Text;

namespace ICSharpCode.ILSpyX.Util
{
	/// <summary>
	/// Escapes the characters a terminal interprets (Unicode category Cc: C0, DEL and C1) as \uXXXX,
	/// so that names read from an input file are shown instead of acting on the terminal.
	/// </summary>
	public static class ControlCharEscaping
	{
		public static string EscapeControlCharsIfNeeded(string value, bool escape)
		{
			return escape ? EscapeControlChars(value) : value;
		}

		public static string EscapeControlChars(string value)
		{
			if (!value.Any(char.IsControl))
				return value;

			var result = new StringBuilder(value.Length);
			foreach (char c in value)
			{
				if (char.IsControl(c))
					result.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
				else
					result.Append(c);
			}
			return result.ToString();
		}

		/// <summary>
		/// Wraps a writer so that every control character written through it is escaped, except the
		/// line terminators written by <see cref="TextWriter.WriteLine()"/> and <see cref="TextWriter.WriteLine(string)"/>.
		/// Other WriteLine overloads write their line terminator escaped.
		/// </summary>
		internal sealed class Writer(TextWriter inner) : TextWriter(inner.FormatProvider)
		{
			public override Encoding Encoding => inner.Encoding;

			public override void Write(char value)
			{
				if (char.IsControl(value))
					inner.Write(EscapeControlChars(value.ToString()));
				else
					inner.Write(value);
			}

			public override void Write(string? value)
			{
				if (value != null)
					inner.Write(EscapeControlChars(value));
			}

			public override void WriteLine() => inner.WriteLine();

			public override void WriteLine(string? value)
			{
				Write(value);
				inner.WriteLine();
			}
		}
	}
}
