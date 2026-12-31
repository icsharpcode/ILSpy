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
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.Extensions.FileSystemGlobbing;

namespace ICSharpCode.ILSpyX.FileLoaders
{
	/// <summary>
	/// A wildcard pattern that <see cref="InputPathExpander"/> refused to expand.
	/// </summary>
	/// <param name="Pattern">The pattern, as typed or as an absolute path.</param>
	/// <param name="Reason">Why nothing was enumerated for it; a sentence fragment in English.</param>
	public sealed record RejectedInputPattern(string Pattern, string Reason);

	/// <summary>
	/// The result of <see cref="InputPathExpander.Expand(IEnumerable{string}, string, int, int)"/>.
	/// </summary>
	/// <param name="Files">
	/// The input files as absolute paths without duplicates: arguments without a wildcard as they
	/// are, existing or not, and the files matched by each pattern. Arguments keep their
	/// order, the matches of one pattern are sorted ordinally.
	/// </param>
	/// <param name="Unmatched">The patterns, as absolute paths, that matched no file.</param>
	/// <param name="Rejected">The patterns that were not expanded; none of their files are in <paramref name="Files"/>.</param>
	public sealed record InputExpansion(
		IReadOnlyList<string> Files,
		IReadOnlyList<string> Unmatched,
		IReadOnlyList<RejectedInputPattern> Rejected);

	/// <summary>
	/// Expands wildcard patterns in the input file arguments of a command line, for the programs
	/// whose shell does not do it for them.
	/// </summary>
	public static class InputPathExpander
	{
		static readonly char[] wildcards = ['*', '?'];
		static readonly char[] patternSeparators = ['/', '\\'];
		static readonly char[] rootSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, Path.VolumeSeparatorChar];

		/// <summary>
		/// The extensions, with their leading dot, of the files that a pattern matches when it does
		/// not spell out an extension itself. The file loaders recognize a file by its content, so
		/// this list is what keeps "bin\*" from picking up every .pdb, .xml and .json next to the
		/// assemblies.
		/// </summary>
		public static IReadOnlyList<string> LoadableExtensions { get; } = [".dll", ".exe", ".winmd", ".wasm", ".nupkg"];

		/// <summary>
		/// Whether the extension of <paramref name="path"/> is one of <see cref="LoadableExtensions"/>,
		/// ignoring case.
		/// </summary>
		public static bool IsLoadableFile(string path)
		{
			return LoadableExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
		}

		/// <summary>
		/// Resolves the input file arguments of a command line against <paramref name="baseDirectory"/>
		/// and expands the ones that contain a wildcard.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The wildcards are '*' (any characters within one path segment), '?' (one character) and
		/// a "**" segment (any number of directories). '[' and ']' are ordinary characters. Matching
		/// is case-sensitive on Linux only.
		/// </para>
		/// <para>
		/// An argument without a wildcard, and one that names an existing file, is never expanded
		/// or filtered. A pattern whose last segment ends with an extension without a wildcard, such
		/// as "*.pdb", matches files with that extension; any other pattern, such as "*" or "*.*",
		/// only matches files with one of the <see cref="LoadableExtensions"/>.
		/// Below the part of the path that precedes the first wildcard, the search does not enter
		/// hidden directories (the Hidden attribute, or a name starting with '.'), symbolic links,
		/// junctions or other reparse points.
		/// </para>
		/// <para>
		/// A pattern is rejected, and nothing is enumerated for it, when it has a ".." segment after
		/// its first wildcard, when it is a UNC or device path or on a network drive, and when it
		/// exceeds <paramref name="maxMatches"/> or <paramref name="maxVisitedEntries"/>. The result
		/// of a pattern is never truncated.
		/// </para>
		/// </remarks>
		/// <param name="args">The positional input file arguments. Option values must not be passed.</param>
		/// <param name="baseDirectory">The fully qualified directory that relative arguments are resolved against.</param>
		/// <param name="maxMatches">The number of files one pattern may match.</param>
		/// <param name="maxVisitedEntries">The number of files and directories that may be looked at for one pattern.</param>
		public static InputExpansion Expand(IEnumerable<string> args, string baseDirectory,
			int maxMatches = 1000, int maxVisitedEntries = 100_000)
		{
			return Expand(args, baseDirectory, maxMatches, maxVisitedEntries, new InputFileSystem());
		}

		internal static InputExpansion Expand(IEnumerable<string> args, string baseDirectory,
			int maxMatches, int maxVisitedEntries, InputFileSystem fileSystem)
		{
			var files = new List<string>();
			var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			var unmatched = new List<string>();
			var rejected = new List<RejectedInputPattern>();

			foreach (string arg in args)
			{
				int wildcard = IndexOfWildcard(arg);
				if (wildcard < 0)
				{
					// Something that is not a path at all stays what it is, for the caller to report.
					Add(string.IsNullOrWhiteSpace(arg) ? arg : TryGetFullPath(arg, baseDirectory) ?? arg);
					continue;
				}

				// Only the directories in front of the first wildcard are a location. Everything
				// from the segment with the wildcard on is the pattern, where both separators
				// separate on every platform.
				int rootLength = arg.LastIndexOfAny(rootSeparators, wildcard) + 1;
				string[] segments = arg[rootLength..].Split(patternSeparators, StringSplitOptions.RemoveEmptyEntries)
					.Where(segment => segment != ".").ToArray();
				if (segments.Contains(".."))
				{
					rejected.Add(new(arg, "'..' is not allowed after a wildcard"));
					continue;
				}

				// Everything up to the drive lookup looks at the string only: asking the file system
				// about a remote path is what opens the connection.
				const string networkReason = "wildcards are not expanded on network or device paths";
				if (IsNetworkOrDevicePath(arg) || (!Path.IsPathRooted(arg) && IsNetworkOrDevicePath(baseDirectory)))
				{
					rejected.Add(new(arg, networkReason));
					continue;
				}
				string? full = TryGetFullPath(arg, baseDirectory);
				string? root = TryGetFullPath(rootLength == 0 ? "." : arg[..rootLength], baseDirectory);
				if (full == null || root == null)
				{
					rejected.Add(new(arg, "it is not a valid path"));
					continue;
				}
				if (IsNetworkOrDevicePath(full)
					|| (OperatingSystem.IsWindows() && Path.GetPathRoot(full) is { Length: > 0 } driveRoot && fileSystem.IsNetworkDrive(driveRoot)))
				{
					rejected.Add(new(full, networkReason));
					continue;
				}

				// '*' and '?' are legal in a file name outside of Windows.
				if (fileSystem.FileExists(full))
				{
					Add(full);
					continue;
				}

				var budget = new StrongBox<int>(maxVisitedEntries);
				var unreadable = new StrongBox<int>();
				var matches = Match(root, segments, fileSystem, budget, unreadable);

				if (budget.Value < 0)
				{
					// A directory that fails on every entry runs into the cap as well; the count
					// tells that case from a tree that is too large.
					rejected.Add(new(full, $"more than {maxVisitedEntries} files and directories would have to be searched"
						+ (unreadable.Value > 0 ? $", and {unreadable.Value} of them could not be read" : "")));
				}
				else if (matches.Count > maxMatches)
					rejected.Add(new(full, $"it matches more than {maxMatches} files"));
				else if (matches.Count == 0)
					unmatched.Add(full);
				else
					matches.ForEach(Add);
			}

			return new InputExpansion(files, unmatched, rejected);

			void Add(string file)
			{
				if (seen.Add(file))
					files.Add(file);
			}
		}

		/// <summary>
		/// The files below <paramref name="root"/> that the pattern matches, sorted.
		/// A method of its own, so that a command line without a pattern does not load the
		/// matcher's assembly.
		/// </summary>
		/// <param name="remainingEntries">See <see cref="BoundedDirectoryInfo"/>.</param>
		/// <param name="unreadableEntries">See <see cref="BoundedDirectoryInfo"/>.</param>
		static List<string> Match(string root, string[] segments, InputFileSystem fileSystem, StrongBox<int> remainingEntries,
			StrongBox<int> unreadableEntries)
		{
			bool ignoreCase = !OperatingSystem.IsLinux();
			var matcher = new Matcher(ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
			// The matcher has no '?'. It gets a '*' in its place, which finds a superset, and
			// the exact expression then filters what it found.
			matcher.AddInclude(string.Join('/', segments.Select(segment => Regex.Replace(segment, @"[*?]*\?[*?]*", "*"))));
			Regex? exact = segments.Any(segment => segment.Contains('?')) ? ToRegex(segments, ignoreCase) : null;
			// "*.pdb" asks for these files by name; "*" and "*.*" do not.
			string extension = Path.GetExtension(segments[^1]);
			bool anyExtension = extension.Length == 0 || extension.IndexOfAny(wildcards) >= 0;
			return matcher.Execute(new BoundedDirectoryInfo(root, "", fileSystem, remainingEntries, unreadableEntries)).Files
				.Select(match => match.Path)
				.Where(path => (!anyExtension || IsLoadableFile(path)) && exact?.IsMatch(path) != false)
				.Select(path => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))
				.Order(StringComparer.Ordinal)
				.ToList();
		}

		static string? TryGetFullPath(string path, string baseDirectory)
		{
			try
			{
				// "X:name" is relative to the current directory of drive X. For another drive
				// than the one of the base directory, only the process knows that directory.
				if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path) && path.Length >= 2 && path[1] == ':'
					&& !baseDirectory.StartsWith(path[..2], StringComparison.OrdinalIgnoreCase))
				{
					return Path.GetFullPath(path);
				}
				return Path.GetFullPath(path, baseDirectory);
			}
			catch (ArgumentException)
			{
				return null;
			}
		}

		static bool IsSeparator(char c) => c is '/' or '\\';

		/// <summary>
		/// The '?' of a leading "\\?\" or "\??\" belongs to the device prefix and is no wildcard.
		/// </summary>
		static int IndexOfWildcard(string arg)
		{
			bool hasDevicePrefix = arg.Length >= 4 && IsSeparator(arg[0]) && (IsSeparator(arg[1]) || arg[1] == '?')
				&& arg[2] == '?' && IsSeparator(arg[3]);
			return arg.IndexOfAny(wildcards, hasDevicePrefix ? 4 : 0);
		}

		/// <summary>
		/// UNC ("\\server\share") and device ("\\?\", "\\.\", "\??\") paths, with either
		/// separator. The same rule holds on every platform, so "//server/share" is one of them
		/// on Unix as well.
		/// </summary>
		static bool IsNetworkOrDevicePath(string path)
		{
			if (path.Length < 2 || !IsSeparator(path[0]))
				return false;
			return IsSeparator(path[1]) || (path.Length >= 4 && path[1] == '?' && path[2] == '?' && IsSeparator(path[3]));
		}

		/// <summary>
		/// The expression for the path of a match relative to the root, as the matcher reports it.
		/// </summary>
		static Regex ToRegex(string[] segments, bool ignoreCase)
		{
			var expression = new StringBuilder(@"\A");
			for (int i = 0; i < segments.Length; i++)
			{
				bool isLast = i == segments.Length - 1;
				if (segments[i] == "**")
				{
					expression.Append(isLast ? "(?:[^/]+/)*[^/]+" : "(?:[^/]+/)*");
					continue;
				}
				expression.Append(Regex.Escape(segments[i]).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]"));
				if (!isLast)
					expression.Append('/');
			}
			expression.Append(@"\z");
			return new Regex(expression.ToString(), RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
		}
	}

	/// <summary>
	/// The questions <see cref="InputPathExpander"/> asks the file system.
	/// </summary>
	internal class InputFileSystem
	{
		public virtual bool FileExists(string path) => File.Exists(path);

		/// <summary>
		/// Asks the local system for the type of the drive; this does not contact the share.
		/// </summary>
		public virtual bool IsNetworkDrive(string driveRoot)
		{
			try
			{
				return new DriveInfo(driveRoot).DriveType == DriveType.Network;
			}
			catch (ArgumentException)
			{
				return false;
			}
		}

		public virtual IEnumerable<FileSystemInfo> EnumerateEntries(string directory)
		{
			return new DirectoryInfo(directory).EnumerateFileSystemInfos();
		}
	}
}
