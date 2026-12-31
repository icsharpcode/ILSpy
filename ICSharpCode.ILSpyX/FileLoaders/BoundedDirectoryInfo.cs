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
using System.Security;

using Microsoft.Extensions.FileSystemGlobbing.Abstractions;

namespace ICSharpCode.ILSpyX.FileLoaders
{
	/// <summary>
	/// What the search for one wildcard pattern may still look at, and what kept it from
	/// looking at everything.
	/// </summary>
	internal sealed class SearchState(int remainingEntries)
	{
		/// <summary>
		/// The number of entries the search may still look at. It is negative after a search
		/// that was cut short.
		/// </summary>
		public int RemainingEntries = remainingEntries;

		/// <summary>The number of entries that could not be read.</summary>
		public int UnreadableEntries;

		/// <summary>
		/// Whether the search reached a directory more than
		/// <see cref="InputPathExpander.MaxDirectoryDepth"/> levels down.
		/// </summary>
		public bool TooDeep;
	}

	/// <summary>
	/// The directory tree a wildcard pattern is matched against. It hands out neither hidden
	/// entries nor reparse points, skips the entries it cannot read, and stops handing out
	/// entries once the search has used up its budget or went too deep.
	/// </summary>
	internal sealed class BoundedDirectoryInfo : DirectoryInfoBase
	{
		readonly InputFileSystem fileSystem;
		readonly SearchState state;
		readonly int depth;

		public BoundedDirectoryInfo(string fullName, string name, InputFileSystem fileSystem, SearchState state,
			BoundedDirectoryInfo? parent = null)
		{
			FullName = fullName;
			Name = name;
			ParentDirectory = parent;
			this.fileSystem = fileSystem;
			this.state = state;
			this.depth = parent == null ? 0 : parent.depth + 1;
		}

		public override string Name { get; }

		public override string FullName { get; }

		/// <summary>
		/// The directory this one was listed in, and null for the root of the search. The
		/// matcher walks up from a directory to compare the names between two "**".
		/// </summary>
		public override DirectoryInfoBase? ParentDirectory { get; }

		// The matcher asks for a directory by name only to resolve "..", which no pattern
		// that gets here contains, and never for a file.
		public override DirectoryInfoBase? GetDirectory(string path) => null;

		public override FileInfoBase? GetFile(string path) => null;

		public override IEnumerable<FileSystemInfoBase> EnumerateFileSystemInfos()
		{
			// The matcher and this listing recurse once per level, so the depth is what
			// keeps a very deep tree from using up the stack.
			if (depth > InputPathExpander.MaxDirectoryDepth)
			{
				state.TooDeep = true;
				yield break;
			}
			IEnumerator<FileSystemInfo> entries;
			try
			{
				entries = fileSystem.EnumerateEntries(FullName).GetEnumerator();
			}
			catch (Exception ex) when (IsUnreadable(ex))
			{
				yield break;
			}
			using (entries)
			{
				while (state.RemainingEntries >= 0 && !state.TooDeep)
				{
					FileSystemInfo? entry = null;
					try
					{
						if (!entries.MoveNext())
							break;
						// A link is not followed, whether it names a directory or a file, and a
						// hidden entry is only an input when the command line names it.
						if ((entries.Current.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden)) == 0
							&& !entries.Current.Name.StartsWith('.'))
						{
							entry = entries.Current;
						}
					}
					catch (Exception ex) when (IsUnreadable(ex))
					{
						state.UnreadableEntries++;
					}
					// An entry that cannot be read is charged like any other, which ends a
					// listing that fails every time.
					if (--state.RemainingEntries < 0)
						break;
					if (entry is FileInfo file)
						yield return new FileInfoWrapper(file);
					else if (entry is DirectoryInfo directory)
						yield return new BoundedDirectoryInfo(directory.FullName, directory.Name, fileSystem, state, this);
				}
			}
		}

		static bool IsUnreadable(Exception ex)
		{
			return ex is IOException or UnauthorizedAccessException or SecurityException;
		}
	}
}
