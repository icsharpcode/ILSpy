// Copyright (c) 2026 Christoph Wille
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
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

using ICSharpCode.Decompiler.Documentation;
using ICSharpCode.Decompiler.TypeSystem;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// Resolves the type and member references a user types on the command line (--type and
	/// --member) against the module being worked on.
	/// </summary>
	static class EntityResolver
	{
		/// <summary>
		/// Resolves a member reference supplied on the command line: either an XML
		/// documentation id string ("M:...", "P:...", "F:...", "E:..." or "T:...") or a
		/// metadata token in hexadecimal "0x06000005" form. Documentation id strings use
		/// the same syntax as the compiler-generated documentation files and the UI's
		/// --navigateto option.
		/// <para>
		/// Every member the reference names is reported. A documentation id written without a
		/// parameter list names an overload group, and the short form is what a user reaches
		/// for: spelling out the signature means knowing the overload count beforehand, which
		/// is the thing they came here to find out.
		/// </para>
		/// </summary>
		public static bool TryResolveMembers(IDecompilerTypeSystem typeSystem, string idOrToken, out ImmutableArray<EntityHandle> handles, out string error)
		{
			handles = ImmutableArray<EntityHandle>.Empty;
			error = null;
			string trimmed = idOrToken.Trim();

			if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			{
				if (!int.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int tokenValue))
				{
					error = $"'{trimmed}' is not a valid metadata token; expected a hexadecimal value like 0x06000005.";
					return false;
				}
				var metadata = typeSystem.MainModule.MetadataFile.Metadata;
				var candidate = MetadataTokens.EntityHandle(tokenValue);
				int rowNumber = tokenValue & 0x00ffffff;
				int rowCount = candidate.Kind switch {
					HandleKind.TypeDefinition => metadata.TypeDefinitions.Count,
					HandleKind.FieldDefinition => metadata.FieldDefinitions.Count,
					HandleKind.MethodDefinition => metadata.MethodDefinitions.Count,
					HandleKind.PropertyDefinition => metadata.PropertyDefinitions.Count,
					HandleKind.EventDefinition => metadata.EventDefinitions.Count,
					_ => 0,
				};
				if (rowNumber < 1 || rowNumber > rowCount)
				{
					error = $"Metadata token {trimmed} does not reference a type or member of this module.";
					return false;
				}
				handles = ImmutableArray.Create(candidate);
				return true;
			}

			var mainModule = typeSystem.MainModule.MetadataFile;
			ImmutableArray<EntityHandle> found;
			try
			{
				(_, found) = DocumentationIdSearch.Find(trimmed, new[] { mainModule });
			}
			catch (ReflectionNameParseException ex)
			{
				error = $"'{trimmed}' is not a valid documentation id string: {ex.Message}";
				return false;
			}
			if (found.IsEmpty)
			{
				// "It exists, but not here" is worth saying: naming the assembly it does live in
				// tells the user which one to point at, where a bare not-found leaves them
				// guessing whether they mistyped the id.
				if (ResolveElsewhere(typeSystem, trimmed) is { } elsewhere)
				{
					error = $"Member '{trimmed}' is defined in '{elsewhere.AssemblyName}', not in this module.";
					return false;
				}
				error = $"Member '{trimmed}' was not found in this module. Expected an XML documentation id string (e.g. \"M:System.String.Concat(System.String,System.String)\") or a metadata token (e.g. 0x06000005). The parameter list and generic arities may be left off.";
				return false;
			}
			handles = found;
			return true;
		}

		/// <summary>
		/// The module that defines the given id, when it is not the one being decompiled. Only an
		/// exact id is tried: the loose ladder exists to help someone name a member of the module
		/// in front of them, not to go hunting through its references.
		/// </summary>
		static IModule ResolveElsewhere(IDecompilerTypeSystem typeSystem, string idString)
		{
			try
			{
				var entity = IdStringProvider.FindEntity(idString, new SimpleTypeResolveContext(typeSystem.MainModule));
				if (entity != null && entity.ParentModule != typeSystem.MainModule)
					return entity.ParentModule;
			}
			catch (ReflectionNameParseException)
			{
			}
			return null;
		}

		/// <summary>
		/// Resolves a type name supplied on the command line to a single type definition.
		/// <para>
		/// Matching is a ladder of progressively looser rules, each requiring a unique hit:
		/// the engine's exact reflection-name lookup ("Ns.List`1"); then, against the input
		/// reduced to FullName shape (parsed via the reflection grammar, then arity- and
		/// nesting-separator-stripped), an exact FullName match ("Ns.List", "Ns.A`1+B`2"),
		/// a case-insensitive FullName match, a namespace-less simple-name match ("List"),
		/// and finally a trailing-segment-path match ("Dictionary.KeyCollection").
		/// </para>
		/// The first rule that matches exactly one type wins; a rule matching more than one
		/// stops the ladder and reports the ambiguity (the candidates) rather than guessing;
		/// no match at all yields a not-found message with name suggestions.
		/// </summary>
		public static bool TryResolveType(IDecompilerTypeSystem typeSystem, string typeName, out ITypeDefinition typeDefinition, out string error)
		{
			typeDefinition = null;
			error = null;

			// Exact match on the reflection name. This is the canonical form printed by
			// --list-* (e.g. "Ns.List`1") and the only form that resolves generic types directly.
			var exact = typeSystem.FindType(new FullTypeName(typeName)).GetDefinition();
			if (exact != null)
			{
				typeDefinition = exact;
				return true;
			}

			var allTypes = typeSystem.MainModule.TypeDefinitions.ToList();

			// Reduce whatever spelling the user gave to the shape of ITypeDefinition.FullName
			// ('.'-separated, no `n arity). The grammar parser drops assembly qualification,
			// generic arguments and array/pointer/byref decorations so they cannot leak into the
			// comparison key; if the input is not a well-formed type name we match against it as-is.
			string normalized = TryNormalizeTypeName(typeName, out string parsed) ? parsed : typeName;

			// Arity- and separator-insensitive: "Ns.CachedPsiValue" finds "Ns.CachedPsiValue`1",
			// and any spelling of a nested generic ("Ns.A.B", "Ns.A`1+B`2") finds it.
			if (TrySingleMatch(allTypes, t => t.FullName == normalized, typeName, out typeDefinition, out error))
				return true;
			if (error != null)
				return false;

			// Case-insensitive variant of the same.
			if (TrySingleMatch(allTypes, t => string.Equals(t.FullName, normalized, StringComparison.OrdinalIgnoreCase),
				typeName, out typeDefinition, out error))
				return true;
			if (error != null)
				return false;

			// Simple name only, with the namespace omitted (e.g. "CachedPsiValue").
			if (TrySingleMatch(allTypes, t => string.Equals(t.Name, normalized, StringComparison.OrdinalIgnoreCase),
				typeName, out typeDefinition, out error))
				return true;
			if (error != null)
				return false;

			// Trailing segment path: "Dictionary.KeyCollection" finds
			// "System.Collections.Generic.Dictionary`2+KeyCollection". Matching whole '.'-separated
			// segments keeps "ReadOnlyDictionary.KeyCollection" from being treated as a match.
			string[] suffixSegments = normalized.Split('.');
			if (TrySingleMatch(allTypes, t => IsTrailingSegmentPath(t.FullName, suffixSegments),
				typeName, out typeDefinition, out error))
				return true;
			if (error != null)
				return false;

			error = FormatNotFound(typeName, allTypes);
			return false;
		}

		/// <summary>
		/// Returns true if <paramref name="suffixSegments"/> equals the trailing run of
		/// '.'-separated segments of <paramref name="fullName"/>. The comparison is on whole
		/// segments, so "Dictionary.KeyCollection" matches "...Generic.Dictionary.KeyCollection"
		/// but not "...ObjectModel.ReadOnlyDictionary.KeyCollection".
		/// </summary>
		static bool IsTrailingSegmentPath(string fullName, string[] suffixSegments)
		{
			string[] segments = fullName.Split('.');
			if (suffixSegments.Length > segments.Length)
				return false;
			int offset = segments.Length - suffixSegments.Length;
			for (int i = 0; i < suffixSegments.Length; i++)
			{
				if (!string.Equals(segments[offset + i], suffixSegments[i], StringComparison.Ordinal))
					return false;
			}
			return true;
		}

		/// <summary>
		/// Parses a type name in any reflection-grammar spelling and reduces it to the shape of
		/// <see cref="INamedElement.FullName"/>. Assembly qualification, generic arguments and
		/// array/pointer/byref decorations are dropped by the parser; the remaining arity
		/// suffixes (<c>`n</c>) are then removed and the nested-type separator <c>+</c> is
		/// replaced with <c>.</c>. Returns false when the input is not a well-formed type name.
		/// </summary>
		static bool TryNormalizeTypeName(string typeName, out string normalized)
		{
			normalized = null;
			if (!TypeName.TryParse(typeName, out TypeName parsed))
				return false;

			// Peel decorations down to the underlying type definition: arrays, pointers and
			// byrefs expose an element type, and a constructed generic exposes its open definition.
			while (parsed.IsArray || parsed.IsPointer || parsed.IsByRef)
				parsed = parsed.GetElementType();
			if (parsed.IsConstructedGenericType)
				parsed = parsed.GetGenericTypeDefinition();

			// parsed.FullName is now free of assembly and generic-argument noise; only the arity
			// suffixes and '+' separators still differ from ITypeDefinition.FullName.
			var sb = new System.Text.StringBuilder(parsed.FullName.Length);
			string reflectionName = parsed.FullName;
			int i = 0;
			while (i < reflectionName.Length)
			{
				char c = reflectionName[i];
				if (c == '`')
				{
					i++;
					while (i < reflectionName.Length && char.IsDigit(reflectionName[i]))
						i++;
				}
				else
				{
					sb.Append(c == '+' ? '.' : c);
					i++;
				}
			}
			normalized = sb.ToString();
			return true;
		}

		/// <summary>
		/// Selects the single type definition matching <paramref name="predicate"/>. Sets
		/// <paramref name="error"/> when the predicate matches more than one type so the caller
		/// can report the ambiguity instead of silently picking one.
		/// </summary>
		static bool TrySingleMatch(IReadOnlyList<ITypeDefinition> allTypes, Func<ITypeDefinition, bool> predicate, string typeName, out ITypeDefinition typeDefinition, out string error)
		{
			typeDefinition = null;
			error = null;
			var matches = allTypes.Where(predicate).ToList();
			if (matches.Count == 1)
			{
				typeDefinition = matches[0];
				return true;
			}
			if (matches.Count > 1)
			{
				error = $"The type name '{typeName}' is ambiguous between:{Environment.NewLine}"
					+ string.Join(Environment.NewLine, matches.Select(t => "    " + t.FullTypeName.ReflectionName))
					+ $"{Environment.NewLine}Specify the full reflection name (including the `n generic-arity suffix).";
			}
			return false;
		}

		static string FormatNotFound(string typeName, IReadOnlyList<ITypeDefinition> allTypes)
		{
			var message = $"Could not find a type named '{typeName}'.";

			// Suggest types whose name contains the requested simple name (case-insensitive).
			int lastDot = typeName.LastIndexOf('.');
			string simpleName = lastDot >= 0 ? typeName.Substring(lastDot + 1) : typeName;
			int backtick = simpleName.IndexOf('`');
			if (backtick >= 0)
				simpleName = simpleName.Substring(0, backtick);

			// Prefer types whose simple name contains the requested name; if a typo means
			// nothing contains it, fall back to a subsequence match (the requested letters
			// appearing in order), which still catches names with a dropped character.
			var suggestions = SelectSuggestions(allTypes,
				t => t.Name.IndexOf(simpleName, StringComparison.OrdinalIgnoreCase) >= 0);
			if (suggestions.Count == 0)
				suggestions = SelectSuggestions(allTypes, t => IsSubsequence(simpleName, t.Name));

			if (suggestions.Count > 0)
			{
				message += $"{Environment.NewLine}Did you mean one of the following?{Environment.NewLine}"
					+ string.Join(Environment.NewLine, suggestions.Select(n => "    " + n));
			}
			return message;
		}

		static List<string> SelectSuggestions(IReadOnlyList<ITypeDefinition> allTypes, Func<ITypeDefinition, bool> predicate)
		{
			return allTypes
				.Where(predicate)
				.Select(t => t.FullTypeName.ReflectionName)
				.Distinct()
				.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
				.Take(10)
				.ToList();
		}

		/// <summary>
		/// Returns true if every character of <paramref name="value"/> appears in
		/// <paramref name="text"/> in order (case-insensitively), allowing gaps.
		/// </summary>
		static bool IsSubsequence(string value, string text)
		{
			int i = 0;
			foreach (char c in text)
			{
				if (i < value.Length && char.ToUpperInvariant(c) == char.ToUpperInvariant(value[i]))
					i++;
			}
			return i == value.Length;
		}
	}
}
