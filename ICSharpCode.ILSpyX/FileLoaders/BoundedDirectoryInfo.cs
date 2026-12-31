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
using System.Runtime.CompilerServices;
using System.Security;

using Microsoft.Extensions.FileSystemGlobbing.Abstractions;

namespace ICSharpCode.ILSpyX.FileLoaders
{
	/// <summary>
	/// The directory tree a wildcard pattern is matched against. It does not enter hidden
	/// directories or reparse points, skips the entries it cannot read, and stops handing out
	/// entries once the shared budget of visited entries is used up.
	/// </summary>
	internal sealed class BoundedDirectoryInfo : DirectoryInfoBase
	{
		readonly InputFileSystem fileSystem;
		readonly StrongBox<int> remainingEntries;
		readonly StrongBox<int> unreadableEntries;

		/// <param name="remainingEntries">
		/// The number of entries the whole search may still look at. It is negative after a
		/// search that was cut short.
		/// </param>
		/// <param name="unreadableEntries">Counts the entries of the whole search that could not be read.</param>
		public BoundedDirectoryInfo(string fullName, string name, InputFileSystem fileSystem, StrongBox<int> remainingEntries,
			StrongBox<int> unreadableEntries, BoundedDirectoryInfo? parent = null)
		{
			this.unreadableEntries = unreadableEntries;
			FullName = fullName;
			Name = name;
			ParentDirectory = parent;
			this.fileSystem = fileSystem;
			this.remainingEntries = remainingEntries;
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
				while (remainingEntries.Value >= 0)
				{
					bool readable = true;
					try
					{
						if (!entries.MoveNext())
							break;
					}
					catch (Exception ex) when (IsUnreadable(ex))
					{
						readable = false;
						unreadableEntries.Value++;
					}
					// An entry that cannot be read is charged like any other, which ends a
					// listing that fails every time.
					if (--remainingEntries.Value < 0)
						break;
					if (!readable)
						continue;
					if (entries.Current is FileInfo file)
					{
						yield return new FileInfoWrapper(file);
					}
					else if (entries.Current is DirectoryInfo directory
						&& (directory.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden)) == 0
						&& !directory.Name.StartsWith('.'))
					{
						yield return new BoundedDirectoryInfo(directory.FullName, directory.Name, fileSystem, remainingEntries, unreadableEntries, this);
					}
				}
			}
		}

		static bool IsUnreadable(Exception ex)
		{
			return ex is IOException or UnauthorizedAccessException or SecurityException;
		}
	}
}
