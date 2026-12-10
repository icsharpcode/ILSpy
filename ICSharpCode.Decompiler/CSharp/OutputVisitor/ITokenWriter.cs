// Copyright (c) 2010-2013 AlphaSierraPapa for the SharpDevelop Team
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

using ICSharpCode.Decompiler.CSharp.Syntax;

#nullable enable

namespace ICSharpCode.Decompiler.CSharp.OutputVisitor
{
	public abstract class TokenWriter
	{
		public abstract void StartNode(AstNode node);
		public abstract void EndNode(AstNode node);

		/// <summary>
		/// Writes an identifier.
		/// </summary>
		public abstract void WriteIdentifier(Identifier identifier);

		/// <summary>
		/// Writes a keyword to the output.
		/// </summary>
		public abstract void WriteKeyword(string keyword);

		/// <summary>
		/// Writes a token to the output.
		/// </summary>
		public abstract void WriteToken(string token);

		/// <summary>
		/// Writes a primitive/literal value
		/// </summary>
		public abstract void WritePrimitiveValue(object? value, LiteralFormat format = LiteralFormat.None);

		public abstract void WritePrimitiveType(string type);

		/// <summary>
		/// Write a piece of text in an interpolated string literal.
		/// </summary>
		public abstract void WriteInterpolatedText(string text);

		public abstract void Space();
		public abstract void Indent();
		public abstract void Unindent();
		public abstract void NewLine();

		public abstract void WriteComment(CommentType commentType, string content);
		public abstract void WritePreProcessorDirective(PreProcessorDirectiveType type, string? argument);

		public static TokenWriter Create(TextWriter writer, string indentation = "\t")
		{
			return new InsertRequiredSpacesDecorator(new TextWriterTokenWriter(writer) { IndentationString = indentation });
		}

		public static TokenWriter CreateWriterThatSetsLocationsInAST(TextWriter writer, string indentation = "\t")
		{
			var target = new TextWriterTokenWriter(writer) { IndentationString = indentation };
			return new InsertRequiredSpacesDecorator(new InsertMissingTokensDecorator(target, target));
		}

		public static TokenWriter InsertRequiredSpaces(TokenWriter writer)
		{
			return new InsertRequiredSpacesDecorator(writer);
		}

		public static TokenWriter WrapInWriterThatSetsLocationsInAST(TokenWriter writer)
		{
			if (!(writer is ILocatable))
				throw new InvalidOperationException("writer does not provide locations!");
			return new InsertMissingTokensDecorator(writer, (ILocatable)writer);
		}
	}

	/// <summary>
	/// Escapes comment text that comes from metadata, so that it cannot end the comment early
	/// and does not carry control characters that a terminal would act on.
	/// </summary>
	public static class CommentUtilities
	{
		/// <summary>
		/// Escapes the line terminators that end a single-line comment (CR, LF, NEL, U+2028, U+2029)
		/// and every other control character except tab.
		/// </summary>
		public static string EscapeSingleLineCommentContent(string content)
		{
			if (!content.Any(c => NeedsEscapeInSingleLineComment(c)))
				return content;

			var escapedContent = new StringBuilder(content.Length);
			foreach (char c in content)
			{
				if (c == '\r')
					escapedContent.Append("\\r");
				else if (c == '\n')
					escapedContent.Append("\\n");
				else if (NeedsEscapeInSingleLineComment(c))
					AppendUnicodeEscape(escapedContent, c);
				else
					escapedContent.Append(c);
			}
			return escapedContent.ToString();
		}

		/// <summary>
		/// Escapes the "*/" delimiter that ends a block comment and every control character
		/// except tab, CR and LF.
		/// </summary>
		public static string EscapeBlockCommentContent(string content)
		{
			if (!content.Any(c => NeedsEscapeInBlockComment(c)) && content.IndexOf("*/", StringComparison.Ordinal) < 0)
				return content;

			var escapedContent = new StringBuilder(content.Length);
			for (int i = 0; i < content.Length; i++)
			{
				if (NeedsEscapeInBlockComment(content[i]))
				{
					AppendUnicodeEscape(escapedContent, content[i]);
				}
				else if (content[i] == '*' && i + 1 < content.Length && content[i + 1] == '/')
				{
					escapedContent.Append("*\\u002f");
					i++;
				}
				else
				{
					escapedContent.Append(content[i]);
				}
			}
			return escapedContent.ToString();
		}

		static bool NeedsEscapeInSingleLineComment(char c)
			=> c is '\u2028' or '\u2029' || (char.IsControl(c) && c != '\t');

		static bool NeedsEscapeInBlockComment(char c)
			=> char.IsControl(c) && c is not ('\t' or '\r' or '\n');

		static void AppendUnicodeEscape(StringBuilder builder, char c)
			=> builder.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
	}

	public interface ILocatable
	{
		TextLocation Location { get; }
		int Length { get; }
	}

	public abstract class DecoratingTokenWriter : TokenWriter
	{
		readonly TokenWriter decoratedWriter;

		protected DecoratingTokenWriter(TokenWriter decoratedWriter)
		{
			if (decoratedWriter == null)
				throw new ArgumentNullException(nameof(decoratedWriter));
			this.decoratedWriter = decoratedWriter;
		}

		public override void StartNode(AstNode node)
		{
			decoratedWriter.StartNode(node);
		}

		public override void EndNode(AstNode node)
		{
			decoratedWriter.EndNode(node);
		}

		public override void WriteIdentifier(Identifier identifier)
		{
			decoratedWriter.WriteIdentifier(identifier);
		}

		public override void WriteKeyword(string keyword)
		{
			decoratedWriter.WriteKeyword(keyword);
		}

		public override void WriteToken(string token)
		{
			decoratedWriter.WriteToken(token);
		}

		public override void WritePrimitiveValue(object? value, LiteralFormat format = LiteralFormat.None)
		{
			decoratedWriter.WritePrimitiveValue(value, format);
		}

		public override void WritePrimitiveType(string type)
		{
			decoratedWriter.WritePrimitiveType(type);
		}

		public override void WriteInterpolatedText(string text)
		{
			decoratedWriter.WriteInterpolatedText(text);
		}

		public override void Space()
		{
			decoratedWriter.Space();
		}

		public override void Indent()
		{
			decoratedWriter.Indent();
		}

		public override void Unindent()
		{
			decoratedWriter.Unindent();
		}

		public override void NewLine()
		{
			decoratedWriter.NewLine();
		}

		public override void WriteComment(CommentType commentType, string content)
		{
			decoratedWriter.WriteComment(commentType, content);
		}

		public override void WritePreProcessorDirective(PreProcessorDirectiveType type, string? argument)
		{
			decoratedWriter.WritePreProcessorDirective(type, argument);
		}
	}
}
